using MonitorControl.App.Services;
using MonitorControl.App.ViewModels;
using MonitorControl.Core.Abstractions;
using MonitorControl.Core.Models;
using MonitorControl.Core.Settings;

namespace MonitorControl.Core.Tests;

/// <summary>
/// 应用侧设置写入器的硬件无关契约检查：失败必须如实返回 Failed，
/// RGB 增益必须作为单个原子值下发，界面回填必须遵守时序判定。
/// 这些检查使用替身后端，不需要真实显示器。
/// </summary>
internal static class SettingWriterTests
{
    private static readonly MonitorId MonitorA = new("monitor-a");

    public static async Task HdrWriteWithoutReadbackSupportIsFailed()
    {
        var display = new FakeDisplaySettingsBackend(new HdrState(IsSupported: false, IsEnabled: false));
        var writers = CreateWriters(display: display);

        var result = await Writer(writers, SettingKind.Hdr)
            .WriteAsync(new SettingKey(MonitorA, SettingId.Hdr), SettingSource.Manual, SettingValue.Toggle(true));

        Assert(!result.Succeeded, "HDR 读回不支持时必须返回失败，不得报告 Applied。");
        Assert(result.Outcome == SettingWriteOutcome.Failed, $"实际结果 {result.Outcome}。");
        Assert(display.HdrWrites.Count == 1, "写入应确实下发一次。");
    }

    public static async Task HdrWriteIsAppliedWhenReadbackMatches()
    {
        var display = new FakeDisplaySettingsBackend(new HdrState(IsSupported: true, IsEnabled: true));
        var writers = CreateWriters(display: display);

        var result = await Writer(writers, SettingKind.Hdr)
            .WriteAsync(new SettingKey(MonitorA, SettingId.Hdr), SettingSource.Manual, SettingValue.Toggle(true));

        Assert(result.Succeeded, "读回一致时应报告成功。");
        Assert(result.Outcome == SettingWriteOutcome.Applied, $"实际结果 {result.Outcome}。");
    }

    public static async Task VcpPercentReadFailureIsFailedNotThrown()
    {
        var backend = new FakeMonitorBackend { ReadThrows = new BackendOperationException(BackendErrorKind.ReadFailure, "模拟读取失败。") };
        var writers = CreateWriters(monitor: backend);

        var result = await Writer(writers, SettingKind.Vcp)
            .WriteAsync(new SettingKey(MonitorA, SettingId.Vcp(0x10)), SettingSource.Manual, SettingValue.Percent(20));

        Assert(result.Outcome == SettingWriteOutcome.Failed, $"读取最大值失败必须返回 Failed，实际 {result.Outcome}。");
        Assert(backend.Writes.Count == 0, "读取失败时不得继续写设备。");
    }

    public static async Task VcpPercentUsesDeviceMaximum()
    {
        // 第一次读取用于取最大值，之后用于读回校验。
        var backend = new FakeMonitorBackend();
        backend.Reads.Enqueue(new VcpValue(0x10, 50, 200));
        backend.Reads.Enqueue(new VcpValue(0x10, 40, 200));
        var writers = CreateWriters(monitor: backend);

        var result = await Writer(writers, SettingKind.Vcp)
            .WriteAsync(new SettingKey(MonitorA, SettingId.Vcp(0x10)), SettingSource.Manual, SettingValue.Percent(20));

        Assert(result.Succeeded, $"百分比写入应成功，实际 {result.Outcome}：{result.Message}");
        Assert(backend.Writes.Count == 1, "应只写一次设备。");
        Assert(backend.Writes[0].Value == 40u, $"20% × 上限 200 应映射为 40，实际 {backend.Writes[0].Value}。");
    }

    public static async Task VcpPercentReadbackMismatchIsFailed()
    {
        var backend = new FakeMonitorBackend();
        backend.Reads.Enqueue(new VcpValue(0x10, 50, 100));
        backend.Reads.Enqueue(new VcpValue(0x10, 50, 100));
        backend.Reads.Enqueue(new VcpValue(0x10, 50, 100));
        backend.Reads.Enqueue(new VcpValue(0x10, 50, 100));
        var writers = CreateWriters(monitor: backend);

        var result = await Writer(writers, SettingKind.Vcp)
            .WriteAsync(new SettingKey(MonitorA, SettingId.Vcp(0x10)), SettingSource.Manual, SettingValue.Percent(20));

        Assert(result.Outcome == SettingWriteOutcome.Failed, $"读回不一致必须返回 Failed，实际 {result.Outcome}。");
    }

    public static async Task RgbGainIsWrittenAsOneAtomicValue()
    {
        var color = new FakeColorProfileService();
        var writers = CreateWriters(color: color);

        var result = await Writer(writers, SettingKind.RgbGain)
            .WriteAsync(
                new SettingKey(MonitorA, SettingId.RgbGain),
                SettingSource.Manual,
                SettingValue.Rgb(80, 90, 100, null, "C:/fake-color/base.icc"));

        Assert(result.Succeeded, $"RGB 增益写入应成功，实际 {result.Outcome}：{result.Message}");
        Assert(color.Applied.Count == 1, $"三通道必须作为一次原子写入，实际 {color.Applied.Count} 次。");
        var call = color.Applied[0];
        Assert(call.Gains.RedPercent == 80 && call.Gains.GreenPercent == 90 && call.Gains.BluePercent == 100,
            $"三通道应完整传递，实际 {call.Gains.RedPercent}/{call.Gains.GreenPercent}/{call.Gains.BluePercent}。");
        Assert(call.Target.Id == MonitorA, "写入目标的显示器身份必须与设置键一致。");
        Assert(call.BaseProfilePath == "C:/fake-color/base.icc", "必须携带基底路径。");
    }

    public static async Task RgbGainWithoutBaseIsRefused()
    {
        var color = new FakeColorProfileService();
        var writers = CreateWriters(color: color);

        var result = await Writer(writers, SettingKind.RgbGain)
            .WriteAsync(
                new SettingKey(MonitorA, SettingId.RgbGain),
                SettingSource.Manual,
                SettingValue.Rgb(80, 90, 100));

        Assert(!result.Succeeded, "没有基底文件时必须失败，不得自动选择基底。");
        Assert(color.Applied.Count == 0, "没有基底时不得调用平台应用。");
    }

    public static async Task RgbGainWriterForwardsPickedBaseProfile()
    {
        var color = new FakeColorProfileService();
        var writers = CreateWriters(color: color);

        var result = await Writer(writers, SettingKind.RgbGain)
            .WriteAsync(
                new SettingKey(MonitorA, SettingId.RgbGain),
                SettingSource.Manual,
                SettingValue.Rgb(80, 90, 100, "named.icc", "C:/fake-color/picked-base.icc"));

        Assert(result.Succeeded, $"RGB 增益写入应成功，实际 {result.Outcome}：{result.Message}");
        Assert(color.Applied.Count == 1, "应只有一次原子写入。");
        Assert(color.Applied[0].BaseProfilePath == "C:/fake-color/picked-base.icc",
            $"手动选中的基底路径必须透传给平台服务，实际 {color.Applied[0].BaseProfilePath ?? "<null>"}。");
        Assert(color.Applied[0].ProfileFileName == "named.icc", "文件名必须继续透传。");
    }

    public static async Task IccApplyAcceptsInstalledReadbackForLocalRequest()
    {
        // Dropdown requests now carry local-folder paths; the platform resolves them to the
        // installed COLOR-dir copy and readback returns that path. Same filename must pass.
        var color = new FakeColorProfileService
        {
            ActivePathToReturn = "C:/WINDOWS/system32/spool/drivers/color/green-abc.icm"
        };
        var writers = CreateWriters(color: color);

        var result = await Writer(writers, SettingKind.IccProfile)
            .WriteAsync(
                new SettingKey(MonitorA, SettingId.IccProfile),
                SettingSource.Manual,
                SettingValue.ProfilePath("C:/Users/yingm/AppData/Local/MonitorControl/GeneratedProfiles/abc/green-abc.icm"));

        Assert(result.Succeeded, $"本地路径请求应按文件名与安装路径读回比对成功，实际 {result.Outcome}：{result.Message}");
    }

    public static void StaleVcpCompletionIsRejected()
    {
        // 显示器仍选中且选择未变：允许回填。
        Assert(ControlViewModel.IsVcpCompletionCurrent(MonitorA, MonitorA, isSelectionCurrent: true), "同一显示器的当前选择应允许回填。");

        // 用户切到别的显示器：旧请求不得回填。
        Assert(!ControlViewModel.IsVcpCompletionCurrent(new MonitorId("monitor-b"), MonitorA, isSelectionCurrent: true), "切换显示器后旧请求不得回填。");

        // 选择已经变了（例如滑杆又拖到新值）：旧请求不得覆盖新选择。
        Assert(!ControlViewModel.IsVcpCompletionCurrent(MonitorA, MonitorA, isSelectionCurrent: false), "选择变化后旧请求不得回填。");

        // 没有选中显示器时同样不得回填。
        Assert(!ControlViewModel.IsVcpCompletionCurrent(null, MonitorA, isSelectionCurrent: true), "无选中显示器时不得回填。");
    }

    private static IReadOnlyList<ISettingWriter> CreateWriters(
        FakeMonitorBackend? monitor = null,
        FakeDisplaySettingsBackend? display = null,
        FakeColorProfileService? color = null)
        => SettingWriters.Create(
            monitor ?? new FakeMonitorBackend(),
            display,
            color,
            (_, _) => { },
            (_, _, _, _) => { },
            monitorId => new DisplayColorTarget(monitorId, "测试显示器"),
            (_, _, _, _) => Task.FromResult(SettingWriteResult.Applied()));

    private static ISettingWriter Writer(IReadOnlyList<ISettingWriter> writers, SettingKind kind)
    {
        var writer = writers.SingleOrDefault(item => item.Kind == kind);
        Assert(writer is not null, $"未找到 {kind} 写入器。");
        return writer!;
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class FakeMonitorBackend : IMonitorBackend
    {
        public Queue<VcpValue> Reads { get; } = new();
        public List<(MonitorId Monitor, byte Code, uint Value)> Writes { get; } = new();
        public BackendOperationException? ReadThrows { get; init; }

        public ValueTask<IReadOnlyList<MonitorDescriptor>> DiscoverMonitorsAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<MonitorDescriptor>>(Array.Empty<MonitorDescriptor>());

        public ValueTask<MonitorCapabilities> GetCapabilitiesAsync(MonitorId monitorId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new MonitorCapabilities(Array.Empty<VcpFeature>()));

        public ValueTask<VcpValue> ReadVcpAsync(MonitorId monitorId, byte code, CancellationToken cancellationToken = default)
        {
            if (ReadThrows is not null) throw ReadThrows;
            var value = Reads.Count > 0 ? Reads.Dequeue() : new VcpValue(code, 0, 100);
            return ValueTask.FromResult(value);
        }

        public ValueTask WriteVcpAsync(MonitorId monitorId, byte code, uint value, CancellationToken cancellationToken = default)
        {
            Writes.Add((monitorId, code, value));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeDisplaySettingsBackend(HdrState hdrState) : IPlatformDisplaySettingsBackend
    {
        public List<bool> HdrWrites { get; } = new();

        public ValueTask<PlatformDisplayCapabilities> GetCapabilitiesAsync(MonitorId monitorId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("测试替身不支持能力查询。");

        public ValueTask<IReadOnlyList<DisplayMode>> GetAvailableModesAsync(MonitorId monitorId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<DisplayMode>>(Array.Empty<DisplayMode>());

        public ValueTask<DisplayModeTrial> ApplyDisplayModeTrialAsync(
            string trialId,
            MonitorId monitorId,
            DisplayMode requestedMode,
            DisplayModeChangeKind changeKind,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException("测试替身不支持显示模式试用。");

        public ValueTask ConfirmDisplayModeTrialAsync(string trialId, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask RestoreDisplayModeTrialAsync(string trialId) => ValueTask.CompletedTask;

        public ValueTask<HdrState> GetHdrStateAsync(MonitorId monitorId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(hdrState);

        public ValueTask SetHdrStateAsync(MonitorId monitorId, bool enabled, CancellationToken cancellationToken = default)
        {
            HdrWrites.Add(enabled);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeColorProfileService : IDisplayColorProfileService
    {
        public List<(DisplayColorTarget Target, RgbGainAdjustment Gains, string? ProfileFileName, string? BaseProfilePath)> Applied { get; } = new();

        public bool IsSupported => true;

        public Task<IReadOnlyList<DisplayColorProfile>> GetProfilesAsync(DisplayColorTarget target, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<DisplayColorProfile>>(Array.Empty<DisplayColorProfile>());

        public string? ActivePathToReturn { get; set; }

        public Task<string?> GetActiveProfilePathAsync(DisplayColorTarget target, CancellationToken cancellationToken = default)
            => Task.FromResult(ActivePathToReturn);

        public Task<DisplayColorPipelineCapabilities> GetPipelineCapabilitiesAsync(DisplayColorTarget target, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("测试替身不支持管线能力查询。");

        public Task<string> ImportProfileAsync(DisplayColorTarget target, string sourcePath, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("测试替身不支持导入配置文件。");

        public Task<IReadOnlyList<DisplayColorProfile>> GetBaseProfileCandidatesAsync(DisplayColorTarget target, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<DisplayColorProfile>>(Array.Empty<DisplayColorProfile>());

        public Task<string> GetDefaultRgbProfileFileNameAsync(DisplayColorTarget target, RgbGainAdjustment gains, string baseProfilePath, CancellationToken cancellationToken = default)
            => Task.FromResult("generated-rgb.icc");

        public Task PreviewRgbAdjustmentAsync(DisplayColorTarget target, RgbGainAdjustment gains, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task RestoreRgbPreviewAsync(DisplayColorTarget target, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<string> ApplyRgbAdjustmentAsync(
            DisplayColorTarget target,
            RgbGainAdjustment gains,
            string? profileFileName = null,
            string baseProfilePath = null!,
            CancellationToken cancellationToken = default)
        {
            Applied.Add((target, gains, profileFileName, baseProfilePath));
            return Task.FromResult(System.IO.Path.Combine("generated", "rgb.icc"));
        }

        public Task DeleteGeneratedRgbProfileAsync(DisplayColorTarget target, string profilePath, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task ApplyProfileAsync(DisplayColorTarget target, string profilePath, CancellationToken cancellationToken = default) => Task.CompletedTask;

    }
}