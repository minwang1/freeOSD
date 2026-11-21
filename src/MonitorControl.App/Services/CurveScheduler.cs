using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using MonitorControl.App.Diagnostics;
using MonitorControl.Core.Models;
using MonitorControl.Core.Services;

namespace MonitorControl.App.Services;

/// <summary>
/// 应用级每日曲线调度器。按本地时钟循环评估亮度与色温曲线，仅在目标值与上次已写入值不一致时
/// 才通过已有的设备串行门限与后端写入硬件，并把每次调度结果以诊断事件上报给界面。
/// </summary>
/// <remarks>
/// 调度器不拥有显示器选中状态或曲线设置，它们通过 <paramref name="snapshotSource"/> 在每次 tick 时
/// 提供；写入通过 <paramref name="writeAsync"/> 交由控制页已有的串行设备路径执行，不再构造第二套
/// 互斥。调度器随应用生命周期启停（在 <see cref="ControlViewModel"/> 构造时创建、<see cref="Dispose"/>
/// 时释放），因此窗口隐藏到系统托盘后调度仍继续，应用进程退出时调度停止。
/// </remarks>
public sealed class CurveScheduler : IDisposable
{
    private static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(30);

    private readonly Timer _timer;
    private readonly Func<CurveScheduleSnapshot?> _snapshotSource;
    private readonly Func<CurveControlKind, uint, CancellationToken, Task<CurveWriteResult>> _writeAsync;
    private readonly Action<CurveScheduleDiagnostic> _onDiagnostic;
    private readonly object _tickLock = new();
    /// <summary>UI 线程入队的非曲线 VCP 写入通知，由后台 tick 线程统一 drain 并应用，避免 UI 线程直接并发改 scheduler 内部字段。</summary>
    private readonly ConcurrentQueue<ExternalVcpWriteNotice> _externalWrites = new();

    /// <summary>单条曲线的输出状态：三态——Unknown（不应信任任何缓存值，下次 tick 必写）、
    /// Known（有已确认值，可做去重比较）、以及上次已报告的状态类诊断。</summary>
    private sealed class CurveOutputState
    {
        public bool IsKnown;
        public uint? LastValue;
        public CurveScheduleDiagnosticKind? LastReportedKind;
    }

    /// <summary>一次非曲线 VCP 写入通知：显示器身份、VCP 代码、读回后的实际值（未知则 null）、是否读回验证成功。</summary>
    private sealed record ExternalVcpWriteNotice(MonitorId MonitorId, byte Code, uint? Value, bool Verified);

    private readonly CurveOutputState _brightnessState = new();
    private readonly CurveOutputState _colorTemperatureState = new();

    private bool _ticking;
    /// <summary>当前调度器所服务的显示器身份；变化时重置输出缓存，避免跨显示器沿用。</summary>
    private MonitorId? _currentMonitorId;

    public CurveScheduler(
        Func<CurveScheduleSnapshot?> snapshotSource,
        Func<CurveControlKind, uint, CancellationToken, Task<CurveWriteResult>> writeAsync,
        Action<CurveScheduleDiagnostic> onDiagnostic,
        TimeSpan? interval = null)
    {
        _snapshotSource = snapshotSource ?? throw new ArgumentNullException(nameof(snapshotSource));
        _writeAsync = writeAsync ?? throw new ArgumentNullException(nameof(writeAsync));
        _onDiagnostic = onDiagnostic ?? throw new ArgumentNullException(nameof(onDiagnostic));
        _timer = new Timer(OnTick, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        Interval = interval ?? DefaultInterval;
    }

    /// <summary>调度 tick 间隔（默认 30 秒）。</summary>
    public TimeSpan Interval { get; }

    /// <summary>启动按本地时钟的周期性调度。</summary>
    public void Start() => _timer.Change(Interval, Interval);

    /// <summary>停止周期性调度；进行中的 tick 会正常完成。</summary>
    public void Stop() => _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

    public void Dispose()
    {
        Stop();
        _timer.Dispose();
    }

    /// <summary>
    /// 由 UI 线程调用，记录一次非曲线 VCP 写入（手动滑块、预设/自动化应用）。仅入队，不直接改 scheduler 内部字段，
    /// 避免 UI 线程与后台 tick 线程并发争用；由 <see cref="TickAsync"/> 在后台线程统一 drain 并按 MonitorId + VCP code 应用。
    /// 只处理曲线管辖的 0x10 亮度与 0x14 色温；曲线自身的写入不走此路径，不会把自己标记为 external。
    /// </summary>
    public void NotifyExternalVcpWrite(MonitorId monitorId, byte code, uint? value, bool verified)
    {
        if (code is not CurveCapabilityMapper.BrightnessVcpCode and not CurveCapabilityMapper.ColorTemperatureVcpCode)
            return;
        _externalWrites.Enqueue(new ExternalVcpWriteNotice(monitorId, code, value, verified));
    }

    private async void OnTick(object? state)
    {
        lock (_tickLock)
        {
            if (_ticking) return;
            _ticking = true;
        }

        try
        {
            await TickAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // 调度 tick 不得抛到调度器线程之外；异常记录后继续下一轮。
            DiagnosticLog.Write("WARN", "curve.scheduler.tick.failed",
                $"errorType={exception.GetType().Name}; message={exception.Message}");
        }
        finally
        {
            lock (_tickLock)
            {
                _ticking = false;
            }
        }
    }

    private async Task TickAsync()
    {
        var snapshot = _snapshotSource();
        var now = DateTimeOffset.Now;
        var timeMinutes = now.TimeOfDay.TotalMinutes;

        if (snapshot is null)
        {
            ResetMonitorState(null, null, null);
            Report(CurveControlKind.Brightness, CurveScheduleDiagnosticKind.Paused, timeMinutes, null,
                Localize("未选择显示器，曲线调度已暂停。", "No display selected; curve scheduling is paused."));
            Report(CurveControlKind.ColorTemperature, CurveScheduleDiagnosticKind.Paused, timeMinutes, null,
                Localize("未选择显示器，曲线调度已暂停。", "No display selected; curve scheduling is paused."));
            return;
        }

        // 显示器切换时重置输出缓存，并允许用本次 snapshot 的当前确认读值建立初始基准；
        // 此后禁止用 snapshot 的 stale 值重新填充 LastValue。
        if (!Equals(_currentMonitorId, snapshot.MonitorId))
        {
            ResetMonitorState(snapshot.MonitorId,
                snapshot.BrightnessConfirmedValue,
                snapshot.ColorTemperatureConfirmedValue);
        }

        // 应用 UI 线程入队的非曲线 VCP 写入通知（仅当前显示器，按 VCP code 隔离），
        // 使手动/预设对 0x10/0x14 的改动能在下一次调度去重前被感知。
        DrainExternalWrites();

        // 注意：此后禁止再用 snapshot.BrightnessConfirmedValue / ColorTemperatureConfirmedValue
        // 重新填充 LastValue。基准仅在 ResetMonitorState（显示器重置时）或
        // DrainExternalWrites（verified external value）中建立；drain 到 unverified/unknown 时
        // 保持 IsKnown=false，直到成功写入或得到 verified 新值才恢复已知。

        var brightness = CurveEvaluator.Resolve(
            snapshot.Settings, CurveControlKind.Brightness, snapshot.BrightnessRange, now);
        var colorTemperature = CurveEvaluator.Resolve(
            snapshot.Settings, CurveControlKind.ColorTemperature, snapshot.ColorTemperatureRange, now);

        // enabled=false / unsupported / 无设备时不写入硬件：只上报状态诊断。
        if (snapshot.Settings.Brightness.IsEnabled)
            await WriteIfChangedAsync(CurveControlKind.Brightness, brightness, _brightnessState);
        else
            ReportState(_brightnessState, CurveScheduleDiagnosticKind.Disabled, CurveControlKind.Brightness, timeMinutes, null,
                Localize("曲线已禁用，未写入。", "The curve is disabled; nothing was written."));

        if (snapshot.Settings.ColorTemperature.IsEnabled)
            await WriteIfChangedAsync(CurveControlKind.ColorTemperature, colorTemperature, _colorTemperatureState);
        else
            ReportState(_colorTemperatureState, CurveScheduleDiagnosticKind.Disabled, CurveControlKind.ColorTemperature, timeMinutes, null,
                Localize("曲线已禁用，未写入。", "The curve is disabled; nothing was written."));
    }

    /// <summary>
    /// 后台 tick 线程统一 drain 外部写入通知，按 MonitorId 隔离并应用到对应曲线状态：
    /// 验证成功则以读回值更新 LastWritten（以值为准，避免无意义重复写入）；
    /// 验证失败则置 null，失效缓存，下次 tick 重新写入目标值。
    /// </summary>
    private void DrainExternalWrites()
    {
        while (_externalWrites.TryDequeue(out var notice))
        {
            // 只处理当前调度器服务的显示器，避免跨显示器污染缓存。
            if (!Equals(_currentMonitorId, notice.MonitorId)) continue;

            var state = notice.Code == CurveCapabilityMapper.BrightnessVcpCode
                ? _brightnessState
                : _colorTemperatureState;

            if (notice.Verified && notice.Value is { } v)
            {
                // 以读回值建立已知基准，下次 tick 做准确去重。
                state.IsKnown = true;
                state.LastValue = v;
            }
            else
            {
                // 验证失败/未知：保持 unknown，禁止用 stale snapshot value 重新填充，
                // 直到成功写入或得到 verified 的新值。
                state.IsKnown = false;
                state.LastValue = null;
            }
        }
    }

    /// <summary>
    /// 仅在目标值变化时写入硬件；失败保留上次已成功值，下一轮继续重试。
    /// </summary>
    private async Task WriteIfChangedAsync(CurveControlKind kind, CurveTarget target, CurveOutputState state)
    {
        var time = target.TimeMinutes;

        if (!target.CanWrite)
        {
            var diagnosticKind = target.IsSupported
                ? CurveScheduleDiagnosticKind.Disabled
                : CurveScheduleDiagnosticKind.Unsupported;
            ReportState(state, diagnosticKind, target.Kind, time, null, target.UnsupportedReason);
            return;
        }

        var targetValue = target.WritableValue!.Value;

        // 目标未变化且已有已知基准则不写硬件，仅在状态切换时上报一次未变化。
        // unknown 状态下不做去重，确保首次或外部失效后能写入目标值。
        if (state.IsKnown && state.LastValue.HasValue && state.LastValue.Value == targetValue)
        {
            ReportState(state, CurveScheduleDiagnosticKind.Unchanged, target.Kind, time, target.SampledValue, null);
            return;
        }

        var result = await _writeAsync(target.Kind, targetValue, CancellationToken.None).ConfigureAwait(false);

        if (result.IsApplied)
        {
            state.IsKnown = true;
            state.LastValue = targetValue;
            state.LastReportedKind = CurveScheduleDiagnosticKind.Applied;
            Report(target.Kind, CurveScheduleDiagnosticKind.Applied, time, target.SampledValue, null);
        }
        else
        {
            // 写入失败保留上次已知值（IsKnown/LastValue 不变），下一轮继续重试；诊断保持 Failed 直到成功。
            state.LastReportedKind = CurveScheduleDiagnosticKind.Failed;
            Report(target.Kind, CurveScheduleDiagnosticKind.Failed, time, target.SampledValue, result.Message);
        }
    }

    private void Report(CurveControlKind kind, CurveScheduleDiagnosticKind result, double timeMinutes,
        double? value, string? detail)
    {
        _onDiagnostic(new CurveScheduleDiagnostic(kind, result, timeMinutes, value, detail));
    }

    /// <summary>
    /// 状态类诊断（Disabled/Unsupported/Paused/Unchanged）仅在状态切换时上报一次，避免刷新界面状态。
    /// 通过 <see cref="CurveOutputState.LastReportedKind"/> 记录上次已报告的种类。
    /// </summary>
    private void ReportState(CurveOutputState state, CurveScheduleDiagnosticKind result,
        CurveControlKind kind, double timeMinutes, double? value, string? detail)
    {
        if (state.LastReportedKind == result) return;
        state.LastReportedKind = result;
        Report(kind, result, timeMinutes, value, detail);
    }

    private static string Localize(string chinese, string english) =>
        LocalizationService.Instance.Language == UiLanguage.Chinese ? chinese : english;

    /// <summary>
    /// 当显示器切换或无显示器时重置输出缓存，防止不同显示器之间沿用已写入值与诊断状态。
    /// 显示器重置时允许用初始 snapshot 读值建立基准（brightnessConfirmed / colorTemperatureConfirmed）；
    /// 无显示器时两者均为 null，进入 unknown 状态。
    /// </summary>
    private void ResetMonitorState(MonitorId? monitorId, uint? brightnessConfirmed, uint? colorTemperatureConfirmed)
    {
        if (Equals(_currentMonitorId, monitorId)) return;
        _currentMonitorId = monitorId;
        _brightnessState.IsKnown = brightnessConfirmed.HasValue;
        _brightnessState.LastValue = brightnessConfirmed;
        _brightnessState.LastReportedKind = null;
        _colorTemperatureState.IsKnown = colorTemperatureConfirmed.HasValue;
        _colorTemperatureState.LastValue = colorTemperatureConfirmed;
        _colorTemperatureState.LastReportedKind = null;
    }
}
