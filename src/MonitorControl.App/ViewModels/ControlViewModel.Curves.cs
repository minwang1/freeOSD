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
using MonitorControl.Core.Abstractions;
using MonitorControl.Core.Models;
using MonitorControl.Core.Services;

namespace MonitorControl.App.ViewModels;

public sealed partial class ControlViewModel : ObservableObject
{
    private static readonly TimeSpan CurveSaveDelay = TimeSpan.FromMilliseconds(400);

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

    private readonly CurveChartViewModel _brightnessCurve = new(CurveControlKind.Brightness);
    private readonly CurveChartViewModel _colorTemperatureCurve = new(CurveControlKind.ColorTemperature);

    /// <summary>
    /// The saved manual curve of each channel, and the generated one when it exists.
    ///
    /// These two slots per channel are what the page shows: the chart is a view over
    /// <see cref="EffectiveSlot"/>, so dragging an automatic curve can be saved over the manual one
    /// without the automatic curve ever being overwritten. Both manual slots are always present;
    /// an automatic slot is null until the first generation produced one.
    /// </summary>
    private CurveSettings _brightnessManual = new(false, 0, Array.Empty<CurvePoint>());
    private CurveSettings _temperatureManual = new(false, 0, Array.Empty<CurvePoint>());
    private CurveSettings? _brightnessAuto;
    private CurveSettings? _temperatureAuto;

    private CancellationTokenSource? _curveSaveDebounce;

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

    private MonitorId? CurveMonitorId
    {
        get => Volatile.Read(ref _curveMonitorIdValue) is { } value ? new MonitorId(value) : null;
        set => Volatile.Write(ref _curveMonitorIdValue, value?.Value);
    }

    /// <summary>The stored manual curve of one channel.</summary>
    private CurveSettings ManualSlot(CurveControlKind kind) =>
        kind == CurveControlKind.Brightness ? _brightnessManual : _temperatureManual;

    /// <summary>The stored automatic curve of one channel, or null when none was ever generated.</summary>
    private CurveSettings? AutoSlot(CurveControlKind kind) =>
        kind == CurveControlKind.Brightness ? _brightnessAuto : _temperatureAuto;

    private void SetManualSlot(CurveControlKind kind, CurveSettings curve)
    {
        if (kind == CurveControlKind.Brightness) _brightnessManual = curve;
        else _temperatureManual = curve;
    }

    private void SetAutoSlot(CurveControlKind kind, CurveSettings? curve)
    {
        if (kind == CurveControlKind.Brightness) _brightnessAuto = curve;
        else _temperatureAuto = curve;
    }

    /// <summary>
    /// The curve that is live for a channel right now: its automatic curve only while the mode is on
    /// and the channel is ticked, its manual curve otherwise. This is the single source of truth for
    /// what the chart shows and what the scheduler writes.
    ///
    /// The channel's own enable flag always comes from the manual slot, whichever curve supplies the
    /// anchors. That flag is the user's per-channel preference ("write this channel"), and the
    /// automatic mode is a separate feature switch ("where do the anchors come from"): generating or
    /// selecting an automatic curve must never turn a channel the user switched off back on. The
    /// automatic slot stores the flag too, only so the document stays self-consistent, but it is not
    /// read here.
    /// </summary>
    private CurveSettings EffectiveSlot(CurveControlKind kind)
    {
        var manual = ManualSlot(kind);
        var source = _curveAuto.IsEnabled && _curveAuto.IsSelected(kind)
            ? AutoSlot(kind) ?? manual
            : manual;

        return ReferenceEquals(source, manual)
            ? manual
            : new CurveSettings(manual.IsEnabled, source.BaseValue, source.Points, source.Source, source.AutoGeneratedDate);
    }

    /// <summary>
    /// The document that is persisted and published: the two manual curves, the two automatic slots
    /// with their per-channel choice, the recipe and the mode switch.
    ///
    /// Built from the slots rather than from the charts on purpose. A chart is a view over whichever
    /// curve is live, so reading it back would copy the automatic curve into the manual slot every
    /// time the mode is on — silently destroying the manual curve the user drew.
    /// </summary>
    private MonitorCurveSettings BuildCurveDocument(string monitorIdentity) => new(
        monitorIdentity,
        ManualSlot(CurveControlKind.Brightness),
        ManualSlot(CurveControlKind.ColorTemperature),
        _autoRecipe,
        _curveAuto.IsEnabled,
        BuildAutoSlot(CurveControlKind.Brightness),
        BuildAutoSlot(CurveControlKind.ColorTemperature));

    private CurveAutoSlot? BuildAutoSlot(CurveControlKind kind) =>
        AutoSlot(kind) is { } curve
            ? new CurveAutoSlot(_curveAuto.IsSelected(kind), curve)
            : null;

    private CurveChartViewModel Chart(CurveControlKind kind) =>
        kind == CurveControlKind.Brightness ? _brightnessCurve : _colorTemperatureCurve;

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

    private bool _isLoadingCurves;
    private bool _isCurveTab;
    private string _curvePageStatus = "";
    /// <summary>
    /// 当前显示器的曲线文件读不懂且普通保存已被拒绝：此时界面才提供"重建曲线文件"。
    /// 每载入一台显示器重新判定，切走即清零，避免上一台的状态泄漏到下一台。
    /// </summary>
    private bool _curveFileUnusable;

    /// <summary>由 UI 线程发布的不可变调度快照；后台调度器只读此引用，不直接枚举 UI 集合。</summary>
    private CurveScheduleSnapshot? _publishedSnapshot;
    private readonly object _snapshotLock = new();

    /// <summary>Last recipe that parsed; a half-typed field can never reach the store or a display.</summary>
    private CurveAutoSettings _autoRecipe = new();

    private bool _autoHooked;
    private CancellationTokenSource? _autoRecipeDebounce;

    /// <summary>Brightness curve editor for the selected monitor.</summary>
    public CurveChartViewModel BrightnessCurve => _brightnessCurve;

    /// <summary>Color-temperature curve editor for the selected monitor.</summary>
    public CurveChartViewModel ColorTemperatureCurve => _colorTemperatureCurve;

    public string CurvePageStatus { get => Localize(_curvePageStatus); private set => SetField(ref _curvePageStatus, value); }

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

    /// <summary>Snapshot for the background scheduler, or null while no monitor curve is loaded.
    /// Returns the immutable snapshot published on the UI thread; safe to call from background threads.</summary>
    public CurveScheduleSnapshot? GetCurveScheduleSnapshot()
    {
        lock (_snapshotLock)
        {
            return _publishedSnapshot;
        }
    }

    /// <summary>在 UI 线程上生成并发布不可变的调度快照，供后台调度器读取。</summary>
    private void RebuildAndPublishSnapshot()
    {
        // 必须验证当前 SelectedMonitor.Id 与 CurveMonitorId 匹配，避免切换期间
        // 旧 CurveViewModel 事件把旧设置构造为新 monitor.Id 的混合快照并重新发布。
        if (CurveMonitorId is not { } monitorId || SelectedMonitor is not { } monitor ||
            !Equals(monitor.Id, monitorId) ||
            !_brightnessCurve.IsReady || !_colorTemperatureCurve.IsReady)
        {
            PublishSnapshot(null);
            return;
        }

        // 逐条曲线解析时区：图表的"当前时刻"标记和跨天判断都读各自的值，才不会用本机时区去套别的
        // 时区生成的锚点。两条曲线可以处在不同时区——单独手改其中一条会把它的 Source 翻成 Manual，
        // 而另一条仍然是自动曲线，所以这里不能对两条曲线用同一个值。
        ApplyCurveTimeZone(_autoRecipe?.TimeZoneId);

        var snapshot = new CurveScheduleSnapshot(
            monitor.Id,
            BuildCurveDocument(monitor.Id.Value),
            _brightnessCurve.Range,
            _colorTemperatureCurve.Range,
            ReadConfirmedValue(CurveCapabilityMapper.BrightnessVcpCode),
            ReadConfirmedValue(CurveCapabilityMapper.ColorTemperatureVcpCode),
            _autoRecipe?.TimeZoneId);
        PublishSnapshot(snapshot);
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
        _brightnessCurve.TimeZoneId = _brightnessCurve.Source == CurveSource.AutoSolar ? zoneId : string.Empty;
        _colorTemperatureCurve.TimeZoneId = _colorTemperatureCurve.Source == CurveSource.AutoSolar ? zoneId : string.Empty;
    }

    private void PublishSnapshot(CurveScheduleSnapshot? snapshot)
    {
        lock (_snapshotLock)
        {
            _publishedSnapshot = snapshot;
        }
    }

    /// <summary>
    /// Writes one sampled curve value through the same serialized DDC/CI gate and backend that
    /// the control page uses. Called from the background scheduler, never from the UI thread's
    /// own device path.
    ///
    /// <see cref="SelectedMonitor"/>, <c>ContinuousControls</c> and <c>DiscreteControls</c> are
    /// bound to the page, so they may only be read on the UI thread; the same applies to
    /// <see cref="VcpControlViewModel.SetReadValue"/>. This method therefore samples the target
    /// once on the UI thread, does the DDC/CI write off it, and posts the readback update back.
    /// The device gate is always released before anything is dispatched to the UI thread: the
    /// control page takes the same gate on the UI thread, so waiting on the dispatcher while
    /// holding it would deadlock.
    /// </summary>
    public async Task<CurveWriteResult> WriteCurveOutputAsync(
        CurveControlKind kind,
        uint value,
        CancellationToken cancellationToken)
    {
        var target = await Dispatcher.UIThread.InvokeAsync(() => ResolveCurveWriteTarget(kind));
        var monitor = target.Monitor;
        var control = target.Control;

        if (monitor is null)
        {
            return CurveWriteResult.Failed(CurveText("未选择显示器。", "No display is selected."));
        }

        if (control is null)
        {
            return CurveWriteResult.Failed(CurveText("当前显示器没有该控件。", "This display does not expose that control."));
        }

        // 换显示器可能发生在排队等设备锁之前，所以这里用 UI 线程再确认一次。
        var stillSelected = await Dispatcher.UIThread.InvokeAsync(
            () => ReferenceEquals(SelectedMonitor, monitor));
        if (!stillSelected)
        {
            return CurveWriteResult.Failed(CurveText(
                "显示器选择已变化，已跳过本次写入。",
                "The selected display changed; this write was skipped."));
        }

        var applied = false;
        try
        {
            await _deviceGate.WaitAsync(cancellationToken);
            try
            {
                // 等锁期间用户可能已经切走：CurveMonitorId 由 UI 线程同步清空，是这里唯一可安全
                // 读取的"当前曲线属于哪个显示器"。值不匹配只可能跳过写入，绝不会写错显示器。
                if (CurveMonitorId is not { } current || !string.Equals(
                        current.Value,
                        monitor.Id.Value,
                        StringComparison.Ordinal))
                {
                    return CurveWriteResult.Failed(CurveText(
                        "显示器选择已变化，已跳过本次写入。",
                        "The selected display changed; this write was skipped."));
                }

                await _backend.WriteVcpAsync(monitor.Id, control.Code, value, cancellationToken);
                applied = true;
                DiagnosticLog.Write("INFO", "curve.vcp.write.completed",
                    $"monitor={monitor.Id.Value}; kind={kind}; code=0x{control.Code:X2}; value={value}");
            }
            finally
            {
                _deviceGate.Release();
            }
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
                $"monitor={monitor.Id.Value}; kind={kind}; code=0x{control.Code:X2}; value={value}; errorType={exception.GetType().Name}; message={exception.Message}");
            return CurveWriteResult.Failed(CurveText(
                "显示器没有响应。",
                "The display did not respond."));
        }

        if (!applied)
        {
            // 已被上面的选择检查拦下。
            return CurveWriteResult.Failed(CurveText(
                "显示器选择已变化，已跳过本次写入。",
                "The selected display changed; this write was skipped."));
        }

        // Keep the control page readback in sync so the next sample can be compared against what
        // the device already shows. The row is a bound view model, so this runs on the UI thread —
        // after the gate is released, and deliberately not awaited, so a busy UI thread can never
        // hold up the scheduler's write loop.
        _ = Dispatcher.UIThread.InvokeAsync(
            () => control.SetReadValue(value),
            DispatcherPriority.Background);
        return CurveWriteResult.Applied();
    }

    /// <summary>Snapshots the bound monitor/control references. Must be called on the UI thread.</summary>
    private CurveWriteTarget ResolveCurveWriteTarget(CurveControlKind kind)
    {
        var monitor = SelectedMonitor;
        if (monitor is null) return new CurveWriteTarget(null, null);
        var control = kind == CurveControlKind.Brightness
            ? ContinuousControls.FirstOrDefault(item => item.Code == CurveCapabilityMapper.BrightnessVcpCode)
            : DiscreteControls.FirstOrDefault(item => item.Code == CurveCapabilityMapper.ColorTemperatureVcpCode);
        return new CurveWriteTarget(monitor, control);
    }

    private sealed record CurveWriteTarget(MonitorDescriptor? Monitor, VcpControlViewModel? Control);

    /// <summary>
    /// Receives scheduler outcomes from the background service and shows them on the UI thread.
    ///
    /// The diagnostic is translated inside the dispatched callback, not before it: the message is
    /// generated from <see cref="LocalizationService"/>, whose language only the UI thread owns. Doing
    /// it here on the scheduler thread would show the previous language for one tick after a switch.
    /// </summary>
    public void OnCurveScheduleDiagnostic(CurveScheduleDiagnostic diagnostic)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var message = DescribeScheduleDiagnostic(diagnostic);
            if (diagnostic.Kind == CurveControlKind.Brightness) _brightnessCurve.SetScheduleText(message);
            else _colorTemperatureCurve.SetScheduleText(message);
        });
    }

    private async Task InitializeCurvesAsync(MonitorDescriptor monitor, MonitorCapabilities capabilities, long loadVersion)
    {
        _isLoadingCurves = true;
        // 只有"两条曲线 + 自动配方"都接好后才会变成 true：半途失败时保持 false，catch 里据此
        // 判定这份载入是残缺的，而不是把它当成可用的状态继续用。
        var loaded = false;
        try
        {
            var brightnessControl = ContinuousControls.FirstOrDefault(item => item.Code == CurveCapabilityMapper.BrightnessVcpCode);
            var temperatureControl = DiscreteControls.FirstOrDefault(item => item.Code == CurveCapabilityMapper.ColorTemperatureVcpCode);

            uint? brightnessCurrent = brightnessControl is not null && brightnessControl.TryGetConfirmedValue(out var brightness)
                ? brightness
                : null;
            var brightnessMaximum = brightnessControl is { } brightnessRangeControl && brightnessRangeControl.Maximum > 0
                ? (uint)brightnessRangeControl.Maximum
                : (uint?)null;
            uint? temperatureCurrent = temperatureControl is not null && temperatureControl.TryGetConfirmedValue(out var temperature)
                ? temperature
                : null;

            var brightnessRange = CurveCapabilityMapper.Brightness(capabilities, brightnessCurrent, brightnessMaximum);
            var temperatureRange = CurveCapabilityMapper.ColorTemperature(capabilities, temperatureCurrent);

            // 三种结果必须分开处理：Missing 说明这台显示器还没有曲线，可以按当前值建一条并落盘；
            // Loaded 说明已有可用曲线，绝不能因为"顺手规范化"再写回去；Failed 说明磁盘上有一份
            // 读不懂的文件，此时既不覆盖也绝不把默认曲线当成用户的曲线用。
            var load = CurveLoadResult.Failed("load-not-attempted", CurveLoadFailure.Unreadable);
            try
            {
                load = await _curveStore.LoadAsync(monitor.Id);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                DiagnosticLog.Write("WARN", "curve.settings.load.failed",
                    $"monitor={monitor.Id.Value}; errorType={exception.GetType().Name}; message={exception.Message}");
                load = CurveLoadResult.Failed($"load-threw:{exception.GetType().Name}", CurveLoadFailure.Unreadable);
            }

            var stored = load.Settings;

            if (loadVersion != Volatile.Read(ref _loadVersion) || SelectedMonitor?.Id != monitor.Id) return;

            CurveMonitorId = monitor.Id;
            // 色温显示统一走同一 formatter：y 轴、锚点列表与拖动提示都用它。
            _colorTemperatureCurve.OptionLabel = CreateColorTemperatureLabelResolver(temperatureControl);

            // 两条曲线各有手动与自动两个槽位：手动槽一定存在，自动槽在首次生成前是 null。
            // 载入只填槽位，显示哪一条由下面的 RefreshDisplayedCurve 决定。
            _brightnessManual = stored?.Brightness ?? CurveSettings.Create(false, brightnessRange.CurrentValue);
            _temperatureManual = stored?.ColorTemperature ?? CurveSettings.Create(false, temperatureRange.CurrentValue);
            _brightnessAuto = stored?.AutoBrightness?.Curve;
            _temperatureAuto = stored?.AutoColorTemperature?.Curve;

            // 订阅曲线编辑事件，便于防抖持久化。先取消旧订阅，避免切换显示器后残留。
            _brightnessCurve.SettingsChanged -= OnCurveSettingsChanged;
            _colorTemperatureCurve.SettingsChanged -= OnCurveSettingsChanged;
            _brightnessCurve.SettingsChanged += OnCurveSettingsChanged;
            _colorTemperatureCurve.SettingsChanged += OnCurveSettingsChanged;

            // 未保存草稿只在有曲线可编辑时提示，先取消旧订阅再订阅，避免切换显示器后残留。
            _brightnessCurve.DraftChanged -= OnCurveDraftChanged;
            _colorTemperatureCurve.DraftChanged -= OnCurveDraftChanged;
            _brightnessCurve.DraftChanged += OnCurveDraftChanged;
            _colorTemperatureCurve.DraftChanged += OnCurveDraftChanged;

            // 自动曲线按显示器保存，载入后把开关、配方与每个通道的选择恢复到该显示器的值。开关是持久化
            // 字段（MonitorCurveSettings.AutoEnabled），不能从锚点来源反推：用户完全可以关掉自动模式却
            // 保留自动生成的锚点，此时"来源"仍是 AutoSolar，反推会把开关错误地恢复成开启。
            _autoRecipe = stored?.Auto ?? new CurveAutoSettings();
            _curveAuto.LoadRecipe(_autoRecipe);
            HookCurveAuto();
            _curveAuto.SetEnabled(stored?.AutoEnabled ?? false);
            // 旧的 schema 没有通道选择，两个槽位在迁移时已经带上默认勾选；这里回读的是文档里的真实值。
            _curveAuto.LoadSelection(
                stored?.AutoBrightness?.Selected ?? true,
                stored?.AutoColorTemperature?.Selected ?? true);
            _curveAuto.ValidationText = string.Empty;
            _curveAuto.StatusText = string.Empty;

            // 显示哪一条只能在开关与两个勾选都恢复之后决定：SetEnabled/LoadSelection 都是静默的，
            // 不会触发刷新，所以这里必须直接载入生效曲线（切换显示器会丢弃上一台的草稿，直接载入）。
            LoadCurveInto(_brightnessCurve, EffectiveSlot(CurveControlKind.Brightness), brightnessRange);
            LoadCurveInto(_colorTemperatureCurve, EffectiveSlot(CurveControlKind.ColorTemperature), temperatureRange);

            loaded = true;

            // 发布首次不可变调度快照，供后台调度器读取。
            RebuildAndPublishSnapshot();

            CurvePageStatus = load.Status switch
            {
                CurveLoadStatus.Missing => CurveText(
                    "已按当前显示器数值创建曲线。",
                    "Curves were created from the display's current values."),
                CurveLoadStatus.Loaded => CurveText(
                    "已加载此显示器保存的曲线设置。",
                    "Loaded the saved curves for this display."),
                // 不能只说"读取失败"：用户需要知道文件没有被改写，以及为什么保存不生效。
                _ => DescribeUnusableCurveFile(load)
            };
            // 只有确认坏掉的文档才给"重建曲线文件"：更新的版本或别的显示器的文档虽然读不懂，
            // 但内容是完好的，重建会把别人的数据删掉。
            CanResetCurveFile = load.CanRebuild;
            DiagnosticLog.Write("INFO", "curve.settings.loaded",
                $"monitor={monitor.Id.Value}; stored={stored is not null}; brightnessEnabled={_brightnessCurve.IsEnabled}; temperatureEnabled={_colorTemperatureCurve.IsEnabled}; brightnessSupported={brightnessRange.IsSupported}; temperatureSupported={temperatureRange.IsSupported}; brightnessCapabilityKnown={brightnessRange.HasCapabilityData}; temperatureCapabilityKnown={temperatureRange.HasCapabilityData}; brightnessAnchors={_brightnessCurve.Points.Count}; temperatureAnchors={_colorTemperatureCurve.Points.Count}");

            // 跨天/夏令时/长睡后，自动曲线必须按今天的太阳位置重算；手动曲线不受影响。
            EnsureFreshCurves();

            // Curves saved from an earlier visit are already valid, so the line above does no work; the
            // location diagnostic is separate from the anchors and still has to describe them.
            RefreshLocationWarning();

            // Persist the sanitized document so the next launch restores exactly this state — but
            // only when there was no document at all. Re-saving a loaded document here would write
            // back anchors that were merely clamped for display (the device range can report fewer
            // levels than it did when the curve was drawn), permanently shrinking the user's curve.
            if (load.Status == CurveLoadStatus.Missing)
            {
                await SaveCurvesNowAsync();
            }
        }
        catch (Exception exception)
        {
            DiagnosticLog.Write("WARN", "curve.initialize.failed",
                $"monitor={monitor.Id.Value}; errorType={exception.GetType().Name}; message={exception.Message}");

            if (!loaded)
            {
                // 残缺的载入必须整体丢弃，不能留在界面上：两条曲线共用一个 IsReady 门槛，只载入了一条
                // 时快照恒为 null，调度器会安静地停在 Paused，界面上却只少了一条曲线，看不出发生了什么。
                // 同时清掉 CurveMonitorId，让后续 ScheduleCurveSave/SaveCurvesNowAsync 提前返回，
                // 否则下一次保存会把这份残缺文档写回磁盘，覆盖掉上一次留下的完好曲线。
                CurveMonitorId = null;
                var loadFailure = CurveText("读取曲线设置失败。", "Curve settings could not be read.");
                _brightnessCurve.Clear(loadFailure);
                _colorTemperatureCurve.Clear(loadFailure);
                RebuildAndPublishSnapshot();
                // 异常原文只进日志：对用户来说有用的只有"没读到"和"可以怎么办"。
                CurvePageStatus = CurveText(
                    "读取曲线设置失败，请重新选择显示器重试。",
                    "Failed to read curve settings. Reselect the display to try again.");
            }
            else
            {
                // 曲线已经接好、快照也已发布，失败只发生在最后那一次落盘：此时保留内存里的曲线继续可用，
                // 只报告保存失败，用户下一次编辑会重新触发保存。
                // 同上：磁盘/权限的具体原因只写进日志，界面上只说明"没保存成功"。
                CurvePageStatus = CurveText("保存曲线设置失败。", "Failed to save curve settings.");
            }
        }
        finally
        {
            _isLoadingCurves = false;
        }
    }

    /// <summary>
    /// 曲线文件不可用时给用户的说明。三件事缺一不可：文件没有被改写、界面上现在是显示器当前数值、
    /// 以及有没有办法从界面恢复。副本没写成时必须改口径，否则用户会去找一个根本不存在的文件。
    /// 三类失败的说法必须分开：读不懂但完好的文件没有恢复入口（不能说"可以重建"），而读取失败
    /// 只是这次打不开——文件很可能完好，既不能说"请升级"，也不能承诺已经留了副本。
    /// </summary>
    private static string DescribeUnusableCurveFile(CurveLoadResult load) => load.Failure switch
    {
        CurveLoadFailure.Unsupported => CurveText(
            "此显示器保存的曲线文件来自更新（或更早）的 freeOSD 版本，本版本无法理解，但没有被改写。界面暂按当前数值显示，且不会覆盖该文件。若该文件属于更新版本，请升级后再使用它。",
            "The saved curve file for this display comes from a different freeOSD version, so this build cannot read it. It was left untouched, curves show the display's current values, and that file will not be overwritten. If it belongs to a newer version, update the app before using it."),

        // 读取失败时我们对内容一无所知，所以不能声称有副本，也不能建议升级。
        CurveLoadFailure.Unreadable => CurveText(
            "暂时无法打开此显示器保存的曲线文件（可能被其他程序占用）。文件没有被改写，界面暂按当前数值显示；稍后重新选择显示器可再试一次。",
            "The saved curve file for this display could not be opened right now, possibly because another program is using it. It was not modified and curves show the display's current values; selecting the display again retries."),

        _ => load.OriginalPreserved
            ? CurveText(
                "此显示器保存的曲线文件已损坏，已原样保留（另有一份 corrupt 副本）。界面暂按当前数值显示，且不会覆盖该文件。可点上方“重建曲线文件”用当前曲线覆盖它。",
                "The saved curve file for this display is damaged. It was kept as-is (with a corrupt copy beside it); curves show the display's current values and that file will not be overwritten. Use Rebuild curve file above to overwrite it with the current curves.")
            : CurveText(
                "此显示器保存的曲线文件已损坏，但没能另存副本。它没有被改写，界面暂按当前数值显示，且不会覆盖该文件。可点上方“重建曲线文件”用当前曲线覆盖它。",
                "The saved curve file for this display is damaged, and no copy could be written. It was not modified, curves show the display's current values, and that file will not be overwritten. Use Rebuild curve file above to overwrite it with the current curves.")
    };

    private void ClearCurves(string reason)
    {
        CurveMonitorId = null;
        // 防抖里排着的那一次保存此时已经失去意义：它抓到的 monitorId 属于刚被清掉的显示器，
        // 继续跑会把这份曲线写进一台用户已经离开的显示器，撤消不掉。
        _curveSaveDebounce?.Cancel();
        _curveSaveDebounce?.Dispose();
        _curveSaveDebounce = null;
        _autoRecipeDebounce?.Cancel();
        _autoRecipeDebounce?.Dispose();
        _autoRecipeDebounce = null;
        // 没有显示器时自动模式无从生成，开关先关掉，载入下一台显示器时再按该显示器恢复。
        _curveAuto.SetEnabled(false);
        _curveAuto.ValidationText = string.Empty;
        _curveAuto.StatusText = string.Empty;
        _curveAuto.SummaryText = string.Empty;
        // 槽位一起清空：没有显示器时不能留下"当前曲线"，否则下一台载入失败会显示上一台的曲线。
        _brightnessManual = new CurveSettings(false, 0, Array.Empty<CurvePoint>());
        _temperatureManual = new CurveSettings(false, 0, Array.Empty<CurvePoint>());
        _brightnessAuto = null;
        _temperatureAuto = null;
        // 选择状态不是显示器数据，回到默认勾选，避免把上一台的"未勾选"带给下一台。
        _curveAuto.LoadSelection(true, true);
        // 草稿提示同理：上一台留下的"有未保存修改"不能贴到下一台的状态栏上。
        _curveDraftHintShown = string.Empty;
        // The key goes with the text: the next display may have the same date and coordinates, and it
        // must be judged on its own rather than by a leftover hit from this one.
        SetLocationWarning(null);
        _brightnessCurve.Clear(reason);
        _colorTemperatureCurve.Clear(reason);
        // 发布空快照，使后台调度器进入 Paused 状态并停止为该显示器写入。
        RebuildAndPublishSnapshot();
        // "重建曲线文件"只对当前显示器有意义，切走即撤下，避免上一台的状态泄漏到下一台。
        CanResetCurveFile = false;
        CurvePageStatus = reason;
        DiagnosticLog.Write("INFO", "curve.state.cleared", $"reason={reason}");
    }

    private uint? ReadConfirmedValue(byte code)
    {
        var control = ContinuousControls.Concat(DiscreteControls).FirstOrDefault(item => item.Code == code);
        return control is not null && control.TryGetConfirmedValue(out var value) ? value : null;
    }

    private void OnCurveSettingsChanged(object? sender, EventArgs e)
    {
        // 通道开关（"是否写入这个通道"）只属于手动槽：它是用户对通道的偏好，与曲线来源无关，
        // 因此必须落到槽位里才能持久化。锚点不在这里回写——未提交的拖动只存在于草稿里，
        // 只有"保存为手动曲线"才把形状写进槽位（见 CommitCurveDraft）。
        if (sender is CurveChartViewModel chart)
        {
            var kind = ReferenceEquals(chart, _brightnessCurve)
                ? CurveControlKind.Brightness
                : CurveControlKind.ColorTemperature;
            var manual = ManualSlot(kind);
            if (manual.IsEnabled != chart.IsEnabled)
            {
                SetManualSlot(kind, new CurveSettings(
                    chart.IsEnabled,
                    manual.BaseValue,
                    manual.Points,
                    manual.Source,
                    manual.AutoGeneratedDate));
            }
        }

        // 曲线被用户编辑后，在 UI 线程重新发布不可变快照，使后台调度器能及时读取新的锚点/启用状态。
        RebuildAndPublishSnapshot();
        ScheduleCurveSave();
    }

    private void ScheduleCurveSave()
    {
        if (_isLoadingCurves || CurveMonitorId is null) return;

        _curveSaveDebounce?.Cancel();
        _curveSaveDebounce?.Dispose();
        _curveSaveDebounce = new CancellationTokenSource();
        var token = _curveSaveDebounce.Token;
        _ = SaveCurvesAfterDelayAsync(token);
    }

    /// <summary>取消防抖并立即落盘当前监视器的曲线设置，用于切换显示器前防止锚点/开关丢失。</summary>
    private async Task FlushCurvesAsync()
    {
        _curveSaveDebounce?.Cancel();
        _curveSaveDebounce?.Dispose();
        _curveSaveDebounce = null;
        // 先 capture 当前 monitor id，避免 flush 期间 ID 被改变导致保存到错误文件。
        var identity = CurveMonitorId?.Value;
        if (identity is not null)
        {
            await SaveCurvesForMonitorAsync(identity);
        }
    }

    /// <summary>把当前两条曲线（手动槽与自动槽）、自动配方、开关与通道选择打包成要落盘的设置。</summary>
    private MonitorCurveSettings CaptureCurveSettings(string monitorIdentity) =>
        BuildCurveDocument(monitorIdentity);

    private async Task SaveCurvesForMonitorAsync(string monitorId)
    {
        var settings = CaptureCurveSettings(monitorId);
        try
        {
            var result = await _curveStore.SaveAsync(settings);
            if (!result.Saved) ReportCurveSave(result);
        }
        catch (Exception exception)
        {
            DiagnosticLog.Write("WARN", "curve.settings.save.failed",
                $"monitor={monitorId}; errorType={exception.GetType().Name}; message={exception.Message}");
            CurvePageStatus = CurveText("保存曲线失败。", "Failed to save curves.");
        }
    }

    /// <summary>先落盘旧监视器曲线设置，再清空曲线状态并发布 null 快照，避免旧显示器快照残留。</summary>
    private async Task FlushCurvesThenClearCurvesAsync(string reason)
    {
        await FlushCurvesAsync();
        ClearCurves(reason);
    }

    private async Task SaveCurvesAfterDelayAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(CurveSaveDelay, cancellationToken);
            if (cancellationToken.IsCancellationRequested) return;
            await SaveCurvesNowAsync();
        }
        catch (OperationCanceledException)
        {
            // A newer edit superseded this pending save.
        }
    }

    private async Task SaveCurvesNowAsync()
    {
        if (CurveMonitorId is not { } monitorId) return;

        var settings = CaptureCurveSettings(monitorId.Value);
        try
        {
            var result = await _curveStore.SaveAsync(settings);
            if (!result.Saved) ReportCurveSave(result);
        }
        catch (Exception exception)
        {
            DiagnosticLog.Write("WARN", "curve.settings.save.failed",
                $"monitor={monitorId.Value}; errorType={exception.GetType().Name}; message={exception.Message}");
            CurvePageStatus = CurveText("保存曲线失败。", "Failed to save curves.");
        }
    }

    /// <summary>
    /// Translates a refused save into one fixed sentence. The store's own reason strings are
    /// technical, so they go to the log and the user gets a localized explanation instead.
    /// </summary>
    private void ReportCurveSave(CurveSaveResult result)
    {
        if (result.WasBlocked)
        {
            DiagnosticLog.Write("WARN", "curve.settings.save.blocked", $"reason={result.FailureReason}");
            CurvePageStatus = CurveText(
                "无法保存：此显示器已有一份无法读取的曲线文件，原文件已被保留且不会被覆盖。",
                "Not saved: this display has an unreadable curve file. It was kept as-is and will not be overwritten.");
            return;
        }

        DiagnosticLog.Write("WARN", "curve.settings.save.failed", $"reason={result.FailureReason}");
        CurvePageStatus = CurveText("保存曲线失败。", "Failed to save curves.");
    }

    /// <summary>
    /// 读不懂的曲线文件会让后续每次保存都被拒绝，界面也就永远停在"无法保存"。这里是唯一的出口：
    /// 先把读不懂的旧文件另存一份，再用当前曲线重建它。旧文件是用户唯一的一份锚点数据，
    /// 所以宁可拒绝替换，也不在没有副本的情况下覆盖。
    /// </summary>
    private async Task ResetCurveFileAsync()
    {
        if (CurveMonitorId is not { } monitorId) return;
        if (!CanResetCurveFile) return;
        if (ConfirmCurveFileResetAsync is null) return;
        if (!await ConfirmCurveFileResetAsync()) return;

        var settings = CaptureCurveSettings(monitorId.Value);
        CurvePageStatus = CurveText("正在重建曲线文件…", "Rebuilding the curve file…");
        try
        {
            var result = await _curveStore.ReplaceUnusableAsync(settings);
            if (!result.Saved)
            {
                DiagnosticLog.Write("WARN", "curve.settings.replace.failed",
                    $"monitor={monitorId.Value}; reason={result.FailureReason}");
                CurvePageStatus = CurveText(
                    "无法重建曲线文件：原文件已被保留，且没有被修改。",
                    "Could not rebuild the curve file: the old file was kept and left untouched.");
                return;
            }
        }
        catch (Exception exception)
        {
            DiagnosticLog.Write("WARN", "curve.settings.replace.failed",
                $"monitor={monitorId.Value}; errorType={exception.GetType().Name}; message={exception.Message}");
            CurvePageStatus = CurveText("重建曲线文件失败。", "Failed to rebuild the curve file.");
            return;
        }

        CanResetCurveFile = false;
        // 重新发布快照：恢复出来的曲线要立刻生效，不能等下一次编辑或下一次调度 tick。
        RebuildAndPublishSnapshot();
        CurvePageStatus = CurveText(
            "已重建曲线文件：当前两条曲线已保存，旧文件另存为 corrupt 副本。",
            "Curve file rebuilt: both curves are now saved, and the old file was copied aside as corrupt.");
    }

    /// <summary>
    /// Formats one scheduler diagnostic. <see cref="CurveScheduleDiagnostic.Value"/> is the value that
    /// reached the device, so it is rendered as a device value directly (a rounded brightness number or
    /// the color-temperature preset label) rather than being re-quantized here.
    /// </summary>
    private string DescribeScheduleDiagnostic(CurveScheduleDiagnostic diagnostic)
    {
        var isBrightness = diagnostic.Kind == CurveControlKind.Brightness;
        var subjectChinese = isBrightness ? "亮度" : "色温";
        var subjectEnglish = isBrightness ? "brightness" : "color temperature";
        var clock = CurveEvaluator.FormatClock(diagnostic.TimeMinutes);
        var value = diagnostic.Value is { } applied
            ? isBrightness
                ? applied.ToString("0", CultureInfo.CurrentCulture)
                : DescribeTemperatureOption((uint)Math.Round(Math.Clamp(applied, 0, uint.MaxValue), MidpointRounding.AwayFromZero))
            : string.Empty;

        return diagnostic.Result switch
        {
            CurveScheduleDiagnosticKind.Applied => CurveText(
                $"已应用{subjectChinese} {value}（{clock}）。",
                $"Applied {subjectEnglish} {value} at {clock}."),
            CurveScheduleDiagnosticKind.Unchanged => CurveText(
                $"输出未变化，跳过写入（{clock}）。",
                $"Output unchanged; no write was needed ({clock})."),
            CurveScheduleDiagnosticKind.Disabled => CurveText(
                "曲线已禁用，未写入。",
                "The curve is disabled; nothing was written."),
            CurveScheduleDiagnosticKind.Unsupported => CurveText(
                "此曲线在当前显示器上不可用，未写入。",
                "This curve is unavailable on the current display; nothing was written."),
            CurveScheduleDiagnosticKind.Paused => CurveText(
                "未选择显示器，曲线调度已暂停。",
                "No display selected; curve scheduling is paused."),
            _ => CurveText(
                $"写入失败：{diagnostic.Detail}",
                $"Write failed: {diagnostic.Detail}")
        };
    }

    private static string CurveText(string chinese, string english) =>
        LocalizationService.Instance.Language == UiLanguage.Chinese ? chinese : english;
}
