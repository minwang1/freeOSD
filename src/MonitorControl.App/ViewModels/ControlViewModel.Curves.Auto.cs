using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Windows.Input;
using Avalonia.Threading;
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

    /// <summary>
    /// The (date, latitude, longitude, zone) the location diagnostic was last computed from, or null
    /// when there is no diagnostic on screen. The warning is a property of the recipe's local date and
    /// coordinates — not of the moment the anchors were written — so the clock tick may skip the
    /// 1440-sample solar day whenever this key still matches.
    /// </summary>
    private (DateOnly Date, double Latitude, double Longitude, string TimeZoneId)? _locationWarningKey;

    /// <summary>
    /// The draft sentence last written to <c>CurvePageStatus</c>, or empty when none is showing. The
    /// hint itself is computed from the live drafts, so once the last draft is gone it can no longer be
    /// compared against the status line; remembering the exact text is what lets the handler below
    /// replace it instead of leaving a stale "unsaved edits" notice on screen.
    /// </summary>
    private string _curveDraftHintShown = string.Empty;

    /// <summary>True while any curve channel holds an unsaved draft that the user must save or discard.</summary>
    public bool HasCurveDraft => _curveChannels.Any(channel => channel.Chart.HasDraft);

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
    }

    /// <summary>
    /// Text for the unsaved-draft bar. It names the channels that have one, because the bar's save
    /// button writes each of them to its own manual curve and clears only that channel's checkbox.
    /// </summary>
    public string CurveDraftHint
    {
        get
        {
            var drafts = _curveChannels.Where(channel => channel.Chart.HasDraft).ToList();
            if (drafts.Count == 0) return string.Empty;

            if (drafts.Count == 1)
            {
                var title = drafts[0].Title;
                var english = drafts[0].Definition.TitleEn.ToLowerInvariant();
                return CurveText(
                    $"{title}曲线有未保存的修改，保存后存为手动曲线。",
                    $"The {english} curve has unsaved changes; saving stores it as the manual curve.");
            }

            // 通道数量是开放的，所以这里只说"多条"而不是逐个点名。
            return CurveText(
                "多条曲线都有未保存的修改，保存后分别存为各自的手动曲线。",
                "Several curves have unsaved changes; saving stores each as its own manual curve.");
        }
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
            channel.Chart.DraftChanged -= OnCurveDraftChanged;
            channel.Chart.DraftChanged += OnCurveDraftChanged;
        }

        StartCurveAutoClock();
    }

    private void StartCurveAutoClock()
    {
        if (_curveClockTimer is not null) return;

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

    private void OnCurveAutoClockTick(object? sender, EventArgs e) => EnsureFreshCurves();

    private void OnCurveDraftChanged(object? sender, EventArgs e)
    {
        RaiseCurveDraftStateChanged();
        // 有草稿时提示必须点名通道：保存按钮只把有草稿的那条曲线写进它自己的手动槽，
        // 并只取消那一个通道的勾选，另一条曲线不受影响。
        if (HasCurveDraft)
        {
            _curveDraftHintShown = CurveDraftHint;
            CurvePageStatus = _curveDraftHintShown;
            return;
        }

        // 草稿消失后不能把"有未保存的修改"留在状态栏：那句话已经不成立，而且提示语本身
        // 随草稿一起变空，没法再拿来比对，所以记住当时显示的原句。
        if (_curveDraftHintShown.Length > 0 && CurvePageStatus == _curveDraftHintShown)
        {
            CurvePageStatus = CurveText("曲线已保存。", "Curves saved.");
        }

        _curveDraftHintShown = string.Empty;
    }

    /// <summary>
    /// Turning the automatic mode on shows the automatic curve for each selected channel; turning it
    /// off shows the manual curve for both. Neither direction touches the anchors: the two curves per
    /// channel are stored side by side, so switching back restores exactly what was there before.
    ///
    /// A draft open at that moment is the one thing that must not be resolved silently in either
    /// direction, so the switch is put back and the user is told to save or discard first.
    /// </summary>
    private void OnCurveAutoModeChanged(object? sender, EventArgs e)
    {
        var enabled = CurveAuto.IsEnabled;
        if (HasCurveDraft)
        {
            // The mode is put back where it was, so every message below says "not changed" — claiming
            // the new mode took effect while the switch was reverted would be the lie this guard exists
            // to avoid. SetEnabled is silent, so reverting cannot re-enter this handler.
            CurveAuto.StatusText = enabled
                ? CurveText(
                    "曲线有未保存的修改，自动模式未开启。请先保存或取消该修改。",
                    "The curves have unsaved edits, so automatic mode was not turned on. Save or discard those edits first.")
                : CurveText(
                    "曲线有未保存的修改，自动模式仍为开启。请先保存或取消该修改。",
                    "The curves have unsaved edits, so automatic mode stays on. Save or discard those edits first.");
            CurveAuto.SetEnabled(!enabled);
            return;
        }

        if (!enabled)
        {
            CurveAuto.StatusText = CurveText(
                "自动模式已关闭，曲线都使用手动曲线。",
                "Automatic mode is off; the curves use their manual curves.");
            // A note about the recipe's location describes curves that are no longer the ones in use.
            SetLocationWarning(null);
            ShowEffectiveCurves();
            // 关闭自动模式是曲线来源的切换，必须立刻重新发布快照：调度器只认快照里的自动槽，
            // 不重建的话后台还会按上一份自动锚点继续写硬件，直到下一次编辑为止。
            RebuildAndPublishSnapshot();
            _ = SaveCurvesNowAsync();
            return;
        }

        // A channel that has no automatic curve yet, or only yesterday's, has to be generated before
        // it can be shown; the channels that are already current are left exactly as they are.
        RegenerateCurves(announce: true, staleOnly: true);

        // 一个通道都没勾选是合法状态：此时开关开着但曲线仍走手动，必须说清楚，否则用户会以为
        // 自动曲线正在生效。
        if (!CurveAuto.AnySelected)
        {
            CurveAuto.StatusText = CurveText(
                "未选择任何曲线，曲线都使用手动曲线。",
                "No curve is selected; the curves use their manual curves.");
        }
        else if (CurveAuto.StatusText.Length == 0)
        {
            CurveAuto.StatusText = CurveText(
                "正在使用自动曲线。",
                "Using the automatic curves.");
        }

        ShowEffectiveCurves();
    }

    /// <summary>
    /// A channel's checkbox changed. The curve shown for that channel follows immediately, so the user
    /// sees the effect of the checkbox without having to regenerate anything.
    /// </summary>
    private void OnCurveAutoSelectionChanged(object? sender, EventArgs e)
    {
        if (_isLoadingCurves) return;

        // 勾上的通道可能还没有自动曲线（首次开启就取消勾选再勾回来），按需补算一次。
        if (CurveAuto.IsEnabled)
        {
            RegenerateCurves(announce: false, staleOnly: true);
        }

        ShowEffectiveCurves();

        var anySelected = CurveAuto.AnySelected;
        CurveAuto.StatusText = !CurveAuto.IsEnabled
            ? CurveText("自动模式已关闭，曲线都使用手动曲线。", "Automatic mode is off; the curves use their manual curves.")
            : anySelected
                ? CurveText(
                    $"当前使用自动曲线的通道：{DescribeSelectedChannels()}。",
                    $"Automatic curves in use: {DescribeSelectedChannels()}.")
                : CurveText("未选择任何曲线，曲线都使用手动曲线。", "No curve is selected; the curves use their manual curves.");

        // 一个通道都没勾时自动曲线等于没开，位置合理性提示留着只会造成误解。
        if (!CurveAuto.IsEnabled || !anySelected)
        {
            SetLocationWarning(null);
        }

        // 勾选变化改变了哪些通道走自动曲线，调度器读的是快照，必须当场重发。
        RebuildAndPublishSnapshot();
        _ = SaveCurvesNowAsync();
    }

    /// <summary>
    /// Names the checked channels for the status line, in UI order; empty when none is checked.
    /// The names come from the channel table, so a new channel appears here without a code change.
    /// </summary>
    private string DescribeSelectedChannels()
    {
        var selected = CurveChannels.All
            .Where(definition => CurveAuto.IsSelected(definition.Kind))
            .ToList();
        if (selected.Count == 0) return string.Empty;

        return string.Join(
            CurveText("、", ", "),
            selected.Select(definition => CurveText(definition.TitleZh, definition.TitleEn.ToLowerInvariant())));
    }

    /// <summary>Points every channel chart at whichever of its two curves is live, draft permitting.</summary>
    private void ShowEffectiveCurves()
    {
        foreach (var definition in CurveChannels.All)
        {
            RefreshDisplayedCurve(definition.Kind);
        }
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
                _ = SaveCurvesNowAsync();
                return;
            }

            // Applying the recipe over an open draft would discard an unsaved edit without asking, so the
            // draft is reported and left alone. The recipe itself is already stored above, so nothing is
            // lost: saving or cancelling the draft is all that remains.
            if (HasCurveDraft)
            {
                CurveAuto.StatusText = CurveText(
                    "位置已更新，但曲线有未保存的修改，未按新位置重新生成。请先保存或取消该修改。",
                    "The location was updated, but the curves have unsaved edits, so they were not regenerated for it. Save or discard those edits first.");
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
    /// An explicit generation that stores nothing turns the automatic mode off, because the switch
    /// would otherwise advertise a mode that controls nothing. A rollover never does: it is not a user
    /// decision, and a capability read that failed for one tick must not silently discard a mode the
    /// user configured. <paramref name="staleOnly"/> is what makes that distinction unnecessary to
    /// undo afterwards — nothing stale means nothing is written and nothing is disabled.
    /// </summary>
    private bool RegenerateCurves(bool announce, bool staleOnly)
    {
        if (CurveMonitorId is null)
        {
            if (announce)
                CurveAuto.StatusText = CurveText(
                    "请先选择显示器，再生成曲线。",
                    "Select a display before generating curves.");
            return false;
        }

        if (HasCurveDraft)
        {
            // A user's unsaved edit outranks every regeneration: keep the draft and say why. A silent
            // background check must not repaint the status line, so it only reports when the user asked.
            if (announce)
                CurveAuto.StatusText = CurveText(
                    "曲线有未保存的修改，已跳过自动重算。",
                    "Unsaved curve edits are pending; the automatic curves were not regenerated.");
            return false;
        }

        if (!CurveAuto.TryBuildRecipe(out var recipe, out var error))
        {
            CurveAuto.ValidationText = error;
            if (announce) CurveAuto.StatusText = error;
            // A recipe that does not parse has no location to judge, so any previous note would describe
            // coordinates the user has already left behind.
            SetLocationWarning(null);
            return false;
        }

        if (!CurveTimeZone.TryResolve(recipe.TimeZoneId, out var timeZone))
        {
            var zoneError = CurveText(
                $"无法识别时区“{recipe.TimeZoneId}”。",
                $"Unrecognized time zone \"{recipe.TimeZoneId}\".");
            CurveAuto.ValidationText = zoneError;
            if (announce) CurveAuto.StatusText = zoneError;
            SetLocationWarning(null);
            return false;
        }

        _autoRecipe = recipe;
        CurveAuto.ValidationText = string.Empty;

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

        var generation = ApplyGeneratedCurves(solar, generatedDate, staleOnly);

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
                CurveAuto.StatusText = CurveText(
                    "未选择任何曲线，所有通道都使用手动曲线。",
                    "No channel is selected; every channel uses its manual curve.");
                return false;
            }

            // An explicit generation that wrote nothing must not leave the switch on: the mode would
            // advertise "automatic" while controlling nothing, and every later tick would report
            // success for a curve that never changes. SetEnabled is silent on purpose, so turning the
            // switch back off cannot re-enter the handler that caused this.
            var reason = generation.Warnings.Count > 0
                ? string.Join(CurveText("；", "; "), generation.Warnings)
                : DescribeAutoGenerationProblems() ?? CurveText(
                    "当前显示器没有可写入的自动曲线。",
                    "This display has no curve the automatic mode can write.");
            CurveAuto.SetEnabled(false);
            // 前缀单独本地化再拼接：reason 已经是本地化好的句子，直接整句查表永远查不到。
            CurveAuto.StatusText = CurveText("自动模式已关闭：", "Automatic mode was turned off: ") + reason;
            // 这次"关闭"是用户点出来的结论，必须马上落盘：AutoEnabled 是持久化字段，
            // 不写回去的话重启后开关会莫名重新打开。SaveCurvesNowAsync 写的是 CurvePageStatus，
            // 所以不会覆盖刚设置的 StatusText。
            _ = SaveCurvesNowAsync();
            return false;
        }

        CurveAuto.SummaryText = BuildCurveAutoSummary(solar, recipe);

        // A curve that could not be generated is reported even when the other one succeeded: the
        // skipped channel would otherwise look generated, and the user would have no hint that half of
        // the recipe never reached the display. The sentence is pushed even for a silent background
        // rebuild, because a warning is new information rather than a repeat of the last status.
        var skipped = generation.Warnings.Count > 0
            ? CurveText("；", "; ") + string.Join(CurveText("；", "; "), generation.Warnings)
            : string.Empty;
        if (announce || skipped.Length > 0)
        {
            CurveAuto.StatusText = CurveText(
                $"已按位置重新生成{DescribeAppliedCurves(generation.Applied)}（{generatedDate}）{skipped}。",
                $"Regenerated {DescribeAppliedCurves(generation.Applied)} for the location ({generatedDate}){skipped}.");
        }

        // Persist and republish so the scheduler samples the new anchors on its next tick.
        _ = SaveCurvesNowAsync();
        RebuildAndPublishSnapshot();
        RaiseCurveDraftStateChanged();
        return true;
    }

    /// <summary>Outcome of one generation: the curves that were stored and the ones that were not.</summary>
    /// <param name="Applied">Kinds whose anchors were replaced.</param>
    /// <param name="Warnings">One localized sentence per skipped kind, ready for the status line.</param>
    private sealed record CurveGeneration(List<CurveControlKind> Applied, List<string> Warnings);

    /// <summary>
    /// Builds every channel's curve for one solar day and stores the ones that could be built <em>into
    /// their automatic slots</em>. The manual slots are never touched: an automatic curve is a separate
    /// object that only takes effect while its channel's checkbox is on.
    ///
    /// The kinds that were stored and the reasons the others were not are both returned: a monitor
    /// without a color-temperature control still gets its brightness curve, but the skipped channel
    /// must be reported rather than silently looking generated.
    /// </summary>
    private CurveGeneration ApplyGeneratedCurves(SolarDay solar, string generatedDate, bool staleOnly)
    {
        var applied = new List<CurveControlKind>(CurveChannels.All.Count);
        var warnings = new List<string>(CurveChannels.All.Count);

        // The Kelvin resolver is only consulted by channels that declare they need one; passing it to
        // the others is harmless and keeps the call site free of per-channel branches.
        var resolver = CreateKelvinResolver();
        foreach (var channel in _curveChannels)
        {
            TryStore(channel.Kind, CurveAutoBuilder.Build(
                _autoRecipe, channel.Definition, channel.Chart.Range, solar, resolver));
        }

        return new CurveGeneration(applied, warnings);

        void TryStore(CurveControlKind kind, CurveAutoBuildResult built)
        {
            // A channel that is not ticked is never given an automatic curve: while it is unticked the
            // channel must keep following its manual curve, and writing a slot it does not use would
            // only be a curve nobody can see.
            if (!CurveAuto.IsSelected(kind)) return;

            // A stale-only write may not touch this channel: its curve is either already current or has
            // never been generated in a way that matters, and a rollover has no business replacing a
            // shape the user saved by hand in the manual slot (which this path cannot reach anyway).
            if (staleOnly && !NeedsFreshCurve(kind, generatedDate))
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
            // own. Nothing reads it back: EffectiveSlot always takes the flag from the manual slot, so
            // generating a curve can never re-enable a channel the user switched off.
            SetAutoSlot(kind, new CurveSettings(
                ManualSlot(kind).IsEnabled,
                built.Points.Count > 0 ? built.Points[0].Value : 0,
                built.Points,
                CurveSource.AutoSolar,
                generatedDate));
            applied.Add(kind);
        }
    }

    /// <summary>
    /// Turns one builder warning into the sentence the status line shows. The two warnings mean
    /// different things — "this display has no such control" versus "its color-temperature steps
    /// cannot be named" — and only the second one is fixable by changing the recipe, so they never
    /// share a message.
    /// </summary>
    private string DescribeBuildWarning(CurveControlKind kind, CurveAutoBuildWarning warning)
    {
        // 这个警告只有色温会产生（档位无法换算成开尔文），所以文案就事论事，不按通道分支。
        if (warning == CurveAutoBuildWarning.ColorTemperatureUnavailable)
        {
            return CurveText(
                "色温曲线未生成：显示器上报的色温档位无法换算为开尔文",
                "the color-temperature curve was not generated because none of the display's presets can be mapped to Kelvin");
        }

        var definition = CurveChannels.Get(kind);
        var english = definition.TitleEn.ToLowerInvariant();
        return CurveText(
            $"{definition.TitleZh}曲线未生成：显示器未提供可写{definition.TitleZh}",
            $"the {english} curve was not generated because the display reports no writable {english}");
    }

    /// <summary>
    /// True when this channel's automatic slot is missing or was generated for a different local date.
    /// A draft is never "stale": its baseline is what the user is looking at, and regenerating under it
    /// would change what saving that draft means.
    /// </summary>
    private bool NeedsFreshCurve(CurveControlKind kind, string generatedDate)
    {
        if (Chart(kind).HasDraft) return false;
        return AutoSlot(kind) is not { Source: CurveSource.AutoSolar, AutoGeneratedDate: var date }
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
        if (CurveMonitorId is null || !CurveAuto.IsEnabled)
            return false;

        if (CurveTimeZone.TryResolve(_autoRecipe.TimeZoneId, out var zone))
        {
            var today = CurveLocalDateValue(_autoRecipe, zone);
            var anyStale = CurveChannels.All.Any(definition => NeedsFreshCurve(definition.Kind, today));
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
            CurveAuto.LocationWarningText = string.Empty;
            return;
        }

        CurveAuto.LocationWarningText = DescribeLocationWarning(solar);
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
    /// Builds the non-blocking hint about a location that does not match its zone, or an empty string
    /// when the two agree. Never blocks the save and never rewrites the zone.
    /// </summary>
    private string DescribeLocationWarning(SolarDay solar)
    {
        if (SolarCalculator.NoonDeviationMinutes(solar) <= SolarCalculator.LocationToleranceMinutes)
            return string.Empty;

        return CurveText(
            "注意：该经纬度与时区的太阳正午相差较多，可能不是同一个地点；曲线仍按你填写的位置生成。",
            "Note: solar noon for this location and zone is far from local noon, so they probably describe different places; the curve still follows the coordinates you entered.");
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
    /// A resolver that picks the reported code closest to a requested Kelvin temperature. Null when the
    /// monitor reports no nameable code at all, which is the builder's "color temperature unavailable"
    /// signal.
    /// </summary>
    private Func<double, uint>? CreateKelvinResolver()
    {
        var codes = ReadKelvinCodes();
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

        var kept = new List<CurveControlKind>(CurveChannels.All.Count);
        foreach (var channel in _curveChannels)
        {
            var chart = channel.Chart;
            if (!chart.HasDraft) continue;

            chart.CommitDraft();
            // Capture() after the commit returns the anchors the user just shaped, labelled manual —
            // reading it while the draft was open would have returned the pre-edit baseline instead.
            SetManualSlot(channel.Kind, chart.Capture());
            // Untick only this channel: curves are saved separately, so saving one must never change
            // what the other one follows. LoadSelection stays silent because the owner already knows.
            channel.LoadSelection(false);
            kept.Add(channel.Kind);
        }

        if (kept.Count == 0) return;

        // With no channel ticked the recipe drives nothing, so a note about its location would describe
        // curves nobody is using.
        var stillAutomatic = CurveAuto.AnySelected;
        if (!stillAutomatic) SetLocationWarning(null);

        CurveAuto.StatusText = DescribeSavedDrafts(kept, stillAutomatic);

        _ = SaveCurvesNowAsync();
        RebuildAndPublishSnapshot();
        RaiseCurveDraftStateChanged();
    }

    /// <summary>The sentence that says which channels were kept as manual curves and what follows now.</summary>
    private string DescribeSavedDrafts(List<CurveControlKind> kept, bool stillAutomatic)
    {
        var keptText = string.Join(CurveText("与", " and "), kept.Select(CurveChannelName));

        // 所有通道都保存时全部勾选都已被取消，所以这里只有一种情形：主开关还开着但没有通道选中。
        if (kept.Count == CurveChannels.All.Count)
        {
            return CurveText(
                $"{keptText}都已保存为各自的手动曲线，自动模式仍开启，但没有通道选中。",
                $"The {keptText} were each saved as their own manual curve; automatic mode is on with no channel ticked.");
        }

        var others = CurveChannels.All
            .Where(definition => kept.All(kind => kind != definition.Kind))
            .Select(definition => CurveChannelName(definition.Kind))
            .ToList();
        // 走到这里必然还有没保存的通道（否则上面那个分支已经返回），所以 others 一定非空。
        var otherText = stillAutomatic
                ? CurveText(
                    $"，{string.Join(CurveText("与", " and "), others)}仍使用自动曲线。",
                    $"; {string.Join(" and ", others)} still use their automatic curves.")
                : CurveText(
                    $"，{string.Join(CurveText("与", " and "), others)}使用手动曲线。",
                    $"; {string.Join(" and ", others)} use their manual curves.");

        return CurveText(
            $"{keptText}已保存为手动曲线{otherText}",
            $"The {keptText} were saved as their manual curves{otherText}");
    }

    /// <summary>Names a channel the way the page names it: "亮度曲线" / "the brightness curve".</summary>
    private static string CurveChannelName(CurveControlKind kind)
    {
        var definition = CurveChannels.Get(kind);
        return CurveText($"{definition.TitleZh}曲线", $"the {definition.TitleEn.ToLowerInvariant()} curve");
    }

    /// <summary>
    /// Restores every draft to its baseline and keeps the automatic mode. Reached from
    /// <see cref="CancelCurveDraftCommand"/> and from each chart's Esc gesture.
    /// </summary>
    internal void CancelCurveDraft()
    {
        if (!HasCurveDraft) return;

        foreach (var channel in _curveChannels) channel.Chart.CancelDraft();
        CurveAuto.StatusText = CurveAuto.IsEnabled
            ? CurveText(
                "已放弃未保存的修改，仍使用自动曲线。",
                "Discarded the unsaved edits; the automatic curves are still in use.")
            : CurveText(
                "已放弃未保存的修改。",
                "Discarded the unsaved edits.");

        _ = SaveCurvesNowAsync();
        RebuildAndPublishSnapshot();
        RaiseCurveDraftStateChanged();
    }

    /// <summary>Short description of the generated profile, shown under the recipe editor.</summary>
    private string BuildCurveAutoSummary(SolarDay solar, CurveAutoSettings recipe)
    {
        string Describe(double? minutes) => minutes is { } value
            ? CurveEvaluator.FormatClock(value)
            : "--:--";

        var daylight = solar.State switch
        {
            SolarDayState.PolarDay => CurveText("极昼", "polar day"),
            SolarDayState.PolarNight => CurveText("极夜", "polar night"),
            _ => CurveText(
                $"日出 {Describe(solar.SunriseMinutes)}，日落 {Describe(solar.SunsetMinutes)}。",
                $"Sunrise {Describe(solar.SunriseMinutes)}, sunset {Describe(solar.SunsetMinutes)}.")
        };

        // 每个通道一行：白天/夜间两个值与单位都来自描述表，加通道不用改这里。
        var separator = CurveText("；", "; ");
        var values = string.Join(separator, CurveChannels.All.Select(definition =>
        {
            var title = definition.TitleZh;
            var english = definition.TitleEn.ToLowerInvariant();
            var day = FormatAutoNumber(definition.DayValue(recipe));
            var night = FormatAutoNumber(definition.NightValue(recipe));
            return CurveText(
                $"白天{title} {day}{definition.RecipeUnit}，夜间{title} {night}{definition.RecipeUnit}",
                $"day {english} {day}{definition.RecipeUnit}, night {english} {night}{definition.RecipeUnit}");
        }));

        return CurveText(
            $"{solar.Date:yyyy-MM-dd} {daylight}{values}。",
            $"{solar.Date:yyyy-MM-dd} {daylight}{values}.");
    }

    private string DescribeAppliedCurves(List<CurveControlKind> applied)
    {
        // 顺序固定为页面顺序，所以同一次生成的两条曲线描述每次都一样。
        var names = CurveChannels.All
            .Where(definition => applied.Contains(definition.Kind))
            .Select(definition => CurveChannelName(definition.Kind))
            .ToList();

        return string.Join(CurveText("与", " and "), names);
    }

    /// <summary>Why no curve could be built, or null when the display simply offers nothing writable.</summary>
    private string? DescribeAutoGenerationProblems()
    {
        var problems = new List<string>();

        foreach (var definition in CurveChannels.All)
        {
            var title = definition.TitleZh;
            var english = definition.TitleEn.ToLowerInvariant();

            if (!Channel(definition.Kind).Chart.IsSupported)
            {
                problems.Add(CurveText($"当前显示器不支持{title}曲线", $"this display has no writable {english} curve"));
                continue;
            }

            // 需要解析器的通道（色温）在档位无法换算成开尔文时同样算不可用。
            if (definition.RequiresDeviceResolver && ReadKelvinCodes().Count == 0)
            {
                problems.Add(CurveText(
                    $"显示器上报的{title}档位无法换算为开尔文，无法生成{title}曲线",
                    $"none of the reported {english} presets can be mapped to Kelvin"));
            }
        }

        return problems.Count == 0 ? null : string.Join(CurveText("；", "; "), problems) + "。";
    }

    private static string FormatAutoNumber(double value) =>
        Math.Round(value, 2, MidpointRounding.AwayFromZero).ToString("0.##", CultureInfo.InvariantCulture);
}
