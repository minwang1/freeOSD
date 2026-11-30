using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MonitorControl.App.Diagnostics;
using MonitorControl.Core.Models;
using MonitorControl.Core.Services;

namespace MonitorControl.App.Services;

/// <summary>
/// 应用级每日曲线调度器。按本地时钟循环评估<strong>每一台已发现显示器</strong>的每条曲线通道，
/// 仅在目标值与上次已写入值不一致时才通过已有的设备串行门限与后端写入硬件，并把每次调度结果以
/// 诊断事件上报给界面。
///
/// 曲线是持续运行的后台任务：调度器每 tick 遍历 <see cref="CurveScheduleSet"/> 里的全部显示器快照，
/// 而不是只看当前选中的那一台。UI 选择只决定显示/编辑哪一台的配置，不删除也不暂停其他显示器的任务。
///
/// 通道由 <see cref="CurveChannels.All"/> 决定：这里不出现任何"如果是亮度就……否则色温"的分支，
/// 新增通道时只改 Core 的描述器表。调度器不拥有显示器选中状态或曲线设置，它们通过
/// <paramref name="snapshotSource"/> 在每次 tick 时提供；写入通过 <paramref name="writeAsync"/> 交由
/// 控制页已有的每显示器串行路径执行，写入目标由快照的 <see cref="CurveScheduleSnapshot.MonitorId"/>
/// 与通道的 VCP 码决定，不依赖 <c>SelectedMonitor</c> 或绑定控件。调度器随应用生命周期启停（在
/// <see cref="ControlViewModel"/> 构造时创建、<see cref="Dispose"/> 时释放），因此窗口隐藏到系统托盘后
/// 调度仍继续，应用进程退出时调度停止。
/// </summary>
public sealed class CurveScheduler : IDisposable
{
    private static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(30);

    private readonly Func<CurveScheduleSet> _snapshotSource;
    private readonly Func<MonitorId, CurveControlKind, uint, CancellationToken, Task<CurveWriteResult>> _writeAsync;
    private readonly Action<CurveScheduleDiagnostic> _onDiagnostic;
    private readonly Timer _timer;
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
        /// <summary>上次记录 <c>curve.scheduler.channel</c> 的模式/来源/gate/目标签名。
        /// 只在签名变化或实际写入时记录，避免每 30 秒重复刷日志。</summary>
        public string? LastLoggedSignature;
    }

    /// <summary>一次非曲线 VCP 写入通知：显示器身份、曲线通道、读回后的实际值（未知则 null）、是否读回验证成功。</summary>
    private sealed record ExternalVcpWriteNotice(MonitorId MonitorId, CurveControlKind Kind, uint? Value, bool Verified);

    /// <summary>每条通道一份输出状态，构造时按 <see cref="CurveChannels.All"/> 建好，此后不再增删。</summary>
    private static Dictionary<CurveControlKind, CurveOutputState> BuildChannelStates()
    {
        var states = new Dictionary<CurveControlKind, CurveOutputState>(CurveChannels.All.Count);
        foreach (var channel in CurveChannels.All) states[channel.Kind] = new CurveOutputState();
        return states;
    }

    /// <summary>每台显示器一份通道状态；显示器被撤掉时整份移除，重新出现时重新建立。</summary>
    private readonly Dictionary<MonitorId, Dictionary<CurveControlKind, CurveOutputState>> _states = new();

    /// <summary>
    /// 每台显示器最近一次见到的 runtime generation。generation 变化（重新扫描）时必须重置该显示器的
    /// 去重状态并从本次快照的 ConfirmedValue 建立基准，否则会沿用重扫前的 LastValue 而漏写。
    /// 普通配方/锚点发布不改变 generation，因此不会误触发重置。
    /// </summary>
    private readonly Dictionary<MonitorId, long> _generations = new();

    /// <summary>“没有任何可调度显示器”这一条持续状态专用的去重状态（不属于任何显示器）。</summary>
    private readonly CurveOutputState _globalPausedState = new();

    private bool _ticking;
    /// <summary>
    /// 释放标记：<see cref="Dispose"/> 置 1 后调度器永久失效，<see cref="Start"/> 不再启动、
    /// 外部写入通知不再入队、tick 不再发起新的硬件写入。用 int + <see cref="Volatile"/> 读写而不是
    /// 单独的锁，因为释放可能发生在 UI 线程而检查发生在 tick 线程（以及 UI 线程的
    /// <see cref="NotifyExternalVcpWrite"/>），需要一个无锁的可见性保证。
    /// </summary>
    private int _disposed;

    public CurveScheduler(
        Func<CurveScheduleSet> snapshotSource,
        Func<MonitorId, CurveControlKind, uint, CancellationToken, Task<CurveWriteResult>> writeAsync,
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
    /// 就传 <c>CancellationToken.None</c>，取消一个正在进行中的 DDC/CI 写入既不安全也没有意义。
    /// </summary>
    public void Dispose()
    {
        Volatile.Write(ref _disposed, 1);
        Stop();
        _timer.Dispose();
    }

    /// <summary>
    /// 由 UI 线程调用，记录一次非曲线 VCP 写入（手动滑块、预设/自动化应用）。仅入队，不直接改 scheduler 内部字段，
    /// 避免 UI 线程与后台 tick 线程并发争用；由 <see cref="TickAsync"/> 在后台线程统一 drain 并按 MonitorId + 通道应用。
    /// 只处理曲线管辖的通道（亮度 0x10、对比度 0x12、色温 0x14）；曲线自身的写入不走此路径，不会把自己标记为 external。
    /// </summary>
    public void NotifyExternalVcpWrite(MonitorId monitorId, byte code, uint? value, bool verified)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        // 反查不到通道说明这次写入与曲线无关（音量等），直接忽略。
        if (CurveChannels.FromVcpCode(code) is not { } channel) return;
        _externalWrites.Enqueue(new ExternalVcpWriteNotice(monitorId, channel.Kind, value, verified));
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

        var set = _snapshotSource();

        if (set.Monitors.Count == 0)
        {
            // 没有任何可调度显示器：清空全部输出缓存，只上报一次 Paused（去重靠 _globalPausedState）。
            _states.Clear();
            _generations.Clear();
            var pausedMinutes = DateTimeOffset.Now.TimeOfDay.TotalMinutes;
            foreach (var channel in CurveChannels.All)
            {
                ReportState(default, _globalPausedState, CurveScheduleDiagnosticKind.Paused, channel.Kind,
                    pausedMinutes, null, null);
            }

            return;
        }

        // 集合从空转为非空：清除“全局 Paused”的去重字段，否则再次转空时 ReportState 会认为
        // 仍是同一条 Paused 而不再上报，UI 可能保留陈旧状态。只在 tick 线程访问。
        _globalPausedState.LastReportedKind = null;
        _globalPausedState.LastReportedDetail = null;

        var seen = new HashSet<MonitorId>();
        foreach (var snapshot in set.Monitors)
        {
            seen.Add(snapshot.MonitorId);
            if (!_states.TryGetValue(snapshot.MonitorId, out var states))
            {
                states = BuildChannelStates();
                _states[snapshot.MonitorId] = states;
                _generations[snapshot.MonitorId] = snapshot.Generation;
                ResetMonitorState(snapshot.MonitorId, snapshot.Channels);
            }
            else if (!_generations.TryGetValue(snapshot.MonitorId, out var knownGeneration) ||
                     knownGeneration != snapshot.Generation)
            {
                // 重新扫描后同一 MonitorId 的 runtime generation 变化：旧 LastValue 可能已与硬件不符，
                // 必须重置并用本次快照的 ConfirmedValue 重新建立基准。
                _generations[snapshot.MonitorId] = snapshot.Generation;
                ResetMonitorState(snapshot.MonitorId, snapshot.Channels);
                DiagnosticLog.Write("INFO", "curve.scheduler.monitor.generation",
                    $"monitor={snapshot.MonitorId.Value}; generation={snapshot.Generation}");
            }

            // 应用 UI 线程入队的非曲线 VCP 写入通知（仅当前显示器，按通道隔离），
            // 使手动/预设对这些通道的改动能在下一次调度去重前被感知。
            DrainExternalWrites(snapshot.MonitorId, states);

            // 一次 tick 只取一个 UTC 瞬时，但时钟按通道各自解析：手绘曲线的锚点是本机墙上时间，
            // 必须按本机时区读；只有自动曲线（太阳能配方）才落在配方时区。
            var instant = DateTimeOffset.UtcNow;

            foreach (var channel in CurveChannels.All)
            {
                var kind = channel.Kind;
                var state = states[kind];
                var clock = ResolveClock(snapshot, snapshot.Settings.EffectiveCurve(kind), instant);
                var target = CurveEvaluator.Resolve(
                    snapshot.Settings, kind, snapshot.Channel(kind).Range, clock.LocalTime);

                // 诊断：只在模式/有效来源/gate/目标值变化时记录一次，避免 30 秒 tick 刷屏。
                // 实际写入仍由 curve.vcp.write.completed 记录（保留已有日志）。
                var effective = snapshot.Settings.EffectiveCurve(kind);
                var mode = snapshot.Settings.AutoEnabled ? "auto" : "manual";
                var gate = !snapshot.Settings.ManualCurve(kind).IsEnabled
                    ? "disabled"
                    : target.CanWrite ? "ready" : "unsupported";
                var targetText = target.WritableValue?.ToString() ?? "<none>";
                var signature = $"{mode}|{effective.Source}|{effective.AutoGeneratedDate ?? "-"}|{gate}|{targetText}";
                if (state.LastLoggedSignature != signature)
                {
                    state.LastLoggedSignature = signature;
                    DiagnosticLog.Write("INFO", "curve.scheduler.channel",
                        $"monitor={snapshot.MonitorId.Value}; kind={kind}; mode={mode}; source={effective.Source}; " +
                        $"date={effective.AutoGeneratedDate ?? "<none>"}; gate={gate}; target={targetText}; time={target.TimeMinutes:0.#}");
                }

                // enabled=false / unsupported / 无设备时不写入硬件：只上报状态诊断。
                // 开关取自手动槽：用户把某条曲线关掉时，自动曲线也不该继续往硬件写。
                if (!snapshot.Settings.ManualCurve(kind).IsEnabled)
                {
                    ReportState(snapshot.MonitorId, state, CurveScheduleDiagnosticKind.Disabled, kind, target.TimeMinutes, null, null);
                    continue;
                }

                // 上一次写入可能在 await 期间与 Dispose 撞上：释放后不再发起新的写入。
                if (Volatile.Read(ref _disposed) != 0) return;
                await WriteIfChangedAsync(snapshot.MonitorId, kind, target, state).ConfigureAwait(false);
            }
        }

        // 本轮没再出现的显示器（被重新扫描移除）撤掉输出缓存，避免它重新出现时沿用旧值。
        foreach (var monitorId in _states.Keys.Where(id => !seen.Contains(id)).ToList())
        {
            _states.Remove(monitorId);
            _generations.Remove(monitorId);
            DiagnosticLog.Write("INFO", "curve.scheduler.monitor.stale", $"monitor={monitorId.Value}; reason=not-in-snapshot");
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
    /// 后台 tick 线程统一 drain 外部写入通知，按 MonitorId 隔离并应用到对应通道的状态：
    /// 验证成功则以读回值更新 LastWritten（以值为准，避免无意义重复写入）；
    /// 验证失败则置 null，失效缓存，下次 tick 重新写入目标值。
    /// 不属于当前显示器的通知放回队列，等它自己的 tick 再处理。
    /// </summary>
    private void DrainExternalWrites(MonitorId monitorId, Dictionary<CurveControlKind, CurveOutputState> states)
    {
        // 不属于当前显示器的通知先收起来，循环结束后再放回，避免“放回-再取出”死循环。
        List<ExternalVcpWriteNotice>? deferred = null;
        while (_externalWrites.TryDequeue(out var notice))
        {
            if (!Equals(notice.MonitorId, monitorId))
            {
                (deferred ??= []).Add(notice);
                continue;
            }

            if (!states.TryGetValue(notice.Kind, out var state)) continue;

            if (notice.Verified && notice.Value is { } v)
            {
                // 以读回值建立已知基准，下次 tick 做准确去重。
                state.IsKnown = true;
                state.LastValue = v;
            }
            else
            {
                // 验证失败/未知：保持 unknown，禁止用 stale snapshot value 重新填充，
                // 直到成功写入或得到 verified 新值。
                state.IsKnown = false;
                state.LastValue = null;
            }
        }

        if (deferred is null) return;
        foreach (var notice in deferred) _externalWrites.Enqueue(notice);
    }

    /// <summary>
    /// 仅在目标值变化时写入硬件；失败保留上次已成功值，下一轮继续重试。
    /// 写入目标由 <paramref name="monitorId"/> + 通道的 VCP 码决定，不读取 <c>SelectedMonitor</c>。
    /// </summary>
    private async Task WriteIfChangedAsync(
        MonitorId monitorId,
        CurveControlKind kind,
        CurveTarget target,
        CurveOutputState state)
    {
        var time = target.TimeMinutes;

        if (!target.CanWrite)
        {
            var diagnosticKind = target.IsSupported
                ? CurveScheduleDiagnosticKind.Disabled
                : CurveScheduleDiagnosticKind.Unsupported;
            // detail 传 null：Unsupported 的文案由 UI 按 Result 生成，见 Report 的注释。
            ReportState(monitorId, state, diagnosticKind, target.Kind, time, null, null);
            return;
        }

        var targetValue = target.WritableValue!.Value;

        // 目标未变化且已有已知基准则不写硬件，仅在状态切换时上报一次未变化。
        // unknown 状态下不做去重，确保首次或外部失效后能写入目标值。
        if (state.IsKnown && state.LastValue.HasValue && state.LastValue.Value == targetValue)
        {
            ReportState(monitorId, state, CurveScheduleDiagnosticKind.Unchanged, target.Kind, time, targetValue, null);
            return;
        }

        // 释放后不再发起新的硬件写入（Dispose 不打断已经开始的写入，见 Dispose 的注释）。
        if (Volatile.Read(ref _disposed) != 0) return;

        var result = await _writeAsync(monitorId, target.Kind, targetValue, CancellationToken.None).ConfigureAwait(false);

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
            Report(monitorId, target.Kind, CurveScheduleDiagnosticKind.Applied, time, targetValue, null);
        }
        else
        {
            // 写入失败保留上次已知值（IsKnown/LastValue 不变），下一轮继续重试；诊断保持 Failed 直到成功。
            ReportState(monitorId, state, CurveScheduleDiagnosticKind.Failed, target.Kind, time, targetValue, result.Message);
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
    private void Report(MonitorId monitorId, CurveControlKind kind, CurveScheduleDiagnosticKind result, double timeMinutes,
        double? value, string? detail)
    {
        _onDiagnostic(new CurveScheduleDiagnostic(monitorId, kind, result, timeMinutes, value, detail));
    }

    /// <summary>
    /// 状态类诊断（Disabled/Unsupported/Paused/Unchanged/Failed）仅在"内容变化"时上报一次，避免每 30 秒
    /// 重复刷新界面上的同一句文案。通过 <see cref="CurveOutputState.LastReportedKind"/> 记录上次已报告的种类，
    /// 并额外记录 <see cref="CurveOutputState.LastReportedDetail"/>：失败消息变化时必须重新上报，否则连续两次
    /// 不同的写入失败会被吞成一次；而完全相同的失败消息仍然只报一次。
    /// 注意它只在 <see cref="ResetMonitorState"/> 真正重置显示器时才被清空，所以"没有任何可调度任务"
    /// 这类持续状态会一直被正确去重；集合从空转为非空时 TickAsync 会额外清空全局 Paused 去重。
    /// </summary>
    private void ReportState(MonitorId monitorId, CurveOutputState state, CurveScheduleDiagnosticKind result,
        CurveControlKind kind, double timeMinutes, double? value, string? detail)
    {
        if (state.LastReportedKind == result && state.LastReportedDetail == detail) return;
        state.LastReportedKind = result;
        state.LastReportedDetail = detail;
        Report(monitorId, kind, result, timeMinutes, value, detail);
    }

    /// <summary>
    /// 当一台显示器第一次出现在快照里时重置它的输出缓存，并允许用初始 snapshot 的确认读值建立基准
    /// （<paramref name="channels"/>）；显示器被移除再出现时同样重新建立。
    /// </summary>
    private void ResetMonitorState(MonitorId monitorId, IReadOnlyList<CurveChannelSnapshot> channels)
    {
        foreach (var state in _states[monitorId].Values)
        {
            state.IsKnown = false;
            state.LastValue = null;
            state.LastReportedKind = null;
            state.LastReportedDetail = null;
            state.LastLoggedSignature = null;
        }

        foreach (var channel in channels)
        {
            if (!_states[monitorId].TryGetValue(channel.Kind, out var state)) continue;
            state.IsKnown = channel.ConfirmedValue.HasValue;
            state.LastValue = channel.ConfirmedValue;
        }
    }
}
