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
        public readonly Queue<uint> Captures = new();
        public readonly List<SettingValue> ManualWrites = [];
        public int CaptureCount;
        public int ClearCount;

        public BrightnessOutputOverrideGateway Gateway => new(
            (id, pct, ct) => Task.FromResult(SetResults.Dequeue()),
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
        harness.Captures.Enqueue(80);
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
        harness.Captures.Enqueue(80);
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
        harness.Captures.Enqueue(80);
        harness.Captures.Enqueue(20); // 已变暗后的设备值；重复 Set 不得再捕获它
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
        harness.Captures.Enqueue(80);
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
        harness.Captures.Enqueue(80);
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
}
