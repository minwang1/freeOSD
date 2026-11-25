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
        /// <summary>上次已报告诊断的 <c>Detail</c>（只有写入失败才有值）。去重必须连它一起比较：
        /// 只比种类会把同一个显示器的第二次、第三次失败全部吞掉，界面会一直停在第一次的错误原文。</summary>
        public string? LastReportedDetail;
    }

    /// <summary>一次非曲线 VCP 写入通知：显示器身份、VCP 代码、读回后的实际值（未知则 null）、是否读回验证成功。</summary>
    private sealed record ExternalVcpWriteNotice(MonitorId MonitorId, byte Code, uint? Value, bool Verified);

    private readonly CurveOutputState _brightnessState = new();
    private readonly CurveOutputState _colorTemperatureState = new();

    private bool _ticking;
    /// <summary>当前调度器所服务的显示器身份；变化时重置输出缓存，避免跨显示器沿用。</summary>
    private MonitorId? _currentMonitorId;
    /// <summary>
    /// 释放标记：<see cref="Dispose"/> 置 1 后调度器永久失效，<see cref="Start"/> 不再启动、
    /// 外部写入通知不再入队、tick 不再发起新的硬件写入。用 int + <see cref="Volatile"/> 读写而不是
    /// 单独的锁，因为释放可能发生在 UI 线程而检查发生在 tick 线程（以及 UI 线程的
    /// <see cref="NotifyExternalVcpWrite"/>），需要一个无锁的可见性保证。
    /// </summary>
    private int _disposed;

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

    /// <summary>启动按本地时钟的周期性调度。释放后再调用是空操作。</summary>
    public void Start()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        _timer.Change(Interval, Interval);
    }

    /// <summary>停止周期性调度；进行中的 tick 会正常完成。</summary>
    public void Stop() => _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

    /// <summary>
    /// 停止调度并永久释放。<see cref="Stop"/> 只停掉尚未开始的 tick，所以一次已经进入硬件门的写入
    /// 会跑完：Dispose 不打断它，只保证不再发起新的写入（置位 <see cref="_disposed"/> 后
    /// <see cref="Start"/>、<see cref="NotifyExternalVcpWrite"/> 与 <see cref="TickAsync"/> 都拒绝工作）。
    /// 这里刻意不创建并释放 <see cref="CancellationTokenSource"/>：进行中的 tick 会把它的 token 传给
    /// <see cref="_writeAsync"/>（其内部是设备门的 <c>WaitAsync</c>），释放后其中的
    /// <c>CancellationToken.Register</c> 会抛 <see cref="ObjectDisposedException"/>；而调度器写入本来
    /// 就传 <see cref="CancellationToken.None"/>，取消一个正在进行中的 DDC/CI 写入既不安全也没有意义。
    /// </summary>
    public void Dispose()
    {
        Volatile.Write(ref _disposed, 1);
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
        if (Volatile.Read(ref _disposed) != 0) return;
        if (code is not CurveCapabilityMapper.BrightnessVcpCode and not CurveCapabilityMapper.ColorTemperatureVcpCode)
            return;
        _externalWrites.Enqueue(new ExternalVcpWriteNotice(monitorId, code, value, verified));
    }

    private async void OnTick(object? state)
    {
        if (Volatile.Read(ref _disposed) != 0) return;

        lock (_tickLock)
        {
            // 释放后不再进入 tick；_ticking 保持原值直到进行中的 tick 在 finally 里复位，
            // 这样即使有人在 Dispose 之后又调 Start（被 _disposed 挡住）也不会有第二个 tick 进入。
            if (_ticking || Volatile.Read(ref _disposed) != 0) return;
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
        if (Volatile.Read(ref _disposed) != 0) return;

        var snapshot = _snapshotSource();

        if (snapshot is null)
        {
            var pausedMinutes = DateTimeOffset.Now.TimeOfDay.TotalMinutes;
            ResetMonitorState(null, null, null);
            // 走 ReportState 做去重：没有选中显示器是一个持续状态，只有刚进入时才推一次诊断，
            // 否则每 30 秒把界面上的曲线文案重复刷新一遍。
            // 注意 ResetMonitorState 在 _currentMonitorId 已是 null 时会提前 return，
            // 所以 LastReportedKind 会保留下来 —— 这正是下面的去重能生效的前提。
            ReportState(_brightnessState, CurveScheduleDiagnosticKind.Paused, CurveControlKind.Brightness,
                pausedMinutes, null, null);
            ReportState(_colorTemperatureState, CurveScheduleDiagnosticKind.Paused, CurveControlKind.ColorTemperature,
                pausedMinutes, null, null);
            return;
        }

        // 一次 tick 只取一个 UTC 瞬时，但时钟按曲线各自解析：手绘曲线的锚点是本机墙上时间，
        // 必须按本机时区读；只有自动曲线（太阳能配方）才落在配方时区。
        // 两条曲线共享 instant，因此仍读到同一时刻，不会各算一套"现在"。
        // 每 30 秒重新取一次 UtcNow，也就顺带覆盖系统时间被改动、长睡唤醒与夏令时切换。
        var instant = DateTimeOffset.UtcNow;
        var brightnessClock = ResolveClock(snapshot, snapshot.Settings.Brightness, instant);
        var colorTemperatureClock = ResolveClock(snapshot, snapshot.Settings.ColorTemperature, instant);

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
            snapshot.Settings, CurveControlKind.Brightness, snapshot.BrightnessRange, brightnessClock.LocalTime);
        var colorTemperature = CurveEvaluator.Resolve(
            snapshot.Settings, CurveControlKind.ColorTemperature, snapshot.ColorTemperatureRange, colorTemperatureClock.LocalTime);

        // enabled=false / unsupported / 无设备时不写入硬件：只上报状态诊断。
        if (snapshot.Settings.Brightness.IsEnabled)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            await WriteIfChangedAsync(CurveControlKind.Brightness, brightness, _brightnessState);
        }
        else
        {
            ReportState(_brightnessState, CurveScheduleDiagnosticKind.Disabled, CurveControlKind.Brightness,
                brightness.TimeMinutes, null, null);
        }

        // 上一次写入可能在 await 期间与 Dispose 撞上：释放后不再发起新写入，也不再上报诊断。
        if (Volatile.Read(ref _disposed) != 0) return;

        if (snapshot.Settings.ColorTemperature.IsEnabled)
        {
            await WriteIfChangedAsync(CurveControlKind.ColorTemperature, colorTemperature, _colorTemperatureState);
        }
        else
        {
            ReportState(_colorTemperatureState, CurveScheduleDiagnosticKind.Disabled, CurveControlKind.ColorTemperature,
                colorTemperature.TimeMinutes, null, null);
        }
    }

    /// <summary>
    /// 解析<strong>单条曲线</strong>的时基。只有自动曲线（<see cref="CurveSource.AutoSolar"/>）的锚点属于
    /// 配方时区（<paramref name="snapshot"/> 的 <c>TimeZoneId</c>）；手绘曲线（<see cref="CurveSource.Manual"/>）
    /// 的锚点本来就是本机墙上时间，必须按本机时区读取，否则会被套上配方时区而整体偏移。
    /// 时区为空/空白、或在本平台无法解析（<see cref="ArgumentException"/>/<see cref="TimeZoneNotFoundException"/>/
    /// <see cref="InvalidTimeZoneException"/>）时记录一条 WARN 并回落到本机时区，绝不因配置错误中断调度。
    /// </summary>
    private static CurveClock ResolveClock(CurveScheduleSnapshot snapshot, CurveSettings settings, DateTimeOffset instant)
    {
        if (settings.Source != CurveSource.AutoSolar)
            return new CurveClock(TimeZoneInfo.Local, instant);

        if (string.IsNullOrWhiteSpace(snapshot.TimeZoneId))
        {
            DiagnosticLog.Write("WARN", "curve.scheduler.zone.unresolved",
                "timeZoneId=<empty>; fallback=host-local");
            return new CurveClock(TimeZoneInfo.Local, instant);
        }

        try
        {
            return new CurveClock(instant, snapshot.TimeZoneId);
        }
        catch (Exception exception) when (exception is ArgumentException or TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            DiagnosticLog.Write("WARN", "curve.scheduler.zone.unresolved",
                $"timeZoneId={snapshot.TimeZoneId}; fallback=host-local");
        }

        return new CurveClock(TimeZoneInfo.Local, instant);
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
            // detail 传 null：Unsupported 的文案由 UI 按 Result 生成，见 Report 的注释。
            ReportState(state, diagnosticKind, target.Kind, time, null, null);
            return;
        }

        var targetValue = target.WritableValue!.Value;

        // 目标未变化且已有已知基准则不写硬件，仅在状态切换时上报一次未变化。
        // unknown 状态下不做去重，确保首次或外部失效后能写入目标值。
        if (state.IsKnown && state.LastValue.HasValue && state.LastValue.Value == targetValue)
        {
            ReportState(state, CurveScheduleDiagnosticKind.Unchanged, target.Kind, time, targetValue, null);
            return;
        }

        // 释放后不再发起新的硬件写入（Dispose 不打断已经开始的写入，见 Dispose 的注释）。
        if (Volatile.Read(ref _disposed) != 0) return;

        var result = await _writeAsync(target.Kind, targetValue, CancellationToken.None).ConfigureAwait(false);

        // 写入在 await 期间与 Dispose 撞上：硬件值已经落地（Dispose 不打断进行中的写入），
        // 但不再更新缓存状态、也不再向界面推送诊断。
        if (Volatile.Read(ref _disposed) != 0) return;

        if (result.IsApplied)
        {
            state.IsKnown = true;
            state.LastValue = targetValue;
            state.LastReportedKind = CurveScheduleDiagnosticKind.Applied;
            // 这里必须用 Report 而不是 ReportState：Applied 是"刚刚发生"的事件，连续两次数值变化
            // 都会是 Applied，若走 LastReportedKind 去重就会被吞掉、界面停留在上一拍的值。
            // 上报的是真正写进设备的值（targetValue），不是采样值：色温是离散档位，二者可能相差半档，
            // 用采样值会让状态行报出一个显示器并不在的档位。
            Report(target.Kind, CurveScheduleDiagnosticKind.Applied, time, targetValue, null);
        }
        else
        {
            // 写入失败保留上次已知值（IsKnown/LastValue 不变），下一轮继续重试；诊断保持 Failed 直到成功。
            ReportState(state, CurveScheduleDiagnosticKind.Failed, target.Kind, time, targetValue, result.Message);
        }
    }

    /// <summary>
    /// 上报一次调度诊断。注意 <paramref name="detail"/> 的语义很窄：UI 侧
    /// <c>ControlViewModel.DescribeScheduleDiagnostic</c> 会<strong>按 <c>diagnostic.Result</c> 重新生成</strong>
    /// 本地化文案，<c>Detail</c> 只在失败分支被当作异常文本拼进“写入失败：{Detail}”。
    /// 因此 Paused/Disabled/Unsupported/Unchanged 一律传 null（scheduler 不提供本地化文本），
    /// 只有写入失败才传 <see cref="CurveWriteResult.Message"/>。
    /// 也正因为如此，这里禁止在 tick 线程上读 <c>LocalizationService.Instance.Language</c> 拼文案：
    /// 后台线程读 UI 语言会让切换语言后的第一拍推送旧语言，语言文案只由 UI 线程生成。
    /// </summary>
    private void Report(CurveControlKind kind, CurveScheduleDiagnosticKind result, double timeMinutes,
        double? value, string? detail)
    {
        _onDiagnostic(new CurveScheduleDiagnostic(kind, result, timeMinutes, value, detail));
    }

    /// <summary>
    /// 状态类诊断（Disabled/Unsupported/Paused/Unchanged/Failed）仅在"内容变化"时上报一次，避免每 30 秒
    /// 重复刷新界面上的同一句文案。通过 <see cref="CurveOutputState.LastReportedKind"/> 记录上次已报告的种类，
    /// 并额外记录 <see cref="CurveOutputState.LastReportedDetail"/>：失败消息变化时必须重新上报，否则连续两次
    /// 不同的写入失败会被吞成一次；而完全相同的失败消息仍然只报一次。
    /// 注意它只在 <see cref="ResetMonitorState"/> 真正重置显示器时才被清空，所以"未选择显示器"这类
    /// 持续状态会一直被正确去重。
    /// </summary>
    private void ReportState(CurveOutputState state, CurveScheduleDiagnosticKind result,
        CurveControlKind kind, double timeMinutes, double? value, string? detail)
    {
        if (state.LastReportedKind == result && state.LastReportedDetail == detail) return;
        state.LastReportedKind = result;
        state.LastReportedDetail = detail;
        Report(kind, result, timeMinutes, value, detail);
    }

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
        _brightnessState.LastReportedDetail = null;
        _colorTemperatureState.IsKnown = colorTemperatureConfirmed.HasValue;
        _colorTemperatureState.LastValue = colorTemperatureConfirmed;
        _colorTemperatureState.LastReportedKind = null;
        _colorTemperatureState.LastReportedDetail = null;
    }
}
