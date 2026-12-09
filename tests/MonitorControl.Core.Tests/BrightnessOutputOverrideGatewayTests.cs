using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MonitorControl.App.Services;
using MonitorControl.Core.Abstractions;
using MonitorControl.Core.Models;
using MonitorControl.Core.Settings;

namespace MonitorControl.Core.Tests;

/// <summary>
/// 硬件无关的变暗网关检查：用脚本化委托模拟协调器的 Applied / NoCandidate / Failed 结果，
/// 验证网关的候选透传、无候选快照恢复、边缘捕获与悬挂覆盖清理（计划 §3）。
/// </summary>
internal static class BrightnessOutputOverrideGatewayTests
{
    private static readonly MonitorId MonitorA = new("A");

    private sealed class Harness
    {
        public readonly Queue<SettingWriteResult> SetResults = new();
        public readonly Queue<SettingWriteResult> ClearResults = new();
        public readonly Queue<SettingWriteResult> ManualResults = new();
        public readonly Queue<VcpValue> Captures = new();
        public readonly List<double> SetPercents = [];
        public readonly List<SettingValue> ManualWrites = [];
        public int CaptureCount;
        public int ClearCount;

        public BrightnessOutputOverrideGateway Gateway => new(
            (id, pct, ct) =>
            {
                SetPercents.Add(pct);
                return Task.FromResult(SetResults.Dequeue());
            },
            (id, ct) =>
            {
                ClearCount++;
                return Task.FromResult(ClearResults.Dequeue());
            },
            (id, value, ct) =>
            {
                ManualWrites.Add(value);
                return Task.FromResult(ManualResults.Dequeue());
            },
            (id, ct) =>
            {
                CaptureCount++;
                return Task.FromResult(Captures.Dequeue());
            });
    }

    private static SettingWriteResult Applied() => SettingWriteResult.Applied();
    private static SettingWriteResult None() => SettingWriteResult.NoCandidate();
    private static SettingWriteResult Failed() => SettingWriteResult.Failed("device failed");

    private static void PercentIs(SettingValue value, double expectedPercent)
    {
        Check.True(value.TryGetPercent(out var percent), "expected a Percent manual write");
        Check.Equal(expectedPercent, percent, 1e-9);
    }

    private static void RawIs(SettingValue value, uint expectedRaw)
    {
        Check.True(value.TryGetRaw(out var raw), "expected a Raw manual write");
        Check.Equal(expectedRaw, raw);
    }

    public static async Task CandidatePresentSetAndClearPassThrough()
    {
        var harness = new Harness();
        harness.Captures.Enqueue(new VcpValue(0x10, 80, 100));
        harness.SetResults.Enqueue(Applied());
        harness.ClearResults.Enqueue(Applied());
        var gateway = harness.Gateway;

        await gateway.SetBrightnessOverrideAsync(MonitorA, 25);
        await gateway.ClearBrightnessOverrideAsync(MonitorA);

        Check.Equal(1, harness.CaptureCount);
        Check.Equal(0, harness.ManualWrites.Count);
    }

    public static async Task NoCandidateCapturesDimsAndRestoresRaw()
    {
        var harness = new Harness();
        harness.Captures.Enqueue(new VcpValue(0x10, 80, 100));
        harness.SetResults.Enqueue(None());
        harness.ManualResults.Enqueue(Applied());
        harness.ClearResults.Enqueue(None());
        harness.ManualResults.Enqueue(Applied());
        var gateway = harness.Gateway;

        await gateway.SetBrightnessOverrideAsync(MonitorA, 25);
        Check.Equal(1, harness.ManualWrites.Count);
        PercentIs(harness.ManualWrites[0], 25);

        await gateway.ClearBrightnessOverrideAsync(MonitorA);
        Check.Equal(2, harness.ManualWrites.Count);
        RawIs(harness.ManualWrites[1], 80);
    }

    public static async Task RepeatSetDoesNotRecaptureSnapshot()
    {
        var harness = new Harness();
        harness.Captures.Enqueue(new VcpValue(0x10, 80, 100));
        harness.Captures.Enqueue(new VcpValue(0x10, 20, 100)); // 已变暗后的设备值；重复 Set 不得再捕获它
        harness.SetResults.Enqueue(None());
        harness.SetResults.Enqueue(None());
        harness.ManualResults.Enqueue(Applied());
        harness.ManualResults.Enqueue(Applied());
        harness.ClearResults.Enqueue(None());
        harness.ManualResults.Enqueue(Applied());
        var gateway = harness.Gateway;

        await gateway.SetBrightnessOverrideAsync(MonitorA, 25);
        await gateway.SetBrightnessOverrideAsync(MonitorA, 10);
        Check.Equal(1, harness.CaptureCount);
        Check.Equal(2, harness.ManualWrites.Count);
        PercentIs(harness.ManualWrites[1], 10);

        await gateway.ClearBrightnessOverrideAsync(MonitorA);
        Check.Equal(3, harness.ManualWrites.Count);
        RawIs(harness.ManualWrites[2], 80);
    }

    public static async Task FailedManualDimClearsDanglingOverride()
    {
        var harness = new Harness();
        harness.Captures.Enqueue(new VcpValue(0x10, 80, 100));
        harness.SetResults.Enqueue(None());
        harness.ManualResults.Enqueue(Failed());
        harness.ClearResults.Enqueue(Applied()); // 悬挂覆盖清理
        var gateway = harness.Gateway;

        await Check.ThrowsAsync<InvalidOperationException>(
            () => gateway.SetBrightnessOverrideAsync(MonitorA, 25));

        Check.Equal(1, harness.ClearCount);
    }

    public static async Task ClearWithCandidateDiscardsSnapshot()
    {
        var harness = new Harness();
        harness.Captures.Enqueue(new VcpValue(0x10, 80, 100));
        harness.SetResults.Enqueue(None());
        harness.ManualResults.Enqueue(Applied());
        harness.ClearResults.Enqueue(Applied()); // 期间出现了候选，协调器恢复赢家
        harness.ClearResults.Enqueue(None());    // 再次 Clear：快照应已丢弃，不再写恢复值
        var gateway = harness.Gateway;

        await gateway.SetBrightnessOverrideAsync(MonitorA, 25);
        await gateway.ClearBrightnessOverrideAsync(MonitorA);
        await gateway.ClearBrightnessOverrideAsync(MonitorA);

        Check.Equal(1, harness.ManualWrites.Count);
        PercentIs(harness.ManualWrites[0], 25);
    }
    public static async Task DimAboveCurrentIsClampedOnCandidatePath()
    {
        var harness = new Harness();
        // 当前亮度 30/200 = 15%；设定变暗 90% 不得把屏幕调亮到 90%，只能钳到当前 15%。
        harness.Captures.Enqueue(new VcpValue(0x10, 30, 200));
        harness.SetResults.Enqueue(Applied());
        var gateway = harness.Gateway;

        await gateway.SetBrightnessOverrideAsync(MonitorA, 90);

        Check.Equal(1, harness.SetPercents.Count);
        Check.Equal(15.0, harness.SetPercents[0], 1e-9);
        Check.Equal(0, harness.ManualWrites.Count);
    }

    public static async Task DimAboveCurrentIsClampedOnNoCandidatePath()
    {
        var harness = new Harness();
        harness.Captures.Enqueue(new VcpValue(0x10, 30, 100));
        harness.SetResults.Enqueue(None());
        harness.ManualResults.Enqueue(Applied());
        harness.ClearResults.Enqueue(None());
        harness.ManualResults.Enqueue(Applied());
        var gateway = harness.Gateway;

        await gateway.SetBrightnessOverrideAsync(MonitorA, 90);
        Check.Equal(30.0, harness.SetPercents[0], 1e-9);
        Check.Equal(1, harness.ManualWrites.Count);
        PercentIs(harness.ManualWrites[0], 30);

        // 恢复仍按变暗边缘捕获的原始值，与钳制后的变暗百分比无关。
        await gateway.ClearBrightnessOverrideAsync(MonitorA);
        Check.Equal(2, harness.ManualWrites.Count);
        RawIs(harness.ManualWrites[1], 30);
    }
    public static async Task RepeatSetOnCandidatePathUsesSnapshotBasis()
    {
        var harness = new Harness();
        // 当前亮度 80/100。首次变暗 90% 钳到 80%；候选路径曾在变暗后丢弃快照，
        // 重复 Set（改变暗值再应用）会误读已变暗的设备输出当基准（捕获队列只有一项，
        // 若重捕获会抛队空异常）。快照保留到清除后，重复 Set 应以快照 80% 为基准。
        harness.Captures.Enqueue(new VcpValue(0x10, 80, 100));
        harness.SetResults.Enqueue(Applied());
        harness.SetResults.Enqueue(Applied());
        var gateway = harness.Gateway;

        await gateway.SetBrightnessOverrideAsync(MonitorA, 90);
        await gateway.SetBrightnessOverrideAsync(MonitorA, 70);

        Check.Equal(1, harness.CaptureCount);
        Check.Equal(2, harness.SetPercents.Count);
        Check.Equal(80.0, harness.SetPercents[0], 1e-9);
        Check.Equal(70.0, harness.SetPercents[1], 1e-9);
    }

    public static async Task CandidateVanishingMidDimRestoresSnapshotOnClear()
    {
        var harness = new Harness();
        // 变暗时有候选（Applied），变暗期间候选消失；清除时协调器已无候选（NoCandidate），
        // 网关应以保留的快照原始值手动恢复，而不是把屏幕留在变暗值上。
        harness.Captures.Enqueue(new VcpValue(0x10, 80, 100));
        harness.SetResults.Enqueue(Applied());
        harness.ClearResults.Enqueue(None());
        harness.ManualResults.Enqueue(Applied());
        var gateway = harness.Gateway;

        await gateway.SetBrightnessOverrideAsync(MonitorA, 25);
        await gateway.ClearBrightnessOverrideAsync(MonitorA);

        Check.Equal(1, harness.ManualWrites.Count);
        RawIs(harness.ManualWrites[0], 80);
    }
    public static async Task FailedReapplyRetainsSnapshotFromEarlierDim()
    {
        var harness = new Harness();
        // 首次变暗走无候选手动路径并存快照；改变暗值触发的重复写入瞬态失败时，
        // 不得删快照/清覆盖——硬件仍停在首次变暗值，后续清除必须能凭快照恢复。
        harness.Captures.Enqueue(new VcpValue(0x10, 80, 100));
        harness.SetResults.Enqueue(None());
        harness.ManualResults.Enqueue(Applied());
        harness.SetResults.Enqueue(Failed());
        harness.ClearResults.Enqueue(None());
        harness.ManualResults.Enqueue(Applied());
        var gateway = harness.Gateway;

        await gateway.SetBrightnessOverrideAsync(MonitorA, 25);
        await Check.ThrowsAsync<InvalidOperationException>(
            () => gateway.SetBrightnessOverrideAsync(MonitorA, 40));
        Check.Equal(0, harness.ClearCount);

        await gateway.ClearBrightnessOverrideAsync(MonitorA);
        Check.Equal(2, harness.ManualWrites.Count);
        RawIs(harness.ManualWrites[1], 80);
    }
    public static async Task ForgetMonitorDropsSnapshotWithoutRestoreWrite()
    {
        var harness = new Harness();
        // 先无候选变暗成功（存快照），再模拟拔屏：Forget 应丢弃快照并清协调器覆盖，
        // 但绝不向已不存在的设备写恢复亮度；之后同 id 的 Clear 也不应再恢复旧快照。
        harness.Captures.Enqueue(new VcpValue(0x10, 80, 100));
        harness.SetResults.Enqueue(None());
        harness.ManualResults.Enqueue(Applied());
        harness.ClearResults.Enqueue(Applied());
        harness.ClearResults.Enqueue(None());
        var gateway = harness.Gateway;

        await gateway.SetBrightnessOverrideAsync(MonitorA, 25);
        await gateway.ForgetMonitorAsync(MonitorA);
        Check.Equal(1, harness.ClearCount);
        Check.Equal(1, harness.ManualWrites.Count);

        await gateway.ClearBrightnessOverrideAsync(MonitorA);
        Check.Equal(1, harness.ManualWrites.Count);
    }
    public static async Task ClearWithoutSnapshotDoesNotTouchCoordinator()
    {
        var harness = new Harness();
        // 从未变暗的屏：网关没有快照，Clear 应为空操作（ClearResults 故意留空，
        // 若误调协调器委托会抛队空异常；ClearCount 计数同样应为 0）。
        var gateway = harness.Gateway;

        await gateway.ClearBrightnessOverrideAsync(MonitorA);

        Check.Equal(0, harness.ClearCount);
        Check.Equal(0, harness.ManualWrites.Count);
    }
}
