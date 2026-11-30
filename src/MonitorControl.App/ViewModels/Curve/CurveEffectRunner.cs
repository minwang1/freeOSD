using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MonitorControl.App.Diagnostics;
using MonitorControl.App.Services;
using MonitorControl.Core.Models;

namespace MonitorControl.App.ViewModels.Curve;

/// <summary>
/// 曲线状态的副作用执行器：加载、持久化、发布与淘汰都从这里发起，调用方只 <see cref="Dispatch"/> 动作。
///
/// 三个关键约束：
/// 1. **每显示器串行**：同一显示器的加载/保存共用一条串行队列，因此旧快照的写入一定排在新快照之前，
///    淘汰后重插的显示器也不会与上一次尚未完成的写入并发。
/// 2. **防抖与 Flush 共用队列**：<see cref="SchedulePersist"/> 的防抖与切换/退出时的
///    <see cref="FlushAsync"/> 进入同一条队列，Flush 会取消防抖、把最新快照排队后再等待队列排空。
/// 3. **结果绑定版本**：保存/加载完成时带上发起时的 Generation 与 Revision，由归约器判定是否过期；
///    迟到的结果不会复活被淘汰的页面，也不会覆盖更新后的文档。
///
/// 保存失败不改变加载状态与暂停原因，只把该显示器标记为 <see cref="CurveSaveStatus.Failed"/>：
/// 内存态与已发布的调度快照继续有效，下一次变更或显式重试会重新排队。
/// </summary>
public sealed class CurveEffectRunner
{
    private readonly CurvePageCache _cache;
    private readonly Func<MonitorCurveSettings, CancellationToken, Task<CurveSaveResult>> _saveAsync;
    private readonly Action<CurveMonitorState, CurveMonitorState> _stateChanged;
    private readonly TimeSpan _debounce;
    private readonly object _gate = new();
    private readonly Dictionary<MonitorId, MonitorQueue> _queues = new();
    private int _disposed;

    /// <param name="cache">按显示器分区的状态缓存。</param>
    /// <param name="saveAsync">写入一份曲线文档。</param>
    /// <param name="stateChanged">状态真正变化后的回调（发布快照、刷新当前页）。</param>
    /// <param name="debounce">保存防抖时长；默认 400 ms。</param>
    public CurveEffectRunner(
        CurvePageCache cache,
        Func<MonitorCurveSettings, CancellationToken, Task<CurveSaveResult>> saveAsync,
        Action<CurveMonitorState, CurveMonitorState> stateChanged,
        TimeSpan? debounce = null)
    {
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _saveAsync = saveAsync ?? throw new ArgumentNullException(nameof(saveAsync));
        _stateChanged = stateChanged ?? throw new ArgumentNullException(nameof(stateChanged));
        _debounce = debounce ?? TimeSpan.FromMilliseconds(400);
    }

    /// <summary>
    /// 归约一次动作。身份不符、版本过期或没有实际变化的动作被忽略（不触发回调、不排队保存）。
    /// 已提交文档变化且文档可用时，这里同时是持久化 Effect 的入口。
    /// </summary>
    public void Dispatch(CurveAction action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (Volatile.Read(ref _disposed) != 0) return;

        if (!_cache.TryUpdate(action, out var previous, out var updated) || previous is null || updated is null) return;

        try
        {
            _stateChanged(previous, updated);
        }
        catch (Exception exception)
        {
            DiagnosticLog.Write("WARN", "curve.page.state.failed",
                $"monitor={action.MonitorId.Value}; errorType={exception.GetType().Name}; message={exception.Message}");
        }

        // 持久化 Effect：只有"已提交文档变化且文档可用"才排队保存。
        if (updated.SaveStatus == CurveSaveStatus.Dirty && updated.IsReady)
        {
            SchedulePersist(action.MonitorId);
        }
    }

    /// <summary>
    /// 请求读取一台显示器（缓存未命中时）。同一显示器的重复请求合并：读取期间到达的请求只记一次
    /// "再读一次"，读取结束后补一次，不会并发读同一个文件。
    /// </summary>
    /// <param name="id">目标显示器。</param>
    /// <param name="identity">载入时观察到的身份字符串。</param>
    /// <param name="load">
    /// 实际读取：返回带给定 Generation 的完整状态（文档 + 能力范围 + Kelvin 码表）。
    /// 调用方在请求时捕获能力范围，因此读取续体不会读到别的显示器的绑定控件。
    /// </param>
    public void RequestLoad(
        MonitorId id,
        string identity,
        Func<long, CancellationToken, Task<CurveMonitorState>> load)
    {
        ArgumentNullException.ThrowIfNull(load);
        if (Volatile.Read(ref _disposed) != 0) return;

        var queue = GetQueue(id);
        lock (_gate)
        {
            if (queue.IsLoading)
            {
                queue.LoadRequestedAgain = true;
                return;
            }

            queue.IsLoading = true;
        }

        _ = LoadAsync(id, identity, queue, load);
    }

    /// <summary>已提交文档变化后排队一次防抖保存。</summary>
    public void SchedulePersist(MonitorId id)
    {
        if (Volatile.Read(ref _disposed) != 0) return;

        var queue = GetQueue(id);
        CancellationTokenSource? previous;
        CancellationToken token;
        lock (_gate)
        {
            previous = queue.Debounce;
            queue.Debounce = new CancellationTokenSource();
            token = queue.Debounce.Token;
            queue.PendingSave = true;
        }

        if (previous is not null)
        {
            try
            {
                previous.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // 与上一次防抖的竞态：它已经完成并释放了自己。
            }

            previous.Dispose();
        }

        _ = PersistAfterDelayAsync(queue, token);
    }

    /// <summary>
    /// 立即落盘一台显示器的最新快照并等待该显示器的队列排空。切换显示器/退出前调用。
    /// 失败不抛异常：错误已经通过 <see cref="CurveAction.SaveFailed"/> 进入状态，内存态与错误提示保留。
    /// </summary>
    public Task FlushAsync(MonitorId id)
    {
        var queue = GetQueue(id);
        lock (_gate)
        {
            CancelDebounce(queue);
            queue.PendingSave = false;
        }

        if (_cache.TryGet(id) is { IsReady: true, SaveStatus: CurveSaveStatus.Dirty or CurveSaveStatus.Failed })
        {
            Enqueue(queue, () => SaveCurrentAsync(id));
        }

        lock (_gate)
        {
            return queue.Tail;
        }
    }

    /// <summary>退出前落盘全部显示器；单台失败不影响其他显示器。</summary>
    public async Task FlushAllAsync()
    {
        foreach (var state in _cache.All())
        {
            await FlushAsync(state.MonitorId).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 淘汰一台显示器：取消防抖与尚未开始的保存，并从缓存移除。
    /// 队列本身保留（不删除），因此重插后的写入仍排在这次淘汰前尚未完成的写入之后。
    /// </summary>
    public void Evict(MonitorId id)
    {
        var queue = GetQueue(id);
        lock (_gate)
        {
            CancelDebounce(queue);
            queue.PendingSave = false;
        }

        _cache.Evict(id);
    }

    /// <summary>释放全部待处理工作；进行中的写入会跑完（与调度器一致，不打断硬件写入）。</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        List<MonitorQueue> queues;
        lock (_gate)
        {
            queues = _queues.Values.ToList();
            foreach (var queue in queues)
            {
                CancelDebounce(queue);
                queue.PendingSave = false;
            }
        }

        _ = FlushAllAsync();
    }

    private async Task LoadAsync(
        MonitorId id,
        string identity,
        MonitorQueue queue,
        Func<long, CancellationToken, Task<CurveMonitorState>> load)
    {
        // 版本在请求时绑定：淘汰/重插后同一显示器的 Generation 已经不同，迟到的结果会被归约器拒绝。
        var generation = _cache.GetOrAddLoading(id, identity).Generation;
        Dispatch(new CurveAction.PageLoading(id, generation));

        CurveMonitorState loaded;
        try
        {
            loaded = await load(generation, CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            loaded = LoadFailure(id, identity, generation, "load-canceled");
        }
        catch (Exception exception)
        {
            DiagnosticLog.Write("WARN", "curve.page.load.failed",
                $"monitor={id.Value}; errorType={exception.GetType().Name}; message={exception.Message}");
            loaded = LoadFailure(id, identity, generation, $"load-threw:{exception.GetType().Name}");
        }

        Dispatch(new CurveAction.PageLoaded(id, generation, loaded));

        bool again;
        lock (_gate)
        {
            queue.IsLoading = false;
            again = queue.LoadRequestedAgain;
            queue.LoadRequestedAgain = false;
        }

        if (again) RequestLoad(id, identity, load);
    }

    private static CurveMonitorState LoadFailure(MonitorId id, string identity, long generation, string reason)
    {
        var state = CurveMonitorState.CreateLoading(id, identity, generation);
        return CurveStateReducer.Reduce(state, new CurveAction.PageLoadFailed(id, generation, reason));
    }

    private async Task PersistAfterDelayAsync(MonitorQueue queue, CancellationToken token)
    {
        try
        {
            await Task.Delay(_debounce, token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException)
        {
            // 更新的编辑取代了这次防抖，或防抖已被释放。
            return;
        }

        if (token.IsCancellationRequested) return;

        bool pending;
        lock (_gate)
        {
            pending = queue.PendingSave;
            queue.PendingSave = false;
        }

        if (pending) Enqueue(queue, () => SaveCurrentAsync(queue.Id));
    }

    private async Task SaveCurrentAsync(MonitorId id)
    {
        if (_cache.TryGet(id) is not { IsReady: true, SaveStatus: CurveSaveStatus.Dirty or CurveSaveStatus.Failed } state) return;

        // 快照捕获：await 期间用户可能继续编辑，本次写入只负责它抓到的那个 Revision。
        var settings = state.Settings;
        var revision = state.Revision;
        var generation = state.Generation;

        CurveSaveResult result;
        try
        {
            result = await _saveAsync(settings, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            DiagnosticLog.Write("WARN", "curve.page.save.failed",
                $"monitor={id.Value}; errorType={exception.GetType().Name}; message={exception.Message}");
            Dispatch(new CurveAction.SaveFailed(id, generation, revision, $"save-threw:{exception.GetType().Name}"));
            return;
        }

        if (result.Saved)
        {
            DiagnosticLog.Write("INFO", "curve.settings.saved",
                $"monitor={id.Value}; schema={CurveSettingsStore.CurrentSchemaVersion}; autoEnabled={settings.AutoEnabled}; saved=True; reason=<none>");
            Dispatch(new CurveAction.SaveSucceeded(id, generation, revision));
            return;
        }

        DiagnosticLog.Write("WARN", "curve.settings.saved",
            $"monitor={id.Value}; schema={CurveSettingsStore.CurrentSchemaVersion}; autoEnabled={settings.AutoEnabled}; saved=False; reason={result.FailureReason ?? "<none>"}");
        Dispatch(new CurveAction.SaveFailed(id, generation, revision, result.FailureReason ?? "save-failed"));
    }

    private MonitorQueue GetQueue(MonitorId id)
    {
        lock (_gate)
        {
            if (_queues.TryGetValue(id, out var existing)) return existing;

            var queue = new MonitorQueue(id);
            _queues[id] = queue;
            return queue;
        }
    }

    private static void CancelDebounce(MonitorQueue queue)
    {
        if (queue.Debounce is not { } debounce) return;

        queue.Debounce = null;
        try
        {
            debounce.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 防抖已经完成并释放了自己。
        }

        debounce.Dispose();
    }

    /// <summary>把一次写入追加到该显示器的串行队列；队列本身保证顺序，异常只记录不外泄。</summary>
    private void Enqueue(MonitorQueue queue, Func<Task> work)
    {
        lock (_gate)
        {
            queue.Tail = queue.Tail
                .ContinueWith(
                    _ => RunAsync(queue.Id, work),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default)
                .Unwrap();
        }
    }

    private static async Task RunAsync(MonitorId id, Func<Task> work)
    {
        try
        {
            await work().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // 单次写入失败已经通过 SaveFailed/PageLoadFailed 表达；队列必须继续服务后续写入。
            DiagnosticLog.Write("WARN", "curve.page.effect.failed",
                $"monitor={id.Value}; errorType={exception.GetType().Name}; message={exception.Message}");
        }
    }

    /// <summary>一台显示器的串行队列。对象在淘汰后保留，因此重插不会与未完成的旧写入并发。</summary>
    private sealed class MonitorQueue(MonitorId id)
    {
        public MonitorId Id { get; } = id;

        /// <summary>该显示器上一次写入完成后的任务；新的写入接在它后面。</summary>
        public Task Tail { get; set; } = Task.CompletedTask;

        /// <summary>防抖中的保存；取消防抖即取消这次排队。</summary>
        public CancellationTokenSource? Debounce { get; set; }

        /// <summary>有一次尚未排队的保存请求（防抖期间被置位，触发时消费）。</summary>
        public bool PendingSave { get; set; }

        /// <summary>一次加载正在进行。</summary>
        public bool IsLoading { get; set; }

        /// <summary>加载期间又收到一次请求。</summary>
        public bool LoadRequestedAgain { get; set; }
    }
}
