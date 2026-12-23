using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using MonitorControl.App.Diagnostics;
using MonitorControl.Core.Models;
using MonitorControl.Core.Services;

namespace MonitorControl.App.ViewModels;

public sealed partial class ControlViewModel
{
    // Color Management page state model (unidirectional, following the settings/profiles pages —
    // see docs/color-page-unidirectional-data-flow.md):
    // stored truth is _displayColorProfilesSnapshot + _selectedDisplayColorProfile, the RGB draft
    // triple, the applied mirror (_applied* + _hasKnownAppliedRgbGains), the pipeline capability
    // booleans and the four status strings. Everything else the
    // page shows — Can* gates, labels, IsRgbAdjustmentPending — is derived and is notified only
    // from NotifyColorManagementDerivedState. RefreshColorManagementPageState is the single
    // rebuild entry point; it rebuilds the visible collection from the snapshot and restores the
    // selection, and it never writes status fields or the RGB draft.
    // Public setters are user intent only: slider writes mark the draft dirty and schedule the
    // preview; internal code writes through the *Core setters (no preview, no persistence).
    // The preview debounce CTS / previewed display name are ephemeral effects, not page state:
    // the refresh never schedules or cancels them — only the explicit schedule/restore points do.
    // Every async flow captures (monitor id, display name, generation) and rechecks after each
    // await; a stale completion logs display.icc.stale.* and leaves state untouched.
    private const string DefaultColorProfileStatus = "选择显示器以读取关联的 ICC 配置文件。";
    private const string DefaultColorProfileInspectionStatus = "选择配置文件后，可查看 ICC 文件头和校准标签摘要。";
    private const string DefaultColorPipelineStatus = "色彩管线能力尚未读取。";
    private const string DefaultRgbGainStatus = "当前活动 profile 的 RGB 校准状态尚未读取。";

    private IReadOnlyList<DisplayColorProfile> _displayColorProfilesSnapshot = [];
    private DisplayColorProfile? _selectedDisplayColorProfile;
    // Manual derivation-base picker: the candidate snapshot is published by the same load
    // that publishes the profile snapshot; the selection is session state cleared on monitor
    // switch and restored by path across rebuilds. Null selection means "no manual apply yet"
    // (the Apply RGB command stays disabled on the color page until a base is picked);
    // preset/automation RGB applies never consult this and keep the platform's own selection.
    private IReadOnlyList<DisplayColorProfile> _rgbBaseCandidatesSnapshot = [];
    private DisplayColorProfile? _selectedRgbBaseProfile;
    private string _displayColorProfileStatus = DefaultColorProfileStatus;
    private string _displayColorProfileInspectionStatus = DefaultColorProfileInspectionStatus;
    private string _displayColorPipelineStatus = DefaultColorPipelineStatus;
    private int _redRgbGainPercent = 100;
    private int _greenRgbGainPercent = 100;
    private int _blueRgbGainPercent = 100;
    private int _appliedRedRgbGainPercent = 100;
    private int _appliedGreenRgbGainPercent = 100;
    private int _appliedBlueRgbGainPercent = 100;
    private bool _hasKnownAppliedRgbGains;
    // True once the user has dragged a slider on this monitor. While dirty, a rebuild and an
    // inspection adoption must not overwrite the draft (the draft exception, like AutoDim).
    private bool _isRgbGainDraftDirty;
    private CancellationTokenSource? _rgbPreviewDebounce;
    private string? _rgbPreviewDisplayName;
    private bool _supportsVcgtAdjustment;
    private bool _calibrationLoaderEnabled;
    private string _rgbGainStatus = DefaultRgbGainStatus;
    // While the color page state is rebuilt, bound pickers push write-backs (selection changes
    // from collection swaps) into the intent setter; those must be ignored so a rebuild can never
    // re-inspect or otherwise act as a side effect. Same-thread re-entry is handled by the flag;
    // cross-thread intents queue on the gate (rebuilds are synchronous and never await).
    private bool _suppressColorPageWriteBack;
    private readonly object _colorPageRefreshGate = new();
    // Bumped at the start of every rebuild (under the gate). The selection intent setter captures
    // it before queueing on the gate; if a rebuild ran while it queued and it carries the value
    // that rebuild installed, it is a marshalled binding write-back, not a user intent.
    private long _colorRefreshEpoch;
    // Async-completion guards: bumped whenever the inputs a flow captured stop being current
    // (monitor switch, new load, new inspection). Replaces the old unchecked awaits in Load.
    private long _colorLoadGeneration;
    private long _colorInspectGeneration;
    // Selection the last refresh installed (by path), stamped under the gate at install time.
    // A setter call queued before that refresh but entered after it carries a stale value;
    // comparing against this stamp (not just the live selection field) identifies it.
    private string? _colorInstalledSelectionPath;
    // A user selection made while a load is in flight: the load's captured generation plus the
    // picked path. The load's final refresh preserves the pick instead of forcing the active
    // profile over it (the pre-refactor load assignment discarded such picks).
    private long _colorSelectionIntentLoadGeneration = -1;
    private string? _colorSelectionIntentPath;

    /// <summary>The profiles of the selected monitor, rebuilt from the snapshot by every refresh.</summary>
    public ObservableCollection<DisplayColorProfile> DisplayColorProfiles { get; } = [];

    /// <summary>List rows (name + per-row Apply/Delete) rebuilt from the same snapshot by every
    /// refresh; the list's SelectedValuePath resolves a row back to its <see cref="DisplayColorProfileRowViewModel.Profile"/>.</summary>
    public ObservableCollection<DisplayColorProfileRowViewModel> DisplayColorProfileRows { get; } = [];

    /// <summary>
    /// User intent: inspect the picked profile. Internal code never assigns this setter — it
    /// writes through <see cref="SetSelectedDisplayColorProfileCore"/> plus an explicit
    /// inspection kickoff, so programmatic adoption can never schedule a preview or an
    /// inspection as a setter side effect.
    /// </summary>
    public DisplayColorProfile? SelectedDisplayColorProfile
    {
        get => _selectedDisplayColorProfile;
        set
        {
            // Null is never a user intent here (mirrors the settings pickers): collection swaps
            // push null write-backs, and a marshalled one can land AFTER a refresh restored a
            // selection — epoch/suppression alone cannot tell it from a genuine clear. Internal
            // clearing goes through SetSelectedDisplayColorProfileCore.
            if (value is null) return;
            var epochAtEntry = Volatile.Read(ref _colorRefreshEpoch);
            lock (_colorPageRefreshGate)
            {
                if (_suppressColorPageWriteBack) return;
                // Queued while a rebuild ran and carrying the value that rebuild installed:
                // a marshalled write-back, not a user intent.
                if (epochAtEntry != Volatile.Read(ref _colorRefreshEpoch) &&
                    string.Equals(value.Path, _colorInstalledSelectionPath, StringComparison.OrdinalIgnoreCase)) return;
                if (Equals(value, _selectedDisplayColorProfile)) return;
                // 选择器只能选出当前列表内的项；不在可见集合内的值必是跨重建/换屏的
                // 编组写回（其 epoch 可能已等于当前 epoch，epoch 守卫看不见它）。
                if (!DisplayColorProfiles.Any(profile =>
                        string.Equals(profile.Path, value.Path, StringComparison.OrdinalIgnoreCase))) return;
                _colorSelectionIntentLoadGeneration = Volatile.Read(ref _colorLoadGeneration);
                _colorSelectionIntentPath = value.Path;
                SetSelectedDisplayColorProfileCore(value);
                Interlocked.Increment(ref _colorInspectGeneration);
                _ = InspectSelectedDisplayColorProfileAsync(value);
                RefreshColorManagementPageState();
            }
        }
    }

    /// <summary>Internal write path for selection: backing field only; derived state is rebuilt by the refresh.</summary>
    private void SetSelectedDisplayColorProfileCore(DisplayColorProfile? value) =>
        SetField(ref _selectedDisplayColorProfile, value, nameof(SelectedDisplayColorProfile));

    /// <summary>The list's selected row, derived from <see cref="SelectedDisplayColorProfile"/>
    /// by path (Avalonia's ListBox has no SelectedValuePath). Setting it routes through the
    /// profile intent setter above, so write-back suppression and inspection kickoff are shared.</summary>
    public DisplayColorProfileRowViewModel? SelectedDisplayColorProfileRow
    {
        get => _selectedDisplayColorProfile is { } selected
            ? DisplayColorProfileRows.FirstOrDefault(row => string.Equals(row.Profile.Path, selected.Path, StringComparison.OrdinalIgnoreCase))
            : null;
        set
        {
            if (value is not null) SelectedDisplayColorProfile = value.Profile;
        }
    }

    /// <summary>Base-candidate profiles of the selected monitor, rebuilt from the snapshot by every refresh.</summary>
    public ObservableCollection<DisplayColorProfile> RgbBaseProfiles { get; } = [];

    /// <summary>
    /// User intent: pin the derivation base for the next manual RGB generation to the picked
    /// candidate. Same write-back guards as the profile picker (the base picker has no
    /// "clear" intent — null never comes from the user, internal clearing uses the Core setter).
    /// Picking a base has no other side effect: preview and inspection are untouched.
    /// </summary>
    public DisplayColorProfile? SelectedRgbBaseProfile
    {
        get => _selectedRgbBaseProfile;
        set
        {
            if (value is null) return;
            var epochAtEntry = Volatile.Read(ref _colorRefreshEpoch);
            lock (_colorPageRefreshGate)
            {
                if (_suppressColorPageWriteBack) return;
                if (epochAtEntry != Volatile.Read(ref _colorRefreshEpoch) &&
                    string.Equals(value.Path, _selectedRgbBaseProfile?.Path, StringComparison.OrdinalIgnoreCase)) return;
                if (Equals(value, _selectedRgbBaseProfile)) return;
                if (!RgbBaseProfiles.Any(profile =>
                        string.Equals(profile.Path, value.Path, StringComparison.OrdinalIgnoreCase))) return;
                SetSelectedRgbBaseProfileCore(value);
                RefreshColorManagementPageState();
            }
        }
    }

    /// <summary>Internal write path for the base selection: backing field only.</summary>
    private void SetSelectedRgbBaseProfileCore(DisplayColorProfile? value) =>
        SetField(ref _selectedRgbBaseProfile, value, nameof(SelectedRgbBaseProfile));

    public string DisplayColorProfileStatus { get => Localize(_displayColorProfileStatus); private set => SetField(ref _displayColorProfileStatus, value); }
    public string DisplayColorProfileInspectionStatus { get => Localize(_displayColorProfileInspectionStatus); private set => SetField(ref _displayColorProfileInspectionStatus, value); }
    public string DisplayColorPipelineStatus { get => Localize(_displayColorPipelineStatus); private set => SetField(ref _displayColorPipelineStatus, value); }

    /// <summary>User intent (draft editor): mark dirty, notify derived state, schedule the debounced preview.</summary>
    public int RedRgbGainPercent
    {
        get => _redRgbGainPercent;
        set
        {
            if (!SetField(ref _redRgbGainPercent, value)) return;
            _isRgbGainDraftDirty = true;
            NotifyColorManagementDerivedState();
            ScheduleRgbPreview();
        }
    }

    /// <summary>User intent (draft editor): mark dirty, notify derived state, schedule the debounced preview.</summary>
    public int GreenRgbGainPercent
    {
        get => _greenRgbGainPercent;
        set
        {
            if (!SetField(ref _greenRgbGainPercent, value)) return;
            _isRgbGainDraftDirty = true;
            NotifyColorManagementDerivedState();
            ScheduleRgbPreview();
        }
    }

    /// <summary>User intent (draft editor): mark dirty, notify derived state, schedule the debounced preview.</summary>
    public int BlueRgbGainPercent
    {
        get => _blueRgbGainPercent;
        set
        {
            if (!SetField(ref _blueRgbGainPercent, value)) return;
            _isRgbGainDraftDirty = true;
            NotifyColorManagementDerivedState();
            ScheduleRgbPreview();
        }
    }

    /// <summary>Internal write path for the draft: backing fields only — never schedules a preview, never marks dirty.</summary>
    private void SetRgbGainDraftCore(RgbGainAdjustment gains)
    {
        SetField(ref _redRgbGainPercent, gains.RedPercent, nameof(RedRgbGainPercent));
        SetField(ref _greenRgbGainPercent, gains.GreenPercent, nameof(GreenRgbGainPercent));
        SetField(ref _blueRgbGainPercent, gains.BluePercent, nameof(BlueRgbGainPercent));
    }

    /// <summary>Internal write path for the applied mirror: backing fields only; callers notify.</summary>
    private void SetAppliedRgbGainsCore(RgbGainAdjustment gains, bool known)
    {
        _appliedRedRgbGainPercent = gains.RedPercent;
        _appliedGreenRgbGainPercent = gains.GreenPercent;
        _appliedBlueRgbGainPercent = gains.BluePercent;
        _hasKnownAppliedRgbGains = known;
    }

    private void SetKnownAppliedRgbGainsCore(bool known) => _hasKnownAppliedRgbGains = known;

    /// <summary>The last known applied RGB gains, or null when the active profile's gains are unknown.</summary>
    private RgbGainAdjustment? GetKnownAppliedRgbGains() => _hasKnownAppliedRgbGains
        ? new RgbGainAdjustment(_appliedRedRgbGainPercent, _appliedGreenRgbGainPercent, _appliedBlueRgbGainPercent)
        : null;

    public string RedRgbGainLabel => $"{Localize("红色")} {RedRgbGainPercent}%";
    public string GreenRgbGainLabel => $"{Localize("绿色")} {GreenRgbGainPercent}%";
    public string BlueRgbGainLabel => $"{Localize("蓝色")} {BlueRgbGainPercent}%";
    public string RgbGainStatus { get => Localize(_rgbGainStatus); private set => SetField(ref _rgbGainStatus, value); }
    public bool IsRgbAdjustmentPending => !_hasKnownAppliedRgbGains || RedRgbGainPercent != _appliedRedRgbGainPercent || GreenRgbGainPercent != _appliedGreenRgbGainPercent || BlueRgbGainPercent != _appliedBlueRgbGainPercent;
    public string RgbGainPendingStatus => Localize(!_hasKnownAppliedRgbGains ? "当前活动配置的 RGB 参数未知；应用后会保存本应用的参数。" : IsRgbAdjustmentPending ? "参数有更改，尚未应用。" : "参数与当前应用的 RGB 配置一致。");
    public bool HasPendingRgbPreview => _rgbPreviewDisplayName is not null;

    public ICommand ApplyRgbAdjustmentCommand { get; }
    public ICommand ResetRgbAdjustmentCommand { get; }
    public bool IsDisplayColorProfileSupported => _displayColorProfileService?.IsSupported == true;
    /// <summary>Derived enablement for the RGB sliders: a monitor must be selected (and support reported).</summary>
    public bool CanEditRgbAdjustment => IsDisplayColorProfileSupported && SelectedMonitor is not null;
    /// <summary>Derived enablement for the profile picker: a monitor must be selected (and support reported).</summary>
    public bool CanSelectDisplayColorProfile => IsDisplayColorProfileSupported && SelectedMonitor is not null;
    /// <summary>Derived enablement for the base picker: a monitor must be selected (and support reported) and at least one candidate must exist.</summary>
    public bool CanSelectRgbBaseProfile => IsDisplayColorProfileSupported && SelectedMonitor is not null && _rgbBaseCandidatesSnapshot.Count > 0;
    /// <summary>Whether the user has pinned a derivation base for the next manual RGB generation.</summary>
    public bool HasSelectedRgbBaseProfile => _selectedRgbBaseProfile is not null;
    public ICommand RefreshDisplayColorProfilesCommand { get; }
    public ICommand ApplyDisplayColorProfileCommand { get; }
    public ICommand ImportDisplayColorProfileCommand { get; }
    public ICommand DeleteGeneratedRgbProfileCommand { get; }
    public bool CanDeleteSelectedGeneratedRgbProfile => SelectedDisplayColorProfile is { } selected && CanDeleteGeneratedProfile(selected);

    /// <summary>Per-profile delete eligibility: any non-default profile in this monitor's own
    /// folder is deletable — freeOSD-generated (mcRG) and plain imported ICC files alike.
    /// Ownership/association guards run at delete time in the platform service.</summary>
    private bool CanDeleteGeneratedProfile(DisplayColorProfile profile) => _displayColorProfileService?.IsSupported == true &&
        SelectedMonitor is { } monitor && !profile.IsDefault;
    public Func<string, Task<string?>>? PromptRgbProfileFileNameAsync { get; set; }
    public Func<string, Task<bool>>? ConfirmGeneratedRgbProfileDeletionAsync { get; set; }
    public Func<Task<string?>>? PickDisplayColorProfileFileAsync { get; set; }

    /// <summary>
    /// The single rebuild entry point for the color page: rebuilds the visible profile list from
    /// the snapshot, restores the selection by path, then raises every derived notification. All
    /// flows (load, selection intent, apply/import/restore/delete completion, monitor switch)
    /// funnel through here; it never writes status fields, the RGB draft, or the applied mirror —
    /// flows write those, then refresh. The preview effect is never scheduled or cancelled here.
    /// </summary>
    internal void RefreshColorManagementPageState(DisplayColorProfile? desiredSelection = null)
    {
        lock (_colorPageRefreshGate)
        {
            Interlocked.Increment(ref _colorRefreshEpoch);
            var wasSuppressed = _suppressColorPageWriteBack;
            _suppressColorPageWriteBack = true;
            try
            {
                var desired = desiredSelection ?? _selectedDisplayColorProfile;
                DisplayColorProfiles.Clear();
                foreach (var profile in _displayColorProfilesSnapshot)
                    DisplayColorProfiles.Add(profile);
                // Collection notification first: the picker must swap to the rebuilt list before
                // it receives a selection restored from that list, or the selection is dropped.
                OnPropertyChanged(nameof(DisplayColorProfiles));

                var restored = desired is null
                    ? null
                    : _displayColorProfilesSnapshot.FirstOrDefault(profile =>
                        string.Equals(profile.Path, desired.Path, StringComparison.OrdinalIgnoreCase));
                SetSelectedDisplayColorProfileCore(restored);
                _colorInstalledSelectionPath = restored?.Path;

                // Base picker rebuild: same collection-then-selection order. The selection is
                // restored by path from the candidate snapshot; a pick whose file vanished
                // from the candidate list (monitor-scoped lists are rebuilt per load) clears.
                RgbBaseProfiles.Clear();
                foreach (var candidate in _rgbBaseCandidatesSnapshot)
                    RgbBaseProfiles.Add(candidate);
                OnPropertyChanged(nameof(RgbBaseProfiles));
                var restoredBase = _selectedRgbBaseProfile is null
                    ? null
                    : _rgbBaseCandidatesSnapshot.FirstOrDefault(profile =>
                        string.Equals(profile.Path, _selectedRgbBaseProfile.Path, StringComparison.OrdinalIgnoreCase));
                SetSelectedRgbBaseProfileCore(restoredBase);

                // List rows: rebuilt from the same snapshot every refresh so each row's
                // Apply/Delete enablement reflects current monitor/default/ownership state.
                DisplayColorProfileRows.Clear();
                var canApplyRow = _displayColorProfileService?.IsSupported == true && SelectedMonitor is not null;
                foreach (var profile in _displayColorProfilesSnapshot)
                {
                    DisplayColorProfileRows.Add(new DisplayColorProfileRowViewModel(
                        profile, ApplyDisplayColorProfileCommand, DeleteGeneratedRgbProfileCommand,
                        canApplyRow, CanDeleteGeneratedProfile(profile)));
                }
                OnPropertyChanged(nameof(DisplayColorProfileRows));

                NotifyColorManagementDerivedState();
            }
            catch (Exception exception)
            {
                // A sync rebuild inside an intent setter must never propagate into the caller
                // (it could block unrelated loads); isolate, log, and keep the stored truth.
                DiagnosticLog.Write("ERROR", "color.page.refresh.failed", $"error={exception}");
            }
            finally
            {
                _suppressColorPageWriteBack = wasSuppressed;
            }
        }
    }

    /// <summary>Raises every derived color-page flag and command state; the only place they originate.</summary>
    private void NotifyColorManagementDerivedState()
    {
        // Unconditional re-reads: several flows restore the same stored value after a failure
        // (no SetField change, no notification), yet bound controls must be told to re-read.
        OnPropertyChanged(nameof(SelectedDisplayColorProfile));
        OnPropertyChanged(nameof(SelectedDisplayColorProfileRow));
        OnPropertyChanged(nameof(SelectedRgbBaseProfile));
        OnPropertyChanged(nameof(DisplayColorProfileStatus));
        OnPropertyChanged(nameof(DisplayColorProfileInspectionStatus));
        OnPropertyChanged(nameof(DisplayColorPipelineStatus));
        OnPropertyChanged(nameof(RgbGainStatus));
        OnPropertyChanged(nameof(RedRgbGainLabel));
        OnPropertyChanged(nameof(GreenRgbGainLabel));
        OnPropertyChanged(nameof(BlueRgbGainLabel));
        OnPropertyChanged(nameof(IsRgbAdjustmentPending));
        OnPropertyChanged(nameof(RgbGainPendingStatus));
        OnPropertyChanged(nameof(IsDisplayColorProfileSupported));
        OnPropertyChanged(nameof(CanEditRgbAdjustment));
        OnPropertyChanged(nameof(CanSelectDisplayColorProfile));
        OnPropertyChanged(nameof(CanSelectRgbBaseProfile));
        OnPropertyChanged(nameof(HasSelectedRgbBaseProfile));
        OnPropertyChanged(nameof(CanDeleteSelectedGeneratedRgbProfile));
        OnPropertyChanged(nameof(HasPendingRgbPreview));
        if (RefreshDisplayColorProfilesCommand is AsyncCommand refresh) refresh.RaiseCanExecuteChanged();
        if (ApplyDisplayColorProfileCommand is AsyncCommand apply) apply.RaiseCanExecuteChanged();
        if (ImportDisplayColorProfileCommand is AsyncCommand import) import.RaiseCanExecuteChanged();
        if (DeleteGeneratedRgbProfileCommand is AsyncCommand delete) delete.RaiseCanExecuteChanged();
        if (ApplyRgbAdjustmentCommand is AsyncCommand applyRgb) applyRgb.RaiseCanExecuteChanged();
    }

    /// <summary>
    /// Clears every piece of color-page state for a monitor switch. Called by the
    /// SelectedMonitor setter (display-name change only) before the new monitor's load starts;
    /// the caller then runs <see cref="RefreshColorManagementPageState"/> so the page never shows
    /// the previous monitor's profiles, draft, capabilities or statuses under the new name.
    /// Also bumps both async generations so any in-flight load/inspection completion is stale.
    /// </summary>
    private void ResetColorManagementStateForMonitor()
    {
        Interlocked.Increment(ref _colorLoadGeneration);
        Interlocked.Increment(ref _colorInspectGeneration);
        _displayColorProfilesSnapshot = [];
        SetSelectedDisplayColorProfileCore(null);
        _rgbBaseCandidatesSnapshot = [];
        SetSelectedRgbBaseProfileCore(null);
        SetRgbGainDraftCore(RgbGainAdjustment.Neutral);
        SetAppliedRgbGainsCore(RgbGainAdjustment.Neutral, known: false);
        _supportsVcgtAdjustment = false;
        _calibrationLoaderEnabled = false;
        _isRgbGainDraftDirty = false;
        _displayColorProfileStatus = DefaultColorProfileStatus;
        _displayColorProfileInspectionStatus = DefaultColorProfileInspectionStatus;
        _displayColorPipelineStatus = DefaultColorPipelineStatus;
        _rgbGainStatus = DefaultRgbGainStatus;
        _colorInstalledSelectionPath = null;
        // 意图对与 setter 同在 gate 下写、Load 同在 gate 下读，禁止无锁撕裂写。
        lock (_colorPageRefreshGate)
        {
            _colorSelectionIntentLoadGeneration = -1;
            _colorSelectionIntentPath = null;
        }
    }

    /// <summary>True when a completion captured for (generation, monitor, display) is still the live one.</summary>
    private bool IsColorLoadCurrent(long generation, MonitorId monitorId, string displayName) =>
        generation == Volatile.Read(ref _colorLoadGeneration) &&
        SelectedMonitor?.Id == monitorId &&
        string.Equals(GetSelectedDisplayName(SelectedMonitor), displayName, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the selected monitor is still the one an operation flow started on.</summary>
    private bool IsSameMonitorCurrent(MonitorId monitorId, string displayName) =>
        SelectedMonitor?.Id == monitorId &&
        string.Equals(GetSelectedDisplayName(SelectedMonitor), displayName, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when an inspection completion still belongs to the live selection on the same monitor.</summary>
    private bool IsColorInspectionCurrent(long generation, MonitorId? monitorId, string? displayName, string profilePath) =>
        generation == Volatile.Read(ref _colorInspectGeneration) &&
        SelectedMonitor?.Id == monitorId &&
        string.Equals(GetSelectedDisplayName(SelectedMonitor), displayName, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(SelectedDisplayColorProfile?.Path, profilePath, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Adopts gains a preset apply just wrote to the selected monitor: applied mirror and draft
    /// move together through the Core setters (no dirty flag, no preview scheduling — the caller
    /// schedules the one preview explicitly, preserving the pre-refactor observable timing).
    /// </summary>
    private void AdoptAppliedRgbGains(RgbGainAdjustment gains)
    {
        SetAppliedRgbGainsCore(gains, known: true);
        SetRgbGainDraftCore(gains);
        _isRgbGainDraftDirty = false;
        RgbGainStatus = $"已通过预设应用 RGB 校准：R {gains.RedPercent}% / G {gains.GreenPercent}% / B {gains.BluePercent}%。";
        NotifyColorManagementDerivedState();
    }
}
