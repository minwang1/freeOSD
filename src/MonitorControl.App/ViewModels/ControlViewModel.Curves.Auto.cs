using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Windows.Input;
using Avalonia.Threading;
using MonitorControl.App.Diagnostics;
using MonitorControl.App.Services;
using MonitorControl.Core.Models;
using MonitorControl.Core.Services;

namespace MonitorControl.App.ViewModels;

/// <summary>
/// Automatic curve generation for the curve page: the location/recipe editor, the solar
/// recomputation that turns the recipe into anchors, and the unsaved-draft commands the user gets
/// after editing an automatic curve by hand.
/// </summary>
/// <remarks>
/// Nothing here changes the sampling or writing path: a generated curve is stored as ordinary
/// <see cref="CurveSettings.Points"/> with <see cref="CurveSource.AutoSolar"/>, so
/// <see cref="CurveEvaluator"/>, the scheduler, the capability gating and persistence keep working
/// unchanged. The automatic mode owns a recipe, never a shape; the anchors are rebuilt from the
/// location and the local date, which is why the same monitor can follow the season.
///
/// Manual editing while the automatic mode is on never persists on its own. The first drag opens a
/// draft inside <see cref="CurveChartViewModel"/>; while a draft is open nothing is saved and the
/// scheduler keeps driving the last committed curve, so <see cref="CommitDraftCommand"/> (or Ctrl+S)
/// and <see cref="CancelDraftCommand"/> (or Esc) are the only ways out.
/// </remarks>
public sealed partial class ControlViewModel
{
    /// <summary>Requests a direct view refresh after programmatic per-monitor mode changes.</summary>
    public event EventHandler? CurveAutoSwitchRefreshRequested;

    /// <summary>
    /// How long the recipe editor has to be idle before the curves are regenerated. Long enough that
    /// typing a new latitude does not rebuild the curve on every keystroke, short enough that the
    /// result feels immediate.
    /// </summary>
    private static readonly TimeSpan CurveAutoRecipeDebounce = TimeSpan.FromMilliseconds(700);

    /// <summary>
    /// How often the automatic curves are compared with the local date. The clock can jump (resume
    /// from sleep, a time-zone or daylight-saving change), and a curve is a function of local
    /// wall-clock time, so the check is date-based rather than elapsed-time-based.
    /// </summary>
    private static readonly TimeSpan CurveAutoClockInterval = TimeSpan.FromMinutes(5);

    private DispatcherTimer? _curveClockTimer;

    /// <summary>配方编辑的防抖：停止输入 700 ms 后才重建曲线。</summary>
    private CancellationTokenSource? _autoRecipeDebounce;

    /// <summary>自动曲线事件只订阅一次；载入显示器时再次调用是空操作。</summary>
    private bool _autoHooked;

    /// <summary>
    /// The (date, latitude, longitude, zone) the location diagnostic was last computed from, or null
    /// when there is no diagnostic on screen. The warning is a property of the recipe's local date and
    /// coordinates — not of the moment the anchors were written — so the clock tick may skip the
    /// 1440-sample solar day whenever this key still matches.
    /// </summary>
    private (DateOnly Date, double Latitude, double Longitude, string TimeZoneId)? _locationWarningKey;

    /// <summary>
    /// The draft sentence last written to <c>CurvePageStatus</c>, in canonical form, or null when none
    /// is showing. The hint itself is computed from the live drafts, so once the last draft is gone it
    /// can no longer be compared against the status line; remembering the source form is what lets the
    /// handler below replace it instead of leaving a stale "unsaved edits" notice on screen — and it
    /// keeps matching after a language switch, which a remembered translation would not.
    /// </summary>
    private CanonicalText? _curveDraftHintShown;

    /// <summary>True while any curve channel holds an unsaved draft that the user must save or discard.</summary>
    public bool HasCurveDraft => _curveChannels.Any(channel => channel.Chart.HasDraft);

    /// <summary>
    /// Whether the automatic-mode switch may be used: the monitor's own document must be loaded
    /// (<see cref="CurveMonitorState.CanToggleAuto"/>) and no draft may be open. The switch is per
    /// monitor, so it is disabled while no monitor is selected rather than showing a stale value.
    /// </summary>
    public bool CanToggleCurveAuto => CurveMonitorId is { } id
        && _curvePages.TryGet(id) is { CanToggleAuto: true }
        && !HasCurveDraft;

    /// <summary>
    /// True when the floating unsaved-draft bar should be on screen. The bar is drawn over the page so
    /// the layout never shifts, which means it must also disappear when the user leaves the curve page;
    /// a draft can otherwise stay open while another page is selected.
    /// </summary>
    public bool HasCurveDraftVisible => HasCurveDraft && IsCurveTab;

    /// <summary>Raises both draft properties, because every consumer follows the pair.</summary>
    private void RaiseCurveDraftStateChanged()
    {
        OnPropertyChanged(nameof(HasCurveDraft));
        OnPropertyChanged(nameof(HasCurveDraftVisible));
        OnPropertyChanged(nameof(CurveDraftHint));
        OnPropertyChanged(nameof(CanToggleCurveAuto));
        // 草稿开/关会改变开关是否可点击：记录一次，便于从禁用状态日志判断原因。
        LogCurveAutoSwitchState("draft-state", CurveAuto.IsEnabled, CurveAuto.IsEnabled,
            HasCurveDraft ? "draft-open" : "draft-cleared");
    }

    /// <summary>
    /// Text for the unsaved-draft bar. It names the channels that have one, because the bar's save
    /// button writes each of them to its own manual curve and clears only that channel's checkbox.
    /// </summary>
    public string CurveDraftHint => DescribeCurveDraftHint().Render();

    /// <summary>The unsaved-draft bar text in canonical form, so it can be stored and re-rendered.</summary>
    private CanonicalText DescribeCurveDraftHint()
    {
        var drafts = _curveChannels.Where(channel => channel.Chart.HasDraft).ToList();
        if (drafts.Count == 0) return CanonicalText.Empty;

        if (drafts.Count == 1)
        {
            return new CanonicalText(
                "{0}曲线有未保存的修改，保存后存为手动曲线。",
                new CanonicalText(drafts[0].Definition.TitleZh));
        }

        // 通道数量是开放的，所以这里只说"多条"而不是逐个点名。
        return new CanonicalText("多条曲线都有未保存的修改，保存后分别存为各自的手动曲线。");
    }

    /// <summary>Accepts both drafts and keeps them as manual curves; the automatic mode then stops following the season.</summary>
    /// <remarks>Both commands are created lazily because a field initializer cannot reference an
    /// instance method, and the curves this partial class shares are created in the constructor.</remarks>
    public ICommand CommitCurveDraftCommand => _commitCurveDraftCommand ??= new RelayCommand(CommitCurveDraft);

    /// <summary>Restores both drafts to what they started from; the automatic curves keep following the season.</summary>
    public ICommand CancelCurveDraftCommand => _cancelCurveDraftCommand ??= new RelayCommand(CancelCurveDraft);

    private ICommand? _commitCurveDraftCommand;
    private ICommand? _cancelCurveDraftCommand;

    private void HookCurveAuto()
    {
        if (_autoHooked) return;
        _autoHooked = true;

        CurveAuto.AutoModeChanged -= OnCurveAutoModeChanged;
        CurveAuto.AutoModeChanged += OnCurveAutoModeChanged;
        CurveAuto.AutoSelectionChanged -= OnCurveAutoSelectionChanged;
        CurveAuto.AutoSelectionChanged += OnCurveAutoSelectionChanged;
        CurveAuto.RecipeChanged -= OnCurveAutoRecipeChanged;
        CurveAuto.RecipeChanged += OnCurveAutoRecipeChanged;
        CurveAuto.RegenerateRequested -= OnCurveAutoRegenerateRequested;
        CurveAuto.RegenerateRequested += OnCurveAutoRegenerateRequested;

        foreach (var channel in _curveChannels)
        {
            // 只订阅一次（_autoHooked 早退）；摘除与其余图表订阅一起在 ControlViewModel.Dispose 里做。
            channel.Chart.SettingsChanged += OnCurveSettingsChanged;
            channel.Chart.DraftChanged -= OnCurveDraftChanged;
            channel.Chart.DraftChanged += OnCurveDraftChanged;
        }

        StartCurveAutoClock();
    }

    private void StartCurveAutoClock()
    {
        if (_curveClockTimer is not null) return;
        // Production precondition: the view model is created by the Avalonia application, so
        // a dispatcher exists. Without one (headless tests) there is no loop to tick on, and
        // touching Dispatcher.UIThread would install its synchronization context on the
        // calling thread and strand every ConfigureAwait(true) continuation — such a view
        // model intentionally never runs the curve-auto clock.
        if (Avalonia.Application.Current is null) return;

        // A dispatcher timer (not the scheduler's background timer) is used because a regeneration
        // raises property changes on these view models, which must stay on the UI thread.
        _curveClockTimer = new DispatcherTimer { Interval = CurveAutoClockInterval };
        _curveClockTimer.Tick += OnCurveAutoClockTick;
        _curveClockTimer.Start();
    }

    /// <summary>Stops the clock, cancels a pending recipe regeneration, and detaches the auto-curve handlers.</summary>
    private void DisposeCurveAuto()
    {
        if (_curveClockTimer is not null)
        {
            _curveClockTimer.Stop();
            _curveClockTimer.Tick -= OnCurveAutoClockTick;
            _curveClockTimer = null;
        }

        _autoRecipeDebounce?.Cancel();
        _autoRecipeDebounce?.Dispose();
        _autoRecipeDebounce = null;

        // 这些订阅由 HookCurveAuto 建立，必须成对摘下：视图模型随窗口一起释放，之后如果还有
        // 任何代码改动 CurveAuto 的状态，回调会打到一个已经释放的 VM 上。
        CurveAuto.AutoModeChanged -= OnCurveAutoModeChanged;
        CurveAuto.AutoSelectionChanged -= OnCurveAutoSelectionChanged;
        CurveAuto.RecipeChanged -= OnCurveAutoRecipeChanged;
        CurveAuto.RegenerateRequested -= OnCurveAutoRegenerateRequested;
        foreach (var channel in _curveChannels)
        {
            channel.Chart.DraftChanged -= OnCurveDraftChanged;
        }
        _autoHooked = false;
    }

    private void OnCurveAutoClockTick(object? sender, EventArgs e)
    {
        // 选中显示器走 UI 路径；其余显示器是持续后台任务，同样要在跨天时刷新自动曲线。
        EnsureFreshCurves();
        RefreshStalePageCurves();
    }

    private void OnCurveDraftChanged(object? sender, EventArgs e)
    {
        RaiseCurveDraftStateChanged();
        // 有草稿时提示必须点名通道：保存按钮只把有草稿的那条曲线写进它自己的手动槽，
        // 并只取消那一个通道的勾选，另一条曲线不受影响。
        if (HasCurveDraft)
        {
            var hint = DescribeCurveDraftHint();
            _curveDraftHintShown = hint;
            SetCurvePageStatus(hint);
            return;
        }

        // 草稿消失后不能把"有未保存的修改"留在状态栏：那句话已经不成立，而且提示语本身
        // 随草稿一起变空，没法再拿来比对，所以记住当时显示的原句。
        if (_curveDraftHintShown is not null && _curvePageStatus == _curveDraftHintShown)
        {
            SetCurvePageStatus(new CanonicalText("曲线已保存。"));
        }

        _curveDraftHintShown = null;
    }

    /// <summary>
    /// Turning the automatic mode on shows the automatic curve for each selected channel; turning it
    /// off shows the manual curve for both. Neither direction touches the anchors: the curves per
    /// channel are stored side by side, so switching back restores exactly what was there before.
    ///
    /// The switch is the <strong>per-monitor</strong> automatic/manual source mode: loading a monitor
    /// restores that monitor's own value, and toggling it changes only the current monitor's
    /// document/runtime. Other monitors' background tasks keep their own mode.
    ///
    /// A draft open at that moment is the one thing that must not be resolved silently in either
    /// direction, so the switch is put back and the user is told to save or discard first.
    /// </summary>
    /// <summary>
    /// 诊断：记录一次自动模式开关的状态变化（来源、monitor、old/new、可否切换、草稿）。
    /// 不改变行为；只在状态变化/载入/清空/草稿变化时调用，不随 tick 重复。
    /// </summary>
    private void LogCurveAutoSwitchState(string source, bool oldEnabled, bool newEnabled, string? reason = null)
    {
        DiagnosticLog.Write("INFO", "curve.auto.switch.state",
            $"source={source}; monitor={CurveMonitorId?.Value ?? "<none>"}; selectedMonitor={SelectedMonitor?.Id.Value ?? "<none>"}; " +
            $"oldEnabled={oldEnabled}; newEnabled={newEnabled}; canToggle={CanToggleCurveAuto}; hasDraft={HasCurveDraft}; reason={reason ?? "<none>"}");
    }

    /// <summary>
    /// 静默设置自动模式（不触发 AutoModeChanged）并记录状态来源。载入/清空/草稿回退走这里，
    /// 与用户点击（IsEnabled setter → AutoModeChanged）区分开。
    /// </summary>
    private void SetCurveAutoEnabled(string source, bool value, string? reason = null)
    {
        var old = CurveAuto.IsEnabled;
        // 此开关只切换自动曲线/手动曲线的来源；关闭后手动曲线仍继续调度，
        // 候选只在任务暂停、不可用或具体通道被禁用时撤销。
        CurveAuto.SetEnabled(value);
        // Publish the enabled state before asking the view to refresh: during monitor loads the
        // switch may still be disabled, and its queued TwoWay target update can be dropped there.
        OnPropertyChanged(nameof(CanToggleCurveAuto));
        CurveAutoSwitchRefreshRequested?.Invoke(this, EventArgs.Empty);
        LogCurveAutoSwitchState(source, old, value, reason);
    }

    private void OnCurveAutoModeChanged(object? sender, EventArgs e)
    {
        var enabled = CurveAuto.IsEnabled;
        var monitorId = CurveMonitorId?.Value ?? "<none>";
        var selectedId = SelectedMonitor?.Id.Value ?? "<none>";
        // 用户点击入口：IsEnabled 的 TwoWay binding 只会在用户操作时写入，SetEnabled 是静默的。
        // 若开关被禁用（无显示器/有草稿），点击不会到这里，原因见 curve.auto.switch.state 的 canToggle/reason。
        DiagnosticLog.Write("INFO", "curve.auto.switch.clicked",
            $"monitor={monitorId}; selectedMonitor={selectedId}; switchIsEnabled={CanToggleCurveAuto}; canToggle={CanToggleCurveAuto}; " +
            $"curveAutoEnabled={enabled}; hasDraft={HasCurveDraft}");
        DiagnosticLog.Write("INFO", "curve.auto.mode.changed",
            $"monitor={monitorId}; selectedMonitor={selectedId}; expectedAutoEnabled={enabled}; draftBlocked={HasCurveDraft}");
        if (HasCurveDraft)
        {
            // The mode is put back where it was, so every message below says "not changed" — claiming
            // the new mode took effect while the switch was reverted would be the lie this guard exists
            // to avoid. SetEnabled is silent, so reverting cannot re-enter this handler.
            CurveAuto.SetStatus(enabled
                ? new CanonicalText("曲线有未保存的修改，自动模式未开启。请先保存或取消该修改。")
                : new CanonicalText("曲线有未保存的修改，自动模式仍为开启。请先保存或取消该修改。"));
            SetCurveAutoEnabled("draft-revert", !enabled, "draft-blocked");
            DiagnosticLog.Write("INFO", "curve.auto.mode.applied",
                $"monitor={monitorId}; selectedMonitor={selectedId}; autoEnabled={!enabled}; applied=false; reason=draft-blocked");
            return;
        }

        // 用户操作只改变当前显示器：来源模式进入状态树，由 Effect 落盘并发布。
        if (CurveMonitorId is not { } id || _curvePages.TryGet(id) is not { IsReady: true } page)
        {
            // 没有可用文档时开关回到原位：这台显示器当前没有可改的来源模式。
            SetCurveAutoEnabled("no-document", !enabled, "page-not-ready");
            return;
        }

        DispatchCurveAction(new CurveAction.SetAutoEnabled(id, page.Generation, enabled));

        if (!enabled)
        {
            CurveAuto.SetStatus(new CanonicalText("自动模式已关闭，曲线都使用手动曲线。"));
            // A note about the recipe's location describes curves that are no longer the ones in use.
            SetLocationWarning(null);
            ShowEffectiveCurves();
            // 关闭自动模式是曲线来源的切换，必须立刻重新发布快照：调度器只认快照里的自动槽，
            // 不重建的话后台还会按上一份自动锚点继续写硬件，直到下一次编辑为止。
            RebuildAndPublishSnapshot();
            LogCurveAutoSwitchState("user-toggle-applied", !enabled, enabled);
            DiagnosticLog.Write("INFO", "curve.auto.mode.applied",
                $"monitor={monitorId}; selectedMonitor={selectedId}; autoEnabled=false; applied=true; saved=dispatched; published=true");
            return;
        }

        // A channel that has no automatic curve yet, or only yesterday's, has to be generated before
        // it can be shown; the channels that are already current are left exactly as they are.
        // 生成没有写入任何曲线时（例如今天的曲线已经是最新的）RegenerateCurves 不会落盘，
        // 这里补一次，保证该显示器自己的文档保存了新的来源模式。
        var regenerated = RegenerateCurves(announce: true, staleOnly: true);
        if (!regenerated)
        {
            _ = PersistCurvePageNowAsync();
        }

        // 一个通道都没勾选是合法状态：此时开关开着但曲线仍走手动，必须说清楚，否则用户会以为
        // 自动曲线正在生效。
        if (!CurveAuto.AnySelected)
        {
            CurveAuto.SetStatus(new CanonicalText("未选择任何曲线，曲线都使用手动曲线。"));
        }
        else if (CurveAuto.StatusText.Length == 0)
        {
            CurveAuto.SetStatus(new CanonicalText("正在使用自动曲线。"));
        }

        ShowEffectiveCurves();
        // 当前显示器的来源模式变化后必须发布一致的完整集合：只改变这一台的 AutoEnabled，
        // 其他显示器的任务保持各自配置。
        RebuildAndPublishCurveSet();
        LogCurveAutoSwitchState("user-toggle-applied", !enabled, enabled);
        DiagnosticLog.Write("INFO", "curve.auto.mode.applied",
            $"monitor={monitorId}; selectedMonitor={selectedId}; autoEnabled=true; applied=true; regenerated={regenerated}; saved=dispatched; published=true");
    }

    /// <summary>
    /// A channel's checkbox changed. The curve shown for that channel follows immediately, so the user
    /// sees the effect of the checkbox without having to regenerate anything.
    /// </summary>
    private void OnCurveAutoSelectionChanged(object? sender, EventArgs e)
    {
        if (_isUpdatingCurveCharts) return;
        if (CurveMonitorId is not { } id || _curvePages.TryGet(id) is not { IsReady: true } page) return;

        // 勾选状态只存在自动槽里；从未生成过自动曲线的通道按默认勾选处理，文档里没有可写的勾选位。
        foreach (var definition in CurveChannels.All)
        {
            var channel = Channel(definition.Kind);
            var selected = channel.IsSelected;
            if (page.AutoSlot(definition.Kind) is not { } slot || slot.Selected == selected) continue;
            DispatchCurveAction(new CurveAction.ToggleChannel(id, page.Generation, definition.Kind, selected));
        }

        // 勾上的通道可能还没有自动曲线（首次开启就取消勾选再勾回来），按需补算一次。
        if (CurveAuto.IsEnabled)
        {
            RegenerateCurves(announce: false, staleOnly: true);
        }

        ShowEffectiveCurves();

        var anySelected = CurveAuto.AnySelected;
        CurveAuto.SetStatus(!CurveAuto.IsEnabled
            ? new CanonicalText("自动模式已关闭，曲线都使用手动曲线。")
            : anySelected
                ? new CanonicalText("当前使用自动曲线的通道：{0}。", DescribeSelectedChannels())
                : new CanonicalText("未选择任何曲线，曲线都使用手动曲线。"));

        // 一个通道都没勾时自动曲线等于没开，位置合理性提示留着只会造成误解。
        if (!CurveAuto.IsEnabled || !anySelected)
        {
            SetLocationWarning(null);
        }

        // 勾选变化改变了哪些通道走自动曲线，调度器读的是快照，必须当场重发。
        RebuildAndPublishSnapshot();
    }

    /// <summary>
    /// Names the checked channels for the status line, in UI order; empty when none is checked.
    /// The names come from the channel table, so a new channel appears here without a code change.
    /// The separator belongs to the language, so the names are joined when the line is rendered.
    /// </summary>
    private CanonicalText DescribeSelectedChannels()
    {
        var selected = CurveChannels.All
            .Where(definition => CurveAuto.IsSelected(definition.Kind))
            .ToList();
        if (selected.Count == 0) return CanonicalText.Empty;

        return new CanonicalText(
            "{0}",
            CanonicalText.Join("、", selected.Select(definition => new CanonicalText(definition.TitleZh))));
    }

    /// <summary>
    /// Applies an edited recipe. The recipe is the only thing the automatic mode follows, so an edit
    /// must reach the owner's parsed copy even while the mode is off: the zone in it decides when the
    /// curves are next recomputed, and a later switch-on must restore the coordinates the user typed
    /// instead of the defaults.
    /// </summary>
    private void OnCurveAutoRecipeChanged(object? sender, EventArgs e)
    {
        // A half-typed field is normal while editing a recipe, so only a recipe that parses is stored
        // or applied. The debounce below waits for the typing to settle before rebuilding anything.
        if (!CurveAuto.TryBuildRecipe(out var recipe, out _)) return;

        // Stored immediately (no debounce): this is what the scheduler's zone and the rollover check
        // read, and it is cheap. Only the expensive solar rebuild waits.
        _autoRecipe = recipe;
        if (CurveMonitorId is { } id && _curvePages.TryGet(id) is { IsReady: true } page)
        {
            DispatchCurveAction(new CurveAction.RecipeChanged(id, page.Generation, recipe));
        }

        _autoRecipeDebounce?.Cancel();
        _autoRecipeDebounce?.Dispose();
        _autoRecipeDebounce = new CancellationTokenSource();
        var token = _autoRecipeDebounce.Token;
        _ = ApplyRecipeAfterDelayAsync(token);
    }

    private async System.Threading.Tasks.Task ApplyRecipeAfterDelayAsync(CancellationToken cancellationToken)
    {
        try
        {
            await System.Threading.Tasks.Task.Delay(CurveAutoRecipeDebounce, cancellationToken);
            if (cancellationToken.IsCancellationRequested) return;

            // The recipe was stored by the handler; only the anchors depend on whether the mode is on.
            if (!CurveAuto.IsEnabled)
            {
                // Nothing is generated, but the new recipe still has to be persisted and the location
                // note still has to describe the place the user just typed.
                RebuildAndPublishSnapshot();
                RefreshLocationWarning();
                return;
            }

            // Applying the recipe over an open draft would discard an unsaved edit without asking, so the
            // draft is reported and left alone. The recipe itself is already stored above, so nothing is
            // lost: saving or cancelling the draft is all that remains.
            if (HasCurveDraft)
            {
                CurveAuto.SetStatus(new CanonicalText("位置已更新，但曲线有未保存的修改，未按新位置重新生成。请先保存或取消该修改。"));
                return;
            }

            RegenerateCurves(announce: false, staleOnly: false);
        }
        catch (OperationCanceledException)
        {
            // A newer keystroke superseded this pending regeneration.
        }
    }

    private void OnCurveAutoRegenerateRequested(object? sender, EventArgs e) =>
        // The explicit button reports why it skipped a draft instead of silently dropping it.
        RegenerateCurves(announce: true, staleOnly: false);

    /// <summary>
    /// Rebuilds the automatic curves from the recipe and today's solar events.
    ///
    /// An open draft always wins: no path here discards one, because a draft is an edit the user has not
    /// saved, and overwriting it would delete work without asking. The draft bar (or Ctrl+S / Esc) is the
    /// only way out, and every caller either reports that or has already ruled drafts out.
    ///
    /// <paramref name="staleOnly"/> restricts the write to curves whose generation date is no longer
    /// today's, which is what a date rollover needs: one curve can be stale while the other is a manual
    /// shape the user saved under the same automatic mode, and a rollover must never rewrite the last.
    ///
    /// An explicit generation that stores nothing does <strong>not</strong> turn the switch off: the
    /// switch is this monitor's own source mode, so a display that cannot write an automatic curve
    /// must not change any other monitor's mode. The reason is reported instead, and the switch stays
    /// where the user put it. A rollover is silent for the same reason.
    /// <paramref name="staleOnly"/> keeps a background tick from rewriting anything that is not stale.
    /// </summary>
    private bool RegenerateCurves(bool announce, bool staleOnly)
    {
        if (CurveMonitorId is not { } id || _curvePages.TryGet(id) is not { IsReady: true } page)
        {
            if (announce)
                CurveAuto.SetStatus(new CanonicalText("请先选择显示器，再生成曲线。"));
            return false;
        }

        if (HasCurveDraft)
        {
            // A user's unsaved edit outranks every regeneration: keep the draft and say why. A silent
            // background check must not repaint the status line, so it only reports when the user asked.
            if (announce)
                CurveAuto.SetStatus(new CanonicalText("曲线有未保存的修改，已跳过自动重算。"));
            return false;
        }

        if (!CurveAuto.TryBuildRecipe(out var recipe, out var error))
        {
            CurveAuto.SetValidation(error);
            if (announce) CurveAuto.SetStatus(error);
            // A recipe that does not parse has no location to judge, so any previous note would describe
            // coordinates the user has already left behind.
            SetLocationWarning(null);
            return false;
        }

        if (!CurveTimeZone.TryResolve(recipe.TimeZoneId, out var timeZone))
        {
            var zoneError = new CanonicalText("无法识别时区“{0}”。", recipe.TimeZoneId);
            CurveAuto.SetValidation(zoneError);
            if (announce) CurveAuto.SetStatus(zoneError);
            SetLocationWarning(null);
            return false;
        }

        _autoRecipe = recipe;
        CurveAuto.SetValidation(null);

        // The generation date is the recipe's own local date: a curve is a function of local wall-clock
        // time, so a display in another zone must not follow this machine's date. CurveClock is the one
        // place an instant becomes that date, and the zone is always the configured one — the host zone
        // is never consulted once the recipe names a zone.
        var clock = new CurveClock(timeZone, DateTimeOffset.UtcNow);
        var solarDate = clock.LocalDate;
        var generatedDate = solarDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var solar = SolarCalculator.Compute(solarDate, recipe.Latitude, recipe.Longitude, timeZone);

        // Diagnostic only: the curve is still generated, saved and applied for exactly what was typed.
        SetLocationWarning(solar);

        var built = ApplyGeneratedCurves(page, solar, generatedDate, staleOnly);
        var generation = built.Generation;

        // 已提交的文档变化只有一条出口：整体替换该显示器的文档（自动生成只写自动槽）。
        if (generation.Applied.Count > 0)
        {
            DispatchCurveAction(new CurveAction.DocumentEdited(id, page.Generation, built.Settings));
        }

        // 槽位字段本身没有变更通知，所以生成/跳过/失败之后都必须显式把生效曲线画出来：否则"重新生成"
        // 之后图表还停在旧锚点上，而调度器已经在写新曲线。没有草稿时才会走到这里（上面已提前返回）。
        ShowEffectiveCurves();

        if (generation.Applied.Count == 0)
        {
            // A rollover that had nothing to write is not a failure and must not touch the switch:
            // the curves are either already current or manual curves the user chose to keep.
            if (staleOnly) return false;

            // Nothing ticked is a valid state, not a failure: the recipe drives no curve and every
            // channel keeps its manual curve. Turning the switch off here would fight the user, who
            // only asked to stop following the recipe.
            if (!CurveAuto.AnySelected)
            {
                CurveAuto.SetStatus(new CanonicalText("未选择任何曲线，所有通道都使用手动曲线。"));
                return false;
            }

            // 自动模式是每台显示器自己的来源模式：这台显示器写不出曲线只说明它当前没有可写的自动曲线，
            // 只说明原因并保持该显示器的开关原位，不影响其他显示器。
            object? reason = generation.Warnings.Count > 0
                ? CanonicalText.Join("；", generation.Warnings)
                : DescribeAutoGenerationProblems() ?? new CanonicalText("当前显示器没有可写入的自动曲线。");
            CurveAuto.SetStatus(new CanonicalText("未生成自动曲线：{0}", reason));
            return false;
        }

        CurveAuto.SetSummary(BuildCurveAutoSummary(solar, recipe));

        // A curve that could not be generated is reported even when the other one succeeded: the
        // skipped channel would otherwise look generated, and the user would have no hint that half of
        // the recipe never reached the display. The sentence is pushed even for a silent background
        // rebuild, because a warning is new information rather than a repeat of the last status.
        var skipped = generation.Warnings.Count > 0
            ? CanonicalText.Join("；", generation.Warnings)
            : null;
        if (announce || skipped is not null)
        {
            CurveAuto.SetStatus(new CanonicalText(
                "已按位置重新生成{0}（{1}）{2}。",
                DescribeAppliedCurves(generation.Applied),
                generatedDate,
                skipped));
        }

        // Persist and republish so the scheduler samples the new anchors on its next tick.
        // 文档变化已经由 Effect 排队保存；这里再显式 Flush 一次，保持"用户显式操作立刻落盘"的手感。
        _ = PersistCurvePageNowAsync();
        RebuildAndPublishSnapshot();
        RaiseCurveDraftStateChanged();
        return true;
    }

    /// <summary>Outcome of one generation: the curves that were stored and the ones that were not.</summary>
    /// <param name="Applied">Kinds whose anchors were replaced.</param>
    /// <param name="Warnings">One canonical sentence per skipped kind, ready for the status line.</param>
    private sealed record CurveGeneration(List<CurveControlKind> Applied, List<CanonicalText> Warnings);

    /// <summary>
    /// Builds every channel's curve for one solar day and stores the ones that could be built <em>into
    /// their automatic slots</em>. The manual slots are never touched: an automatic curve is a separate
    /// object that only takes effect while its channel's checkbox is on.
    ///
    /// The kinds that were stored and the reasons the others were not are both returned: a monitor
    /// without a color-temperature control still gets its brightness curve, but the skipped channel
    /// must be reported rather than silently looking generated.
    /// </summary>
    private (MonitorCurveSettings Settings, CurveGeneration Generation) ApplyGeneratedCurves(
        CurveMonitorState page,
        SolarDay solar,
        string generatedDate,
        bool staleOnly)
    {
        var applied = new List<CurveControlKind>(CurveChannels.All.Count);
        var warnings = new List<CanonicalText>(CurveChannels.All.Count);
        var settings = page.Settings;

        // The Kelvin resolver is only consulted by channels that declare they need one; passing it to
        // the others is harmless and keeps the call site free of per-channel branches.
        var resolver = CreateKelvinResolver(page.KelvinCodes);
        foreach (var channel in _curveChannels)
        {
            TryStore(channel.Kind, CurveAutoBuilder.Build(
                _autoRecipe, channel.Definition, channel.Chart.Range, solar, resolver));
        }

        return (settings, new CurveGeneration(applied, warnings));

        void TryStore(CurveControlKind kind, CurveAutoBuildResult built)
        {
            // A channel that is not ticked is never given an automatic curve: while it is unticked the
            // channel must keep following its manual curve, and writing a slot it does not use would
            // only be a curve nobody can see.
            if (!CurveAuto.IsSelected(kind)) return;

            // A stale-only write may not touch this channel: its curve is either already current or has
            // never been generated in a way that matters, and a rollover has no business replacing a
            // shape the user saved by hand in the manual slot (which this path cannot reach anyway).
            if (staleOnly && !NeedsFreshCurve(page, kind, generatedDate))
            {
                // Nothing to write; stay silent because the curve is correct as it stands.
                return;
            }

            if (built.Warning != CurveAutoBuildWarning.None)
            {
                warnings.Add(DescribeBuildWarning(kind, built.Warning));
                return;
            }

            // The stored flag copies the channel's own switch, purely so the document is readable on its
            // own. Nothing reads it back: the effective curve always takes the flag from the manual slot,
            // so generating a curve can never re-enable a channel the user switched off.
            settings = settings.WithChannel(
                kind,
                new CurveChannelSlot(
                    kind,
                    settings.ManualCurve(kind),
                    new CurveAutoSlot(
                        true,
                        new CurveSettings(
                            settings.ManualCurve(kind).IsEnabled,
                            built.Points.Count > 0 ? built.Points[0].Value : 0,
                            built.Points,
                            CurveSource.AutoSolar,
                            generatedDate))));
            applied.Add(kind);
        }
    }

    /// <summary>
    /// Turns one builder warning into the sentence the status line shows. The two warnings mean
    /// different things — "this display has no such control" versus "its color-temperature steps
    /// cannot be named" — and only the second one is fixable by changing the recipe, so they never
    /// share a message.
    /// </summary>
    private CanonicalText DescribeBuildWarning(CurveControlKind kind, CurveAutoBuildWarning warning)
    {
        // 这个警告只有色温会产生（档位无法换算成开尔文），所以文案就事论事，不按通道分支。
        if (warning == CurveAutoBuildWarning.ColorTemperatureUnavailable)
        {
            return new CanonicalText("色温曲线未生成：显示器上报的色温档位无法换算为开尔文");
        }

        var definition = CurveChannels.Get(kind);
        return new CanonicalText(
            "{0}曲线未生成：显示器未提供可写{0}",
            new CanonicalText(definition.TitleZh));
    }

    /// <summary>
    /// True when this channel's automatic slot is missing or was generated for a different local date.
    /// A draft is never "stale": its baseline is what the user is looking at, and regenerating under it
    /// would change what saving that draft means.
    /// </summary>
    private bool NeedsFreshCurve(CurveMonitorState page, CurveControlKind kind, string generatedDate)
    {
        if (Chart(kind).HasDraft) return false;
        return page.AutoSlot(kind)?.Curve is not { Source: CurveSource.AutoSolar, AutoGeneratedDate: var date }
            || !string.Equals(date, generatedDate, StringComparison.Ordinal);
    }

    /// <summary>The recipe's own local date, which is what a generation date is compared against.</summary>
    private static string CurveLocalDateValue(CurveAutoSettings recipe, TimeZoneInfo zone) =>
        new CurveClock(zone, DateTimeOffset.UtcNow).LocalDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>
    /// Recomputes automatic curves whose generation date is no longer the recipe's own local date.
    /// Called after a monitor is loaded and on the periodic clock tick; it never
    /// touches a manual curve or an open draft.
    ///
    /// The local date is derived here rather than inside <see cref="RegenerateCurves"/> so a tick can
    /// decide "nothing changed" without recomputing the solar day: the periodic clock only has to notice
    /// a date rollover, and re-deriving sun positions every 30 seconds would be pure waste.
    /// </summary>
    private bool EnsureFreshCurves()
    {
        if (CurveMonitorId is not { } id || !CurveAuto.IsEnabled) return false;
        if (_curvePages.TryGet(id) is not { IsReady: true } page) return false;

        if (CurveTimeZone.TryResolve(_autoRecipe.TimeZoneId, out var zone))
        {
            var today = CurveLocalDateValue(_autoRecipe, zone);
            var anyStale = CurveChannels.All.Any(definition => NeedsFreshCurve(page, definition.Kind, today));
            if (!anyStale)
            {
                // The curves are already for today, so nothing has to be regenerated — but the location
                // note belongs to the curves being followed, not to the last regeneration that happened
                // to run. Without this it would only ever appear at the instant anchors are written.
                RefreshLocationWarning();
                return false;
            }
        }

        return RegenerateCurves(announce: false, staleOnly: true);
    }

    /// <summary>
    /// Shows the location diagnostic for the solar day the automatic curves describe, or clears it.
    /// <paramref name="solar"/> is null when no location can be judged (manual curves, no display).
    /// </summary>
    private void SetLocationWarning(SolarDay? solar)
    {
        if (solar is null)
        {
            _locationWarningKey = null;
            CurveAuto.SetLocationWarning(null);
            return;
        }

        CurveAuto.SetLocationWarning(DescribeLocationWarning(solar));
        _locationWarningKey = (solar.Date, solar.Latitude, solar.Longitude, solar.TimeZoneId);
    }

    /// <summary>
    /// Refreshes the location diagnostic without regenerating any curve.
    ///
    /// Called where the curves are already current — after a monitor is loaded, and on the clock tick
    /// that found nothing stale — so a mismatched location or zone stays visible for as long as the
    /// automatic curves are the ones being followed, instead of only for the moment they were written.
    /// The 1440-sample solar day is recomputed only when the recipe's local date or coordinates change.
    /// </summary>
    private void RefreshLocationWarning()
    {
        if (CurveMonitorId is null || !CurveAuto.IsEnabled)
            return;

        // A half-typed field is not a location to judge; the recipe editor only applies once it parses.
        if (!CurveAuto.TryBuildRecipe(out var recipe, out _))
            return;

        if (!CurveTimeZone.TryResolve(recipe.TimeZoneId, out var zone))
            return;

        var solarDate = new CurveClock(zone, DateTimeOffset.UtcNow).LocalDate;
        if (LooksLike(solarDate, recipe))
            return;

        SetLocationWarning(SolarCalculator.Compute(solarDate, recipe.Latitude, recipe.Longitude, zone));
    }

    /// <summary>True when the stored diagnostic key still describes the recipe's current date and place.</summary>
    private bool LooksLike(DateOnly solarDate, CurveAutoSettings recipe)
        => _locationWarningKey is { } previous
            && previous.Date == solarDate
            && previous.Latitude == recipe.Latitude
            && previous.Longitude == recipe.Longitude
            && string.Equals(previous.TimeZoneId, recipe.TimeZoneId, StringComparison.Ordinal);

    /// <summary>
    /// Builds the non-blocking hint about a location that does not match its zone, or null when the
    /// two agree. Never blocks the save and never rewrites the zone.
    /// </summary>
    private CanonicalText? DescribeLocationWarning(SolarDay solar)
    {
        if (SolarCalculator.NoonDeviationMinutes(solar) <= SolarCalculator.LocationToleranceMinutes)
            return null;

        return new CanonicalText("注意：该经纬度与时区的太阳正午相差较多，可能不是同一个地点；曲线仍按你填写的位置生成。");
    }

    /// <summary>
    /// Maps a reported color-temperature code to the Kelvin temperature it selects, so a Kelvin value
    /// typed into the recipe becomes a code the monitor actually reports. A code nobody can name is
    /// deliberately absent: the builder then refuses to write the color-temperature curve instead of
    /// guessing which code means "warm".
    /// </summary>
    private Dictionary<uint, double> ReadKelvinCodes()
    {
        var codes = new Dictionary<uint, double>();
        var control = DiscreteControls.FirstOrDefault(item => item.Code == CurveCapabilityMapper.ColorTemperatureVcpCode);
        if (control is null) return codes;

        foreach (var option in control.Options)
        {
            if (!CurveDisplayLabels.TryGetKelvin(option.Value, out var kelvin) &&
                !CurveDisplayLabels.TryParseKelvin(option.Label, out kelvin))
                continue;

            if (kelvin > 0) codes[option.Value] = kelvin;
        }

        return codes;
    }

    /// <summary>
    /// 从显示器能力字符串里的 0x14 枚举档位构建 Kelvin 码表。后台显示器没有绑定控件，
    /// 但它的能力快照里有同一份枚举与描述，因此使用与选中显示器相同的标签规则。
    /// </summary>
    private static Dictionary<uint, double> ReadKelvinCodes(VcpFeature feature)
    {
        var codes = new Dictionary<uint, double>();
        foreach (var option in BuildDiscreteOptions(feature))
        {
            if (!CurveDisplayLabels.TryGetKelvin(option.Value, out var kelvin) &&
                !CurveDisplayLabels.TryParseKelvin(option.Label, out kelvin))
                continue;

            if (kelvin > 0) codes[option.Value] = kelvin;
        }

        return codes;
    }

    /// <summary>Same resolver over an explicit code table, used by background monitor tasks.</summary>
    private static Func<double, uint>? CreateKelvinResolver(IReadOnlyDictionary<uint, double> codes)
    {
        if (codes.Count == 0) return null;

        return kelvin =>
        {
            if (!double.IsFinite(kelvin) || kelvin <= 0)
                throw new ArgumentOutOfRangeException(nameof(kelvin), kelvin, "Kelvin must be a positive, finite temperature.");

            var best = codes.Keys.OrderBy(code => Math.Abs(codes[code] - kelvin)).First();
            return best;
        };
    }

    /// <summary>
    /// Accepts every open draft and stores each one as <em>that channel's own</em> manual curve, then
    /// unticks that channel's checkbox. Reached from <see cref="CommitCurveDraftCommand"/> and from the
    /// chart's Ctrl+S gesture.
    ///
    /// The automatic mode itself stays on: saving a draft means "keep this shape", not "abandon the
    /// recipe". Only the saved channel stops following the recipe, so the other channel keeps whatever
    /// it was doing.
    /// </summary>
    internal void CommitCurveDraft()
    {
        if (!HasCurveDraft) return;
        if (CurveMonitorId is not { } id || _curvePages.TryGet(id) is not { IsReady: true } page) return;

        var kept = new List<CurveControlKind>(CurveChannels.All.Count);
        var settings = page.Settings;
        _isUpdatingCurveCharts = true;
        try
        {
            foreach (var channel in _curveChannels)
            {
                var chart = channel.Chart;
                if (!chart.HasDraft) continue;

                chart.CommitDraft();
                // Capture() after the commit returns the anchors the user just shaped, labelled manual —
                // reading it while the draft was open would have returned the pre-edit baseline instead.
                var captured = chart.Capture();
                // Untick only this channel: curves are saved separately, so saving one must never change
                // what the other one follows. LoadSelection stays silent because the owner already knows.
                settings = settings.WithChannel(
                    channel.Kind,
                    new CurveChannelSlot(
                        channel.Kind,
                        captured,
                        settings.AutoSlot(channel.Kind) is { } auto ? auto with { Selected = false } : null));
                channel.LoadSelection(false);
                kept.Add(channel.Kind);
            }
        }
        finally
        {
            _isUpdatingCurveCharts = false;
        }

        if (kept.Count == 0) return;

        // With no channel ticked the recipe drives nothing, so a note about its location would describe
        // curves nobody is using.
        var stillAutomatic = CurveAuto.AnySelected;
        if (!stillAutomatic) SetLocationWarning(null);

        CurveAuto.SetStatus(DescribeSavedDrafts(kept, stillAutomatic));

        DispatchCurveAction(new CurveAction.DocumentEdited(id, page.Generation, settings));
        RebuildAndPublishSnapshot();
        RaiseCurveDraftStateChanged();
    }

    /// <summary>The sentence that says which channels were kept as manual curves and what follows now.</summary>
    private CanonicalText DescribeSavedDrafts(List<CurveControlKind> kept, bool stillAutomatic)
    {
        var keptText = CanonicalText.Join("与", kept.Select(CurveChannelName));

        // 所有通道都保存时全部勾选都已被取消，所以这里只有一种情形：主开关还开着但没有通道选中。
        if (kept.Count == CurveChannels.All.Count)
        {
            return new CanonicalText(
                "{0}都已保存为各自的手动曲线，自动模式仍开启，但没有通道选中。",
                keptText);
        }

        var others = CurveChannels.All
            .Where(definition => kept.All(kind => kind != definition.Kind))
            .Select(definition => CurveChannelName(definition.Kind))
            .ToList();
        // 走到这里必然还有没保存的通道（否则上面那个分支已经返回），所以 others 一定非空。
        var otherText = stillAutomatic
            ? new CanonicalText("，{0}仍使用自动曲线。", CanonicalText.Join("与", others))
            : new CanonicalText("，{0}使用手动曲线。", CanonicalText.Join("与", others));

        return new CanonicalText("{0}已保存为手动曲线{1}", keptText, otherText);
    }

    /// <summary>Names a channel the way the page names it: "亮度曲线" / "the brightness curve".</summary>
    private static CanonicalText CurveChannelName(CurveControlKind kind)
    {
        var definition = CurveChannels.Get(kind);
        return new CanonicalText("{0}曲线", new CanonicalText(definition.TitleZh));
    }

    /// <summary>
    /// Restores every draft to its baseline and keeps the automatic mode. Reached from
    /// <see cref="CancelCurveDraftCommand"/> and from each chart's Esc gesture.
    /// </summary>
    internal void CancelCurveDraft()
    {
        if (!HasCurveDraft) return;

        _isUpdatingCurveCharts = true;
        try
        {
            foreach (var channel in _curveChannels) channel.Chart.CancelDraft();
        }
        finally
        {
            _isUpdatingCurveCharts = false;
        }

        CurveAuto.SetStatus(CurveAuto.IsEnabled
            ? new CanonicalText("已放弃未保存的修改，仍使用自动曲线。")
            : new CanonicalText("已放弃未保存的修改。"));

        // 草稿没有改动已提交文档，因此不产生保存：状态树里的文档本来就是这份。
        RebuildAndPublishSnapshot();
        RaiseCurveDraftStateChanged();
    }

    /// <summary>Short description of the generated profile, shown under the recipe editor.</summary>
    private CanonicalText BuildCurveAutoSummary(SolarDay solar, CurveAutoSettings recipe)
    {
        string Describe(double? minutes) => minutes is { } value
            ? CurveEvaluator.FormatClock(value)
            : "--:--";

        var daylight = solar.State switch
        {
            SolarDayState.PolarDay => new CanonicalText("极昼"),
            SolarDayState.PolarNight => new CanonicalText("极夜"),
            _ => new CanonicalText(
                "日出 {0}，日落 {1}。",
                Describe(solar.SunriseMinutes),
                Describe(solar.SunsetMinutes))
        };

        // 每个通道一行：白天/夜间两个值与单位都来自描述表，加通道不用改这里。
        var values = CanonicalText.Join("；", CurveChannels.All.Select(definition =>
        {
            var day = FormatAutoNumber(definition.DayValue(recipe));
            var night = FormatAutoNumber(definition.NightValue(recipe));
            return new CanonicalText(
                "白天{0} {1}{2}，夜间{0} {3}{2}",
                new CanonicalText(definition.TitleZh),
                day,
                definition.RecipeUnit,
                night);
        }));

        return new CanonicalText(
            "{0} {1}{2}。",
            solar.Date.ToString("yyyy-MM-dd", CultureInfo.CurrentCulture),
            daylight,
            values);
    }

    private CanonicalText DescribeAppliedCurves(List<CurveControlKind> applied)
    {
        // 顺序固定为页面顺序，所以同一次生成的各条曲线描述每次都一样。
        var names = CurveChannels.All
            .Where(definition => applied.Contains(definition.Kind))
            .Select(definition => new CanonicalText("{0}曲线", new CanonicalText(definition.TitleZh)))
            .ToList();

        return new CanonicalText("{0}", CanonicalText.Join("与", names));
    }

    /// <summary>Why no curve could be built, or null when the display simply offers nothing writable.</summary>
    private CanonicalText? DescribeAutoGenerationProblems()
    {
        var problems = new List<CanonicalText>();

        foreach (var definition in CurveChannels.All)
        {
            var title = new CanonicalText(definition.TitleZh);

            if (!Channel(definition.Kind).Chart.IsSupported)
            {
                problems.Add(new CanonicalText("当前显示器不支持{0}曲线", title));
                continue;
            }

            // 需要解析器的通道（色温）在档位无法换算成开尔文时同样算不可用。
            if (definition.RequiresDeviceResolver && ReadKelvinCodes().Count == 0)
            {
                problems.Add(new CanonicalText(
                    "显示器上报的{0}档位无法换算为开尔文，无法生成{0}曲线",
                    title));
            }
        }

        return problems.Count == 0
            ? null
            : new CanonicalText("{0}。", CanonicalText.Join("；", problems));
    }

    private static string FormatAutoNumber(double value) =>
        Math.Round(value, 2, MidpointRounding.AwayFromZero).ToString("0.##", CultureInfo.InvariantCulture);
}
