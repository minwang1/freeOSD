using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Threading;
using MonitorControl.App.Diagnostics;
using MonitorControl.App.Services;
using MonitorControl.App.ViewModels.Curve;
using MonitorControl.Core.Abstractions;
using MonitorControl.Core.Models;
using MonitorControl.Core.Services;
using MonitorControl.Core.Settings;
using CurvePageStatusEnum = MonitorControl.Core.Models.CurvePageStatus;

namespace MonitorControl.App.ViewModels;

public sealed partial class ControlViewModel : ObservableObject
{
    /// <summary>
    /// Resolves the display label for one color-temperature code: the monitor's own description
    /// wins, then the standard Kelvin mapping, then a localized "custom color temperature" label.
    /// The VCP value is never changed, only the text the user reads.
    /// </summary>
    private static Func<uint, string> CreateColorTemperatureLabelResolver(VcpControlViewModel? temperatureControl)
    {
        var deviceLabels = new Dictionary<uint, string>();
        if (temperatureControl is not null)
        {
            foreach (var option in temperatureControl.Options)
            {
                if (CurveDisplayLabels.IsReadable(option.Label)) deviceLabels[option.Value] = option.Label;
            }
        }

        return value => CurveDisplayLabels.DescribeColorTemperature(value, deviceLabels);
    }

    /// <summary>
    /// 每个通道一行界面状态：图表、手动曲线、自动槽、自动模式勾选与白天/夜间配方。
    ///
    /// 列表在这里构建一次，顺序取 <see cref="CurveChannels.All"/>（即界面顺序）。通道的数据都在
    /// <see cref="CurveChannelViewModel"/> 自己身上，所以新增一个通道时本文件不需要任何改动。
    ///
    /// 这些是可观察包装，不是第二份已提交文档状态：已提交文档只在 <see cref="CurvePageCache"/> 里
    /// 按 <see cref="MonitorId"/> 分区保存，界面在换页时从缓存投影。
    /// </summary>
    private readonly List<CurveChannelViewModel> _curveChannels = BuildCurveChannels();

    /// <summary>曲线页按顺序显示的通道，绑定给两个 ItemsControl（勾选行与图表卡片）。</summary>
    public IReadOnlyList<CurveChannelViewModel> Curves => _curveChannels;

    private CurveAutoViewModel? _curveAuto;

    /// <summary>
    /// 自动曲线页面模型。绑定期间才创建：它持有 <see cref="Curves"/> 的引用，
    /// 用字段初始化器会依赖两个只读字段的初始化顺序。
    /// </summary>
    public CurveAutoViewModel CurveAuto => _curveAuto ??= new CurveAutoViewModel(_curveChannels);

    private static List<CurveChannelViewModel> BuildCurveChannels()
    {
        var channels = new List<CurveChannelViewModel>(CurveChannels.All.Count);
        foreach (var definition in CurveChannels.All)
        {
            channels.Add(new CurveChannelViewModel(definition));
        }

        return channels;
    }

    /// <summary>取一个通道的界面状态；未登记的枚举值只可能是代码错误。</summary>
    private CurveChannelViewModel Channel(CurveControlKind kind)
    {
        foreach (var channel in _curveChannels)
        {
            if (channel.Kind == kind) return channel;
        }

        throw new ArgumentOutOfRangeException(nameof(kind), kind, "未登记的曲线通道。");
    }

    /// <summary>通道自己的图表编辑器。</summary>
    private CurveChartViewModel Chart(CurveControlKind kind) => Channel(kind).Chart;

    // ---- 按显示器分区的状态缓存与 Effect ----

    /// <summary>按 <see cref="MonitorId"/> 分区的曲线页面状态；曲线页唯一的已提交文档事实来源。</summary>
    private readonly CurvePageCache _curvePages = new();

    private CurveEffectRunner? _curveEffects;

    /// <summary>
    /// 加载/持久化/发布/淘汰 Effect。延迟创建：它依赖 <see cref="_curveStore"/>，
    /// 而字段初始化器早于构造函数体。
    /// </summary>
    private CurveEffectRunner CurveEffects => _curveEffects ??= new CurveEffectRunner(
        _curvePages,
        SaveCurveDocumentAsync,
        OnCurvePageStateChanged);

    /// <summary>
    /// 程序化更新图表/开关时置位：这些更新会触发图表的 <c>SettingsChanged</c>，
    /// 但它们是"把已提交状态画出来"，不是用户编辑，绝不能再写回文档。
    /// </summary>
    private bool _isUpdatingCurveCharts;

    /// <summary>
    /// 当前显示器的曲线文件读不懂且普通保存已被拒绝：此时界面才提供"重建曲线文件"。
    /// 这是每台显示器自己的状态，随换页一起切换，不会从上一台泄漏到下一台。
    /// </summary>
    private bool _curveFileUnusable;

    /// <summary>
    /// 按显示器暂存的未保存草稿：切换显示器时把上一台的草稿收起来，切回来再恢复，
    /// 因此草稿不会被"换页"静默丢弃，也不会贴到另一台显示器上。
    /// </summary>
    private readonly Dictionary<MonitorId, Dictionary<CurveControlKind, CurveDraftSnapshot>> _curveDrafts = new();

    /// <summary>一个通道的未保存草稿：当前锚点与它开始编辑时的基线。</summary>
    private sealed record CurveDraftSnapshot(IReadOnlyList<CurvePoint> Points);

    /// <summary>Last recipe that parsed; a half-typed field can never reach the store or a display.</summary>
    private CurveAutoSettings _autoRecipe = new();

    /// <summary>
    /// Identity of the monitor whose curves are loaded, or null when none is.
    ///
    /// Written on the UI thread only, but read from the scheduler's write path after awaiting the
    /// device gate, so it is backed by a string that is published with <see cref="Volatile"/>: without
    /// that the background read could observe a stale identity and write one monitor's curve value to
    /// another. The string is the identity itself (<see cref="MonitorId.Value"/>), which is immutable,
    /// so publishing the reference publishes the value.
    /// </summary>
    private string? _curveMonitorIdValue;

    internal MonitorId? CurveMonitorId
    {
        get => Volatile.Read(ref _curveMonitorIdValue) is { } value ? new MonitorId(value) : null;
        set => Volatile.Write(ref _curveMonitorIdValue, value?.Value);
    }

    /// <summary>当前显示器的已提交状态；没有选中显示器或页面仍在载入时为 null。</summary>
    private CurveMonitorState? CurrentCurvePage =>
        CurveMonitorId is { } id ? _curvePages.TryGet(id) : null;

    /// <summary>
    /// 当前显示器的曲线页状态栏文案（载入失败、重建结果等）。Held in its canonical form and rendered
    /// on read, so a language switch re-renders the line instead of leaving the previous language there.
    /// </summary>
    private CanonicalText? _curvePageStatus;

    public string CurvePageStatus => _curvePageStatus?.Render() ?? string.Empty;

    /// <summary>Stores the page status in its canonical form.</summary>
    private void SetCurvePageStatus(CanonicalText? text) => SetField(ref _curvePageStatus, text, nameof(CurvePageStatus));

    /// <summary>
    /// True while the selected monitor's stored curve file is unreadable and every later save is
    /// therefore refused. That is the only situation in which offering to rebuild the file makes
    /// sense; it is reset whenever a monitor is loaded or cleared.
    /// </summary>
    public bool CanResetCurveFile
    {
        get => _curveFileUnusable;
        private set
        {
            if (!SetField(ref _curveFileUnusable, value)) return;
            if (_resetCurveFileCommand is not null) _resetCurveFileCommand.RaiseCanExecuteChanged();
        }
    }

    /// <summary>重建当前显示器那份读不懂的曲线文件：先留一份 corrupt 副本，再写入当前曲线。</summary>
    public ICommand ResetCurveFileCommand => _resetCurveFileCommand ??= new AsyncCommand(ResetCurveFileAsync, () => CanResetCurveFile);

    private AsyncCommand? _resetCurveFileCommand;

    private bool _isCurveTab;

    public bool IsCurveTab
    {
        get => _isCurveTab;
        set
        {
            if (!SetField(ref _isCurveTab, value)) return;
            if (value) { _isProfilesTab = false; _isSettingsTab = false; _isColorManagementTab = false; }
            OnPropertyChanged(nameof(IsControlTab));
            OnPropertyChanged(nameof(IsProfilesTab));
            OnPropertyChanged(nameof(IsSettingsTab));
            OnPropertyChanged(nameof(IsColorManagementTab));
            // The unsaved-draft bar floats over this page, so it must follow page changes too.
            OnPropertyChanged(nameof(HasCurveDraftVisible));
        }
    }

    /// <summary>
    /// Label for a color-temperature code, using the shared display formatter. Without a device
    /// description (background scheduler thread) the same Kelvin table and fallback apply.
    /// </summary>
    private static string DescribeTemperatureOption(uint value) =>
        CurveDisplayLabels.DescribeColorTemperature(value);

    // ---- 载入 / 换页 ----

    /// <summary>
    /// 载入一台显示器的曲线页。
    ///
    /// 缓存命中时只做一次纯内存换页：不读盘、不清空、不经过"开关关闭"的中间态，因此切换显示器后
    /// 开关显示与 VM 一定一致。未命中时才创建 Loading 状态并异步读取（同一显示器的重复请求由
    /// Effect 合并），读取完成后由状态回调换页。
    /// </summary>
    private Task LoadCurvePageAsync(MonitorDescriptor monitor, MonitorCapabilities capabilities, long loadVersion)
    {
        if (loadVersion != Volatile.Read(ref _loadVersion) || SelectedMonitor?.Id != monitor.Id) return Task.CompletedTask;

        // 能力范围在请求时捕获：读取续体可能落在别的选择之后，届时绑定控件已属于另一台显示器。
        var captured = BuildCurvePageCapabilities(monitor, capabilities);
        var page = _curvePages.TryGet(monitor.Id);

        if (page is null)
        {
            // 未命中：显示中性的"正在读取"，绝不让上一台的曲线留在新显示器名下。
            ShowCurvePageLoading(monitor.Id);
            _curvePages.GetOrAddLoading(monitor.Id, monitor.Id.Value);
            CurveEffects.RequestLoad(
                monitor.Id,
                monitor.Id.Value,
                (generation, token) => LoadCurvePageDocumentAsync(monitor, captured, generation, token));
            return Task.CompletedTask;
        }

        // 载入中：等读取完成后由 OnCurvePageStateChanged 换页，这里不做任何清空。
        if (page.LoadStatus == CurvePageStatusEnum.Loading)
        {
            ShowCurvePageLoading(monitor.Id);
            return Task.CompletedTask;
        }

        // 命中：能力可能已变化（重扫、线材重插），先同步范围（无 I/O），再换页。
        DispatchCurveAction(new CurveAction.CapabilitiesChanged(
            monitor.Id,
            page.Generation,
            captured.Ranges.Values.ToArray(),
            captured.KelvinCodes));

        SwapToPage(monitor.Id);
        EnsureFreshCurves();
        return Task.CompletedTask;
    }

    /// <summary>
    /// 读取一台显示器的曲线文档并组装成 <see cref="CurveMonitorState"/>（Effect 的加载委托）。
    /// 磁盘 I/O 只在这里发生；失败不抛异常，而是返回 Unusable 状态，文件保持原样。
    /// </summary>
    private async Task<CurveMonitorState> LoadCurvePageDocumentAsync(
        MonitorDescriptor monitor,
        CurvePageCapabilities capabilities,
        long generation,
        CancellationToken cancellationToken)
    {
        var identity = monitor.Id.Value;
        CurveLoadResult load;
        try
        {
            load = await _curveStore.LoadAsync(monitor.Id, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            DiagnosticLog.Write("WARN", "curve.settings.load.failed",
                $"monitor={identity}; errorType={exception.GetType().Name}; message={exception.Message}");
            load = CurveLoadResult.Failed($"load-threw:{exception.GetType().Name}", CurveLoadFailure.Unreadable);
        }

        var usable = load.Status != CurveLoadStatus.Failed;
        var settings = load.Settings ?? CreateDefaultCurveSettings(identity, capabilities.Ranges);
        var pause = !usable
            ? CurveTaskPause.DocumentUnusable
            : capabilities.HasCapabilityData ? CurveTaskPause.None : CurveTaskPause.CapabilitiesUnknown;

        var state = new CurveMonitorState(
            monitor.Id,
            identity,
            usable ? CurvePageStatusEnum.Ready : CurvePageStatusEnum.Unusable,
            usable ? null : load.FailureReason,
            usable ? false : load.CanRebuild,
            CurveSaveStatus.Clean,
            null,
            settings,
            capabilities.Ranges,
            capabilities.KelvinCodes,
            pause,
            generation,
            0);

        // 首次进入可调度集合前，若该显示器自己的自动模式已开启，先按它的配方/时区/范围生成今天的曲线，
        // 避免先把昨天的锚点发布出去、最长等 5 分钟定时器才刷新。
        var refreshed = false;
        if (pause == CurveTaskPause.None && state.IsAutoEnabled &&
            TryRefreshPageCurves(state, DateTimeOffset.UtcNow, out var updated))
        {
            state = state with { Settings = updated };
            refreshed = true;
        }

        // 需要写回磁盘的两种情况：首次生成的当天曲线，以及 schema 1–5 → 6 的迁移结果。
        // 标记为 Dirty 让持久化 Effect 排队保存；失败只记录，原文件保持不变，下次读取会再试。
        var migrated = usable && load.MigratedFromLegacySchema;
        if (refreshed || migrated)
        {
            state = state with { SaveStatus = CurveSaveStatus.Dirty, Revision = state.Revision + 1 };
        }

        DiagnosticLog.Write(usable ? "INFO" : "WARN", "curve.task.loaded",
            $"monitor={identity}; status={load.Status}; schema={load.SourceSchemaVersion}; autoEnabled={settings.AutoEnabled}; pause={pause}; " +
            $"channels={DescribeRuntimeChannels(capabilities.Ranges)}");

        return state;
    }

    /// <summary>
    /// 目标页面还没就绪时把界面切到中性的"正在读取"。当前显示的就是这一页时什么都不做，
    /// 因此重复请求不会把已经画好的曲线擦掉。
    /// </summary>
    private void ShowCurvePageLoading(MonitorId id)
    {
        if (CurveMonitorId is { } current && Equals(current, id)) return;
        ClearCurvePageView("正在读取曲线设置…");
    }

    /// <summary>
    /// 把一台显示器的已提交状态投影到界面。纯内存操作：不读盘、不清空、不经过中间态，
    /// 因此切换显示器时开关与图表一定同时到位。
    /// </summary>
    private void SwapToPage(MonitorId id)
    {
        if (_curvePages.TryGet(id) is not { } page) return;

        var previous = CurveMonitorId;
        CurveMonitorId = id;
        _isUpdatingCurveCharts = true;
        try
        {
            if (page.IsReady)
            {
                _autoRecipe = page.Settings.Auto ?? new CurveAutoSettings();
                CurveAuto.LoadRecipe(_autoRecipe);
                CurveAuto.SetValidation(null);
                CurveAuto.SetStatus(null);
                CurveAuto.SetSummary(null);

                foreach (var definition in CurveChannels.All)
                {
                    var channel = Channel(definition.Kind);
                    var slot = page.Settings.Channel(definition.Kind);
                    // Auto 槽为 null 表示"从未生成"，按默认勾选处理（与后台任务一致）。
                    channel.LoadSelection(slot.Auto?.Selected ?? true);
                    LoadCurveInto(channel.Chart, page.EffectiveCurve(definition.Kind), RangeFor(page, definition.Kind));
                }

                RestoreDrafts(id, page);
                SetCurvePageStatus(DescribeLoadedPageStatus(page));
                // 只有确认坏掉的文档才给"重建曲线文件"；"完好但读不懂"与"打不开"都不提供。
                CanResetCurveFile = page.CanRebuild;
                ApplyCurveTimeZone(page.Settings.Auto?.TimeZoneId);
            }
            else if (page.LoadStatus == CurvePageStatusEnum.Unusable)
            {
                // 文档不可用：界面按当前数值显示并说明原因，绝不覆盖原文件。
                _autoRecipe = new CurveAutoSettings();
                CurveAuto.LoadRecipe(_autoRecipe);
                CurveAuto.SetValidation(null);
                CurveAuto.SetStatus(null);
                CurveAuto.SetSummary(null);
                var failure = new CanonicalText("读取曲线设置失败。");
                foreach (var definition in CurveChannels.All)
                {
                    var channel = Channel(definition.Kind);
                    channel.LoadSelection(true);
                    channel.Chart.Clear(failure);
                }

                SetCurvePageStatus(new CanonicalText("读取曲线设置失败，请重新选择显示器重试。"));
                CanResetCurveFile = page.CanRebuild;
            }
            else
            {
                // Loading：保持当前界面不动（不闪回"未选择显示器"）。
                return;
            }
        }
        finally
        {
            _isUpdatingCurveCharts = false;
        }

        // 开关是每台显示器自己的来源模式：这里显式回写并请求视图刷新，不能依赖 TwoWay 绑定
        // （控件在载入期间可能被禁用，排队的目标更新会被吞掉）。
        SetCurveAutoEnabled("page-swap", page.Settings.AutoEnabled, DescribeSwapReason(previous, id));
        OnPropertyChanged(nameof(CanToggleCurveAuto));
        RaiseCurveDraftStateChanged();
        DiagnosticLog.Write("INFO", "curve.page.swapped",
            $"monitor={id.Value}; previous={previous?.Value ?? "<none>"}; status={page.LoadStatus}; auto={page.Settings.AutoEnabled}; revision={page.Revision}");
    }

    private static string DescribeSwapReason(MonitorId? previous, MonitorId current) =>
        previous is null ? "no-previous-page" : "monitor-switched";

    /// <summary>页面状态栏：载入成功/首次创建时说明来源，失败时说明文件没有被改写。</summary>
    private static CanonicalText DescribeLoadedPageStatus(CurveMonitorState page) =>
        page.LoadError is not null
            ? new CanonicalText(
                page.CanRebuild
                    ? "此显示器保存的曲线文件已损坏，文件没有被改写。界面暂按当前数值显示，且不会覆盖该文件。可点上方“重建曲线文件”用当前曲线覆盖它（旧文件会另存为 corrupt 副本）。"
                    : "此显示器保存的曲线文件不可用，文件没有被改写。界面暂按当前数值显示，且不会覆盖该文件。")
            : new CanonicalText("已加载此显示器保存的曲线设置。");

    /// <summary>
    /// 清掉曲线页的界面状态（没有选中显示器时）。不动任何后台任务：其他显示器的页面与调度快照
    /// 继续有效，只是当前编辑/展示被撤下。
    /// </summary>
    private void ClearCurvePageView(string reason)
    {
        CurveMonitorId = null;
        _autoRecipe = new CurveAutoSettings();
        _isUpdatingCurveCharts = true;
        try
        {
            CurveAuto.LoadRecipe(_autoRecipe);
            CurveAuto.SetValidation(null);
            CurveAuto.SetStatus(null);
            CurveAuto.SetSummary(null);
            foreach (var definition in CurveChannels.All)
            {
                var channel = Channel(definition.Kind);
                // 选择状态不是显示器数据，回到默认勾选，避免把上一台的"未勾选"带给下一台。
                channel.LoadSelection(true);
                channel.Chart.Clear(new CanonicalText(reason));
            }
        }
        finally
        {
            _isUpdatingCurveCharts = false;
        }

        _curveDraftHintShown = null;
        // The key goes with the text: the next display may have the same date and coordinates, and it
        // must be judged on its own rather than by a leftover hit from this one.
        SetLocationWarning(null);
        CanResetCurveFile = false;
        SetCurvePageStatus(new CanonicalText(reason));
        SetCurveAutoEnabled("no-monitor-clear", false, "no-monitor-selected");
        DiagnosticLog.Write("INFO", "curve.page.cleared", $"reason={reason}");
    }

    /// <summary>草稿按显示器暂存：换页时收起上一台的草稿，切回来再恢复。</summary>
    private void StashDrafts(MonitorId id)
    {
        Dictionary<CurveControlKind, CurveDraftSnapshot>? drafts = null;
        foreach (var channel in _curveChannels)
        {
            if (!channel.Chart.HasDraft) continue;
            (drafts ??= []).Add(channel.Kind, new CurveDraftSnapshot(channel.Chart.DraftPoints));
        }

        if (drafts is null)
        {
            _curveDrafts.Remove(id);
            return;
        }

        _curveDrafts[id] = drafts;
    }

    private void RestoreDrafts(MonitorId id, CurveMonitorState page)
    {
        if (!_curveDrafts.TryGetValue(id, out var drafts)) return;

        foreach (var (kind, draft) in drafts)
        {
            var chart = Chart(kind);
            if (!chart.IsReady) continue;
            chart.RestoreDraft(page.EffectiveCurve(kind), RangeFor(page, kind), draft.Points);
        }
    }

    private CurveDeviceRange RangeFor(CurveMonitorState page, CurveControlKind kind) =>
        page.Ranges.TryGetValue(kind, out var range) ? range : Chart(kind).Range;

    /// <summary>请求时捕获的能力范围：选中显示器用刚读到的绑定控件，其余显示器用 VCP 快照。</summary>
    private CurvePageCapabilities BuildCurvePageCapabilities(MonitorDescriptor monitor, MonitorCapabilities? capabilities)
    {
        if (capabilities is not null && SelectedMonitor is { } selected && Equals(selected.Id, monitor.Id))
        {
            var ranges = new Dictionary<CurveControlKind, CurveDeviceRange>(CurveChannels.All.Count);
            foreach (var definition in CurveChannels.All)
            {
                var target = ResolveCurveWriteTarget(definition.Kind);
                uint? current = target.Control is not null && target.Control.TryGetConfirmedValue(out var value)
                    ? value
                    : null;
                var maximum = target.Control is { } rangeControl && rangeControl.Maximum > 0
                    ? (uint)rangeControl.Maximum
                    : (uint?)null;
                ranges[definition.Kind] = definition.MapRange(capabilities, current, maximum);
            }

            return new CurvePageCapabilities(ranges, ReadKelvinCodes(), capabilities.VcpFeatures.Count > 0);
        }

        return TryBuildRuntimeRanges(monitor.Id, out var runtimeRanges, out var kelvinCodes)
            ? new CurvePageCapabilities(runtimeRanges, kelvinCodes, true)
            : new CurvePageCapabilities(UnknownRanges("能力范围未知"), new Dictionary<uint, double>(), false);
    }

    /// <summary>一次加载请求捕获的能力范围；读取续体不再读绑定控件（那时可能已属于另一台显示器）。</summary>
    private sealed record CurvePageCapabilities(
        IReadOnlyDictionary<CurveControlKind, CurveDeviceRange> Ranges,
        IReadOnlyDictionary<uint, double> KelvinCodes,
        bool HasCapabilityData);

    // ---- 动作派发与状态回调 ----

    /// <summary>把一次动作交给 Effect：归约、发布、按需排队保存都在那里完成。</summary>
    private void DispatchCurveAction(CurveAction action)
    {
        CurveEffects.Dispatch(action);
    }

    /// <summary>
    /// 状态真正变化后的回调（Effect 层，可能在后台线程）：发布调度集合并按需换页。
    /// 发布要读绑定控件，因此不在后台线程直接执行。
    /// </summary>
    private void OnCurvePageStateChanged(CurveMonitorState before, CurveMonitorState after)
    {
        PublishCurveSetFromAnyThread();

        // 保存失败只影响该显示器的保存状态与提示：内存态、Ready 与已发布快照都保持有效。
        if (after.SaveStatus == CurveSaveStatus.Failed && before.SaveStatus != CurveSaveStatus.Failed &&
            after.MonitorId == CurveMonitorId)
        {
            ReportCurveSave(after.SaveError);
        }

        // 任务刚从暂停恢复且该显示器自己的自动模式开启：在发布前先生成今天的曲线。
        if (before.Pause != CurveTaskPause.None && after.Pause == CurveTaskPause.None &&
            after.IsReady && after.IsAutoEnabled &&
            TryRefreshPageCurves(after, DateTimeOffset.UtcNow, out var refreshed))
        {
            DispatchCurveAction(new CurveAction.DocumentEdited(after.MonitorId, after.Generation, refreshed));
            return;
        }

        // 曲线关闭/暂停/任务失效：该显示器的曲线不再调度，必须撤销它的 Curve 候选，
        // 否则旧曲线的值会继续留在仲裁里压住手动设置。撤销会触发回退写入，因此交给门禁串行执行。
        var paused = before.Pause != after.Pause && after.Pause != CurveTaskPause.None;
        var unusable = before.LoadStatus != after.LoadStatus && after.LoadStatus != CurvePageStatusEnum.Ready;
        if (paused || unusable)
        {
            var reason = paused ? $"curve-paused:{after.Pause}" : $"curve-not-ready:{after.LoadStatus}";
            _ = RevokeCurveCandidatesAsync(after.MonitorId, reason);
        }

        // 自动模式关闭时调度器会继续使用手动曲线；只有手动通道自身被关闭，
        // 对应 VCP 曲线候选才应撤销并回退到下一来源。
        foreach (var definition in CurveChannels.All)
        {
            if (before.IsChannelEnabled(definition.Kind) && !after.IsChannelEnabled(definition.Kind) &&
                definition.VcpCode is { } code)
            {
                _ = RevokeCurveCandidateAsync(after.MonitorId, code, $"channel-disabled:{definition.Kind}");
            }
        }

        if (before.LoadStatus == after.LoadStatus) return;

        // 载入完成/失败：换页只改界面，不读盘。选中显示器已经切到这一台时才换，
        // 否则用户已经离开这页，不该被后台读取拉回来。
        if (SelectedMonitor is not { } selected || !Equals(selected.Id, after.MonitorId)) return;

        Dispatcher.UIThread.Post(() =>
        {
            if (SelectedMonitor is not { } still || !Equals(still.Id, after.MonitorId)) return;
            SwapToPage(after.MonitorId);
            EnsureFreshCurves();
        });
    }

    private void PublishCurveSetFromAnyThread()
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            RebuildAndPublishCurveSet();
            return;
        }

        Dispatcher.UIThread.Post(RebuildAndPublishCurveSet);
    }

    /// <summary>
    /// 在 UI 线程上同步选中显示器的任务并重新发布<strong>全部已发现显示器</strong>的不可变快照集合，
    /// 供后台调度器读取。选中显示器只是当前编辑/展示的那一台；其他显示器的任务独立存在，
    /// 不会因为切换选择而被删除或暂停。
    /// </summary>
    private void RebuildAndPublishSnapshot()
    {
        // 选中显示器的图表时区标记仍按当前配方刷新（纯展示，不影响后台任务）。
        if (CurrentCurvePage is { } page && SelectedMonitor is { } monitor && Equals(monitor.Id, page.MonitorId))
        {
            ApplyCurveTimeZone(_autoRecipe?.TimeZoneId);
        }

        RebuildAndPublishCurveSet();
    }

    /// <summary>
    /// Publishes the zone each chart expresses its anchors in, one curve at a time. A solar curve
    /// keeps the recipe's zone; a hand-drawn curve gets an empty string, which leaves it on the
    /// host's own local time.
    ///
    /// The decision is per curve rather than "is auto mode on", because turning the automatic mode
    /// off deliberately keeps the existing solar anchors: those anchors were generated in the
    /// recipe's zone and would be misread on a chart that fell back to local time.
    /// </summary>
    private void ApplyCurveTimeZone(string? timeZoneId)
    {
        var zoneId = timeZoneId ?? string.Empty;
        foreach (var channel in _curveChannels)
        {
            var chart = channel.Chart;
            chart.TimeZoneId = chart.Source == CurveSource.AutoSolar ? zoneId : string.Empty;
        }
    }

    /// <summary>
    /// 当前生效曲线（图表与调度共用的那一条）。已提交文档只在状态树里，界面不再持有第二份。
    /// </summary>
    private CurveSettings EffectiveSlot(CurveControlKind kind) =>
        CurrentCurvePage?.EffectiveCurve(kind) ?? CurveSettings.Create(false, Chart(kind).BaseValue);

    /// <summary>
    /// Shows one stored curve in its chart, keeping the chart's own wording for which one it is.
    /// The range comes from the chart rather than from the curve so a slot can be shown even when
    /// the device reported no capability the first time it was created.
    /// </summary>
    private static void LoadCurveInto(CurveChartViewModel chart, CurveSettings curve, CurveDeviceRange range)
    {
        if (curve.Source == CurveSource.AutoSolar)
        {
            chart.LoadAutoCurve(curve, range);
        }
        else
        {
            chart.LoadManualCurve(curve, range);
        }
    }

    /// <summary>
    /// Points one chart at whichever of its two curves is live. Used when the mode switch or a
    /// channel checkbox changes, which can swap the curve under the user without any anchor moving.
    /// A chart with an open draft is left alone: the draft is the user's edit and must not be
    /// replaced by a curve switch they did not ask for.
    /// </summary>
    private void RefreshDisplayedCurve(CurveControlKind kind)
    {
        var chart = Chart(kind);
        if (!chart.IsReady || chart.HasDraft) return;

        LoadCurveInto(chart, EffectiveSlot(kind), chart.Range);
    }

    /// <summary>Points every channel chart at whichever of its two curves is live, draft permitting.</summary>
    private void ShowEffectiveCurves()
    {
        _isUpdatingCurveCharts = true;
        try
        {
            foreach (var definition in CurveChannels.All)
            {
                RefreshDisplayedCurve(definition.Kind);
            }
        }
        finally
        {
            _isUpdatingCurveCharts = false;
        }
    }

    // ---- 图表/开关变更 → 动作 ----

    private void OnCurveSettingsChanged(object? sender, EventArgs e)
    {
        if (_isUpdatingCurveCharts) return;
        if (sender is not CurveChartViewModel chart) return;
        if (CurveMonitorId is not { } id || _curvePages.TryGet(id) is not { IsReady: true } page) return;

        var channel = _curveChannels.FirstOrDefault(item => ReferenceEquals(item.Chart, chart));
        if (channel is null) return;

        var kind = channel.Kind;

        // 通道开关（"是否写入这个通道"）只属于手动槽：它是用户对通道的偏好，与曲线来源无关。
        var manual = page.ManualCurve(kind);
        if (manual.IsEnabled != chart.IsEnabled)
        {
            DispatchCurveAction(new CurveAction.ChannelEnabledChanged(id, page.Generation, kind, chart.IsEnabled));
            return;
        }

        // 其余已提交变更（草稿保存为手动曲线、直接编辑手动曲线）都是"替换该通道的手动槽"。
        var captured = chart.Capture();
        var settings = page.Settings.WithChannel(
            kind,
            new CurveChannelSlot(kind, captured, page.AutoSlot(kind)));
        DispatchCurveAction(new CurveAction.DocumentEdited(id, page.Generation, settings));
    }

    /// <summary>
    /// 取消防抖并立即落盘当前显示器的曲线设置，用于切换显示器前防止锚点丢失。
    /// 落盘的是"这台显示器的配置"（槽位、配方、勾选）加上该显示器自己的来源模式；模式随文档一起
    /// 保存，不影响其他显示器。日志记录切换前的目标 monitor 与模式值，便于区分"切换前就已经关闭"
    /// 和"目标文档里保存为关闭"。
    /// </summary>
    private async Task FlushCurvesAsync()
    {
        if (CurveMonitorId is not { } id)
        {
            DiagnosticLog.Write("INFO", "curve.settings.flush",
                $"monitor=<none>; persistedAutoEnabled={CurveAuto.IsEnabled}; schema={CurveSettingsStore.CurrentSchemaVersion}; targetMonitorId={SelectedMonitor?.Id.Value ?? "<none>"}; saved=false");
            return;
        }

        var autoEnabled = CurveAuto.IsEnabled;
        DiagnosticLog.Write("INFO", "curve.settings.flush",
            $"monitor={id.Value}; persistedAutoEnabled={autoEnabled}; schema={CurveSettingsStore.CurrentSchemaVersion}; targetMonitorId={SelectedMonitor?.Id.Value ?? "<none>"}; saved=pending");
        await CurveEffects.FlushAsync(id);
    }

    /// <summary>用户显式操作后立刻落盘（防抖仍由 Effect 负责，这里只是把队列提前）。</summary>
    private Task PersistCurvePageNowAsync()
    {
        if (CurveMonitorId is not { } id) return Task.CompletedTask;
        return CurveEffects.FlushAsync(id);
    }

    private Task<CurveSaveResult> SaveCurveDocumentAsync(MonitorCurveSettings settings, CancellationToken cancellationToken) =>
        _curveStore.SaveAsync(settings, cancellationToken).AsTask();

    /// <summary>先落盘旧监视器曲线设置，再撤下当前页（其他显示器的任务继续运行）。</summary>
    private async Task FlushCurvesThenClearCurvesAsync(string reason)
    {
        await FlushCurvesAsync();
        StashDraftsAll();
        ClearCurvePageView(reason);
    }

    /// <summary>换页/清空前把当前页的草稿收起来，切回来时可以恢复。</summary>
    private void StashDraftsAll()
    {
        if (CurveMonitorId is not { } id) return;
        StashDrafts(id);
    }

    /// <summary>
    /// Translates a refused save into one fixed sentence. The store's own reason strings are
    /// technical, so they go to the log and the user gets a localized explanation instead.
    /// </summary>
    private void ReportCurveSave(string? reason)
    {
        if (reason is not null && reason.Contains("unreadable", StringComparison.OrdinalIgnoreCase))
        {
            DiagnosticLog.Write("WARN", "curve.settings.save.blocked", $"reason={reason}");
            SetCurvePageStatus(new CanonicalText("无法保存：此显示器已有一份无法读取的曲线文件，原文件已被保留且不会被覆盖。"));
            return;
        }

        DiagnosticLog.Write("WARN", "curve.settings.save.failed", $"reason={reason ?? "<none>"}");
        SetCurvePageStatus(new CanonicalText("保存曲线失败。"));
    }

    /// <summary>
    /// 读不懂的曲线文件会让后续每次保存都被拒绝，界面也就永远停在"无法保存"。这里是唯一的出口：
    /// 先把读不懂的旧文件另存一份，再用当前曲线重建它。旧文件是用户唯一的一份锚点数据，
    /// 所以宁可拒绝替换，也不在没有副本的情况下覆盖。
    /// </summary>
    private async Task ResetCurveFileAsync()
    {
        if (CurveMonitorId is not { } id) return;
        if (!CanResetCurveFile) return;
        if (ConfirmCurveFileResetAsync is null) return;
        if (!await ConfirmCurveFileResetAsync()) return;
        if (_curvePages.TryGet(id) is not { } page) return;

        var settings = page.Settings;
        SetCurvePageStatus(new CanonicalText("正在重建曲线文件…"));
        try
        {
            var result = await _curveStore.ReplaceUnusableAsync(settings);
            if (!result.Saved)
            {
                DiagnosticLog.Write("WARN", "curve.settings.replace.failed",
                    $"monitor={id.Value}; reason={result.FailureReason}");
                SetCurvePageStatus(new CanonicalText("无法重建曲线文件：原文件已被保留，且没有被修改。"));
                return;
            }
        }
        catch (Exception exception)
        {
            DiagnosticLog.Write("WARN", "curve.settings.replace.failed",
                $"monitor={id.Value}; errorType={exception.GetType().Name}; message={exception.Message}");
            SetCurvePageStatus(new CanonicalText("重建曲线文件失败。"));
            return;
        }

        // 重建成功后这份文档已可读：把该页面恢复为 Ready 并解除暂停，否则后台任务会因为
        // DocumentUnusable 继续停着，界面却说"已重建"。
        var rebuilt = page with
        {
            LoadStatus = CurvePageStatusEnum.Ready,
            LoadError = null,
            CanRebuild = false,
            SaveStatus = CurveSaveStatus.Clean,
            SaveError = null,
            Pause = page.Pause == CurveTaskPause.DocumentUnusable ? CurveTaskPause.CapabilitiesUnknown : page.Pause
        };
        DispatchCurveAction(new CurveAction.PageLoaded(id, page.Generation, rebuilt));
        CanResetCurveFile = false;
        SetCurvePageStatus(new CanonicalText("已重建曲线文件：当前曲线已保存，旧文件另存为 corrupt 副本。"));
        RebuildAndPublishCurveSet();
    }

    /// <summary>
    /// Writes one sampled curve value through the same serialized DDC/CI gate and backend that
    /// the control page uses. Called from the background scheduler, never from the UI thread's
    /// own device path.
    ///
    /// The target is identified by <paramref name="monitorId"/> (from the schedule snapshot) and the
    /// channel's VCP code — never by <see cref="SelectedMonitor"/> or the bound control lists — so a
    /// background monitor keeps running while the user edits another display. The per-monitor gate
    /// still serializes DDC/CI for the same display, and a generation check after the gate rejects a
    /// write whose monitor was removed or re-scanned while the write was queued.
    ///
    /// The readback update of a bound control is posted to the UI thread only when the written
    /// monitor is still the selected one; the device gate is always released before dispatching.
    /// </summary>
    public async Task<CurveWriteResult> WriteCurveOutputAsync(
        MonitorId monitorId,
        CurveControlKind kind,
        uint value,
        CancellationToken cancellationToken)
    {
        // 一次性取出暂停原因、generation 与候选代次：后台线程不在锁外读复合状态。
        if (!TryGetPageRuntimeState(monitorId, out var pause, out var generation))
        {
            return CurveWriteResult.Failed("该显示器已不在曲线任务中。");
        }

        if (pause != CurveTaskPause.None)
        {
            return CurveWriteResult.Failed("该显示器的曲线任务已暂停。");
        }

        // 代次在撤销候选时前进：等锁期间曲线被关闭/暂停/换屏，这次写入必须作废，
        // 不能在撤销之后重新留下候选或覆盖新来源的值。
        var epoch = CurveCandidateEpoch(monitorId);

        if (CurveChannels.Get(kind).VcpCode is not { } code)
        {
            return CurveWriteResult.Failed("当前显示器没有该控件。");
        }

        SettingWriteResult result;
        try
        {
            // 曲线与前台应用自动化在同一个仲裁器里竞争：这里只登记 Curve 候选，
            // 是否真的写设备由仲裁结果决定。等锁期间发生重新扫描、暂停、关闭或显示器被移除时，
            // 门禁内的 generation/暂停/代次复核会拦下写入，绝不会把旧值写到现在的屏幕上。
            result = await SubmitSettingAsync(
                monitorId,
                SettingId.Vcp(code),
                SettingSource.Curve,
                SettingValue.Raw(value),
                cancellationToken,
                validateUnderGate: () =>
                    TryGetPageRuntimeState(monitorId, out var currentPause, out var currentGeneration) &&
                    currentGeneration == generation &&
                    currentPause == CurveTaskPause.None &&
                    _curvePages.TryGet(monitorId) is { } currentPage &&
                    currentPage.IsChannelEnabled(kind) &&
                    CurveCandidateEpoch(monitorId) == epoch,
                staleMessage: "显示器曲线任务已变化，已跳过本次写入。").ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // 异常原文可能带 Win32 描述或设备路径，只能进日志；这个返回值会被写进调度状态并显示给用户，
            // 所以给一句固定说明，而不是把 exception.Message 传出去。
            DiagnosticLog.Write("WARN", "curve.vcp.write.failed",
                $"monitor={monitorId.Value}; kind={kind}; code=0x{code:X2}; value={value}; errorType={exception.GetType().Name}; message={exception.Message}");
            return CurveWriteResult.Failed("显示器没有响应。");
        }

        if (!result.Succeeded)
        {
            // 被更高优先级来源压住同样不是成功：调度器必须看到失败，而不是误以为曲线已经生效。
            // 压住是预期行为（手动/前台应用优先级更高），所以只记 INFO，避免诊断里出现假告警。
            DiagnosticLog.Write("INFO", "curve.vcp.write.skipped",
                $"monitor={monitorId.Value}; kind={kind}; code=0x{code:X2}; value={value}; outcome={result.Outcome}; message={result.Message}");
            return CurveWriteResult.Failed(result.Message ?? "显示器曲线任务已变化，已跳过本次写入。");
        }

        DiagnosticLog.Write("INFO", "curve.vcp.write.completed",
            $"monitor={monitorId.Value}; kind={kind}; code=0x{code:X2}; value={value}");

        // Keep the control page readback in sync when the written monitor is still the selected one.
        // The row is a bound view model, so this runs on the UI thread — after the gate is released,
        // and deliberately not awaited, so a busy UI thread can never hold up the scheduler's loop.
        if (CurveMonitorId is { } selected && string.Equals(selected.Value, monitorId.Value, StringComparison.Ordinal))
        {
            _ = Dispatcher.UIThread.InvokeAsync(
                () =>
                {
                    if (CurveMonitorId is not { } still ||
                        !string.Equals(still.Value, monitorId.Value, StringComparison.Ordinal))
                    {
                        return;
                    }

                    var control = ContinuousControls.Concat(DiscreteControls)
                        .FirstOrDefault(item => item.Code == code);
                    control?.SetReadValue(value);
                },
                DispatcherPriority.Background);
        }

        return CurveWriteResult.Applied();
    }

    /// <summary>Snapshots the bound monitor/control references. Must be called on the UI thread.</summary>
    private CurveWriteTarget ResolveCurveWriteTarget(CurveControlKind kind)
    {
        var monitor = SelectedMonitor;
        if (monitor is null) return new CurveWriteTarget(null, null);

        // 离散通道（色温）只能从离散控件表里找：它的写入值是可选值之一，不是任意数字。
        var definition = CurveChannels.Get(kind);
        var controls = definition.IsDiscrete ? DiscreteControls : ContinuousControls;
        var control = definition.VcpCode is { } code
            ? controls.FirstOrDefault(item => item.Code == code)
            : null;
        return new CurveWriteTarget(monitor, control);
    }

    private sealed record CurveWriteTarget(MonitorDescriptor? Monitor, VcpControlViewModel? Control);

    /// <summary>
    /// Receives scheduler outcomes from the background service and shows them on the UI thread.
    ///
    /// Only the selected monitor's diagnostics reach the curve page: other displays keep running as
    /// background tasks, but their lines must not overwrite what the user is reading. A
    /// <see cref="CurveScheduleDiagnostic.MonitorId"/> of <c>default</c> is the global "nothing is
    /// schedulable" notice and is always shown.
    ///
    /// The diagnostic is translated inside the dispatched callback, not before it: the message is
    /// generated from <see cref="LocalizationService"/>, whose language only the UI thread owns. Doing
    /// it here on the scheduler thread would show the previous language for one tick after a switch.
    /// </summary>
    public void OnCurveScheduleDiagnostic(CurveScheduleDiagnostic diagnostic)
    {
        if (diagnostic.MonitorId != default &&
            (CurveMonitorId is not { } selected ||
             !string.Equals(selected.Value, diagnostic.MonitorId.Value, StringComparison.Ordinal)))
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            // 排队期间用户可能已切换显示器：在 UI 回调内再核对一次，旧显示器的诊断不得写进新图表。
            // 全局 default（没有任何可调度任务）仍照常显示。
            if (diagnostic.MonitorId != default &&
                (CurveMonitorId is not { } current ||
                 !string.Equals(current.Value, diagnostic.MonitorId.Value, StringComparison.Ordinal)))
            {
                return;
            }

            var message = DescribeScheduleDiagnostic(diagnostic);
            Channel(diagnostic.Kind).Chart.SetScheduleText(message);
        });
    }

    /// <summary>
    /// 曲线文件不可用时给用户的说明（按失败类别）。三件事缺一不可：文件没有被改写、界面上现在是
    /// 显示器当前数值、以及有没有办法从界面恢复。副本没写成时必须改口径，否则用户会去找一个
    /// 根本不存在的文件。
    /// </summary>
    private static CanonicalText DescribeUnusableCurveFile(CurveLoadResult load) => load.Failure switch
    {
        CurveLoadFailure.Unsupported => new CanonicalText("此显示器保存的曲线文件来自更新（或更早）的 freeOSD 版本，本版本无法理解，但没有被改写。界面暂按当前数值显示，且不会覆盖该文件。若该文件属于更新版本，请升级后再使用它。"),

        // 读取失败时我们对内容一无所知，所以不能声称有副本，也不能建议升级。
        CurveLoadFailure.Unreadable => new CanonicalText("暂时无法打开此显示器保存的曲线文件（可能被其他程序占用）。文件没有被改写，界面暂按当前数值显示；稍后重新选择显示器可再试一次。"),

        _ => load.OriginalPreserved
            ? new CanonicalText("此显示器保存的曲线文件已损坏，已原样保留（另有一份 corrupt 副本）。界面暂按当前数值显示，且不会覆盖该文件。可点上方“重建曲线文件”用当前曲线覆盖它。")
            : new CanonicalText("此显示器保存的曲线文件已损坏，但没能另存副本。它没有被改写，界面暂按当前数值显示，且不会覆盖该文件。可点上方“重建曲线文件”用当前曲线覆盖它。")
    };

    /// <summary>
    /// 载入日志里每个通道的一段 key=value：格式与通道数量无关，新增通道不需要再改日志格式。
    /// 缺能力数据是诊断重点（说明这台显示器没上报该通道），所以单独列一项。
    /// </summary>
    private string DescribeLoadedChannelState(IReadOnlyDictionary<CurveControlKind, CurveDeviceRange> ranges)
    {
        var parts = new List<string>(CurveChannels.All.Count);
        foreach (var definition in CurveChannels.All)
        {
            var range = ranges.TryGetValue(definition.Kind, out var value)
                ? value
                : new CurveDeviceRange(definition.Kind, false, 0, 0, 0, [], "missing", false);
            var chart = Channel(definition.Kind).Chart;
            parts.Add($"{definition.Kind}:enabled={chart.IsEnabled};supported={range.IsSupported}" +
                      $";capabilityKnown={range.HasCapabilityData};anchors={chart.Points.Count}");
        }

        return string.Join(";", parts);
    }

    /// <summary>
    /// Formats one scheduler diagnostic. <see cref="CurveScheduleDiagnostic.Value"/> is the value that
    /// reached the device, so it is rendered as a device value directly (a rounded brightness number or
    /// the color-temperature preset label) rather than being re-quantized here.
    /// </summary>
    private CanonicalText DescribeScheduleDiagnostic(CurveScheduleDiagnostic diagnostic)
    {
        // 通道名与数值格式都来自描述符：新增通道不需要再改这里的分支。
        var definition = CurveChannels.Get(diagnostic.Kind);
        var subject = new CanonicalText(definition.TitleZh);
        var clock = CurveEvaluator.FormatClock(diagnostic.TimeMinutes);
        var value = diagnostic.Value is { } applied
            ? definition.IsDiscrete
                ? DescribeTemperatureOption((uint)Math.Round(Math.Clamp(applied, 0, uint.MaxValue), MidpointRounding.AwayFromZero))
                : applied.ToString("0", CultureInfo.CurrentCulture)
            : string.Empty;

        return diagnostic.Result switch
        {
            CurveScheduleDiagnosticKind.Applied => new CanonicalText(
                "已应用{0} {1}（{2}）。",
                subject,
                value,
                clock),
            CurveScheduleDiagnosticKind.Unchanged => new CanonicalText(
                "输出未变化，跳过写入（{0}）。",
                clock),
            CurveScheduleDiagnosticKind.Disabled => new CanonicalText("曲线已禁用，未写入。"),
            CurveScheduleDiagnosticKind.Unsupported => new CanonicalText("此曲线在当前显示器上不可用，未写入。"),
            CurveScheduleDiagnosticKind.Paused => new CanonicalText("当前没有可调度的显示器曲线任务，调度已暂停。"),
            _ => new CanonicalText("写入失败：{0}", diagnostic.Detail ?? string.Empty)
        };
    }
}
