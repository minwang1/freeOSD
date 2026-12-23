using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using Avalonia.Media;
using MonitorControl.App.Diagnostics;
using MonitorControl.App.Localization;
using MonitorControl.App.Services;

namespace MonitorControl.App.ViewModels;

public sealed partial class ControlViewModel
{
    // Settings page state model (unidirectional, following the profiles page):
    // stored truth is _appearanceSettings, _loginStartupEnabled (ControlViewModel.LoginStartup.cs),
    // _autoDimSettings (ControlViewModel.AutoDim.cs) and the two status fields. Everything else the
    // page shows — picker selections and option labels, AutoDimEnabled/status/Has* flags and command
    // states, login-startup gates — is derived in RefreshSettingsPageState, the single rebuild entry
    // point. Public setters are user intent only; internal code writes through the Core setters under
    // the write-back guard, and persistence happens only on intent paths (named save points).
    // The AutoDim editors (_autoDimDimPercent / _autoDimIdleTimeoutSecondsText) are the draft
    // exception: while dirty they ARE the edit surface and the rebuild must not overwrite them.
    private readonly IAppearanceSettingsStore? _appearanceStore;
    private readonly IAppearanceSettingsApplier? _appearanceApplier;
    private AppearanceSettings _appearanceSettings = new(AppearanceMode.System, AccentColor.SoftBlue, UiLanguage.Chinese);
    private IReadOnlyList<AppearanceOption> _appearanceOptions = [];
    private IReadOnlyList<AccentColorOption> _accentOptions = [];
    private IReadOnlyList<LanguageOption> _languageOptions = [];
    private AppearanceOption? _selectedAppearanceOption;
    private AccentColorOption? _selectedAccentOption;
    private LanguageOption? _selectedLanguageOption;
    private UiLanguage _appearanceOptionsLanguage;
    // While the settings page state is rebuilt, bound pickers push write-backs (selection changes
    // from ItemsSource swaps) into the intent setters below; those must be ignored so a rebuild can
    // never persist or re-apply as a side effect. Same-thread re-entry is handled by the flag;
    // cross-thread intents queue on the gate (rebuilds are synchronous and never await).
    private bool _suppressSettingsPageWriteBack;
    private readonly object _settingsPageRefreshGate = new();
    // Bumped at the start of every rebuild (under the gate). An intent setter captures it before
    // queueing on the gate; if a rebuild ran while it queued and it carries the value that
    // rebuild installed, it is a marshalled binding write-back, not a user intent, and is
    // swallowed — even when the stored-but-unapplied retry would otherwise let it through.
    private long _settingsRefreshEpoch;
    // Language whose localization fan-out last completed; a same-language re-pick retries an
    // incomplete fan-out instead of no-oping on value equality.
    private UiLanguage _settingsLocalizationLanguage;

    /// <summary>
    /// Raised once after a language intent fully applied (pack switch, fan-out, refresh). The
    /// window cycles the input-source picker on this signal only — never on the unconditional
    /// SelectedLanguageOption re-read that every refresh raises.
    /// </summary>
    internal event EventHandler? SettingsLanguageChanged;

    /// <summary>Whether the stored theme pair is the currently applied one (false after a failed startup/intent apply).</summary>
    internal bool StoredAppearanceIsApplied =>
        _appearanceApplier?.IsAppearanceApplied(_appearanceSettings.Mode, _appearanceSettings.Accent) ?? true;

    /// <summary>Appearance-mode picker entries; labels follow the current language.</summary>
    public IReadOnlyList<AppearanceOption> AppearanceOptions => _appearanceOptions;

    /// <summary>Accent-color picker entries; labels follow the current language.</summary>
    public IReadOnlyList<AccentColorOption> AccentOptions => _accentOptions;

    /// <summary>Language picker entries; labels are the packs' native display names.</summary>
    public IReadOnlyList<LanguageOption> LanguageOptions => _languageOptions;

    /// <summary>User intent: apply the theme first — a failed apply adopts and persists nothing.</summary>
    public AppearanceOption? SelectedAppearanceOption
    {
        get => _selectedAppearanceOption;
        set
        {
            if (value is null) return;
            var epochAtEntry = Volatile.Read(ref _settingsRefreshEpoch);
            lock (_settingsPageRefreshGate)
            {
                // Re-checked under the gate: a write-back that raced a concurrent rebuild must
                // not slip through as a phantom intent once the rebuild releases the gate.
                if (_suppressSettingsPageWriteBack) return;
                // Queued while a rebuild ran and carrying the value that rebuild installed:
                // a marshalled write-back, not a user intent (genuine re-picks capture the
                // then-current epoch and pass through to the retry logic below).
                if (epochAtEntry != Volatile.Read(ref _settingsRefreshEpoch) &&
                    value.Mode == _appearanceSettings.Mode)
                    return;
                if (_appearanceApplier is null)
                {
                    // No executor composed: adopting would persist a value nothing applies.
                    DiagnosticLog.Write("WARN", "appearance.applier.unavailable", $"mode={value.Mode}");
                    RefreshSettingsPageState();
                    return;
                }

                // No-op only when the stored value is also the applied one; a stored-but-never-
                // applied value (failed startup apply) stays retryable by re-picking it.
                if (value.Mode == _appearanceSettings.Mode &&
                    _appearanceApplier.IsAppearanceApplied(value.Mode, _appearanceSettings.Accent))
                    return;
                try
                {
                    _appearanceApplier.ApplyAppearance(value.Mode, _appearanceSettings.Accent);
                }
                catch (Exception exception)
                {
                    DiagnosticLog.Write("ERROR", "appearance.theme.apply.failed",
                        $"mode={value.Mode}; accent={_appearanceSettings.Accent}; error={exception}");
                    RefreshSettingsPageState();
                    return;
                }

                _appearanceSettings = _appearanceSettings with { Mode = value.Mode };
                SaveAppearanceSettings();
                RefreshSettingsPageState();
            }
        }
    }

    /// <summary>User intent: apply the theme first — a failed apply adopts and persists nothing.</summary>
    public AccentColorOption? SelectedAccentOption
    {
        get => _selectedAccentOption;
        set
        {
            if (value is null) return;
            var epochAtEntry = Volatile.Read(ref _settingsRefreshEpoch);
            lock (_settingsPageRefreshGate)
            {
                if (_suppressSettingsPageWriteBack) return;
                if (epochAtEntry != Volatile.Read(ref _settingsRefreshEpoch) &&
                    value.Color == _appearanceSettings.Accent)
                    return;
                if (_appearanceApplier is null)
                {
                    DiagnosticLog.Write("WARN", "appearance.applier.unavailable", $"accent={value.Color}");
                    RefreshSettingsPageState();
                    return;
                }

                if (value.Color == _appearanceSettings.Accent &&
                    _appearanceApplier.IsAppearanceApplied(_appearanceSettings.Mode, value.Color))
                    return;
                try
                {
                    _appearanceApplier.ApplyAppearance(_appearanceSettings.Mode, value.Color);
                }
                catch (Exception exception)
                {
                    DiagnosticLog.Write("ERROR", "appearance.theme.apply.failed",
                        $"mode={_appearanceSettings.Mode}; accent={value.Color}; error={exception}");
                    RefreshSettingsPageState();
                    return;
                }

                _appearanceSettings = _appearanceSettings with { Accent = value.Color };
                SaveAppearanceSettings();
                RefreshSettingsPageState();
            }
        }
    }

    /// <summary>
    /// User intent: switch the language pack (and tray texts) through the applier, then adopt,
    /// persist and rebuild the derived picker selections under the new labels. Switching language
    /// also re-notifies every view-model string, as the old window-side refresh did.
    /// </summary>
    public LanguageOption? SelectedLanguageOption
    {
        get => _selectedLanguageOption;
        set
        {
            if (value is null) return;
            lock (_settingsPageRefreshGate)
            {
                if (_suppressSettingsPageWriteBack) return;
                if (_appearanceApplier is null)
                {
                    DiagnosticLog.Write("WARN", "appearance.applier.unavailable", $"language={value.Language}");
                    RefreshSettingsPageState();
                    return;
                }

                if (value.Language == _appearanceSettings.Language)
                {
                    // Same-language re-pick retries an incomplete localization fan-out instead
                    // of no-oping on value equality (the window's cycle signal is not re-sent:
                    // the fan-out alone is the retry contract here).
                    if (_settingsLocalizationLanguage != value.Language &&
                        NotifySettingsLocalizationChanged())
                    {
                        _settingsLocalizationLanguage = value.Language;
                    }
                    return;
                }

                var previousLanguage = _appearanceSettings.Language;
                try
                {
                    _appearanceApplier.ApplyLanguage(value.Language);
                }
                catch (Exception exception)
                {
                    DiagnosticLog.Write("ERROR", "appearance.language.apply.failed",
                        $"language={value.Language}; error={exception}");
                    // The applier may have switched the pack (and tray) before throwing; roll
                    // back through the applier so pack and tray stay consistent with the stored
                    // (unadopted) language. The rollback itself is guarded, and the refresh
                    // runs either way so the picker always reverts.
                    try
                    {
                        _appearanceApplier.ApplyLanguage(previousLanguage);
                    }
                    catch (Exception rollbackException)
                    {
                        DiagnosticLog.Write("WARN", "appearance.language.rollback.failed",
                            $"language={previousLanguage}; error={rollbackException.Message}");
                    }
                    finally
                    {
                        RefreshSettingsPageState();
                    }
                    return;
                }

                _appearanceSettings = _appearanceSettings with { Language = value.Language };
                SaveAppearanceSettings();
                // Localize first, rebuild second: the completed fan-out is what lets the
                // window's input-source cycle (driven by SettingsLanguageChanged below) read
                // fresh labels when it repaints.
                if (NotifySettingsLocalizationChanged())
                    _settingsLocalizationLanguage = value.Language;
                RefreshSettingsPageState();
                SettingsLanguageChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    /// <summary>Internal write path for picker selection: backing field only; derived state is rebuilt by the refresh.</summary>
    private void SetSelectedAppearanceOptionCore(AppearanceOption? value) =>
        SetField(ref _selectedAppearanceOption, value, nameof(SelectedAppearanceOption));

    private void SetSelectedAccentOptionCore(AccentColorOption? value) =>
        SetField(ref _selectedAccentOption, value, nameof(SelectedAccentOption));

    private void SetSelectedLanguageOptionCore(LanguageOption? value) =>
        SetField(ref _selectedLanguageOption, value, nameof(SelectedLanguageOption));

    /// <summary>
    /// The single rebuild entry point for the settings page: rebuilds option labels after a
    /// language change, restores picker selections from the stored settings by value, mirrors the
    /// AutoDim editors when they are not dirty, then raises every derived notification. All flows
    /// (load, intent, toggle, apply, policy error adoption) funnel through here; it never writes
    /// status text fields — flows write those, then refresh.
    /// </summary>
    internal void RefreshSettingsPageState()
    {
        lock (_settingsPageRefreshGate)
        {
            Interlocked.Increment(ref _settingsRefreshEpoch);
            var wasSuppressed = _suppressSettingsPageWriteBack;
            _suppressSettingsPageWriteBack = true;
            try
            {
                if (_appearanceOptionsLanguage != _appearanceSettings.Language)
                    BuildSettingsOptions();

                // ItemsSource notifications first: the pickers must swap to the rebuilt option
                // arrays before they receive selections from those arrays, or a selection that
                // is not in the current ItemsSource is dropped to null and never restored.
                OnPropertyChanged(nameof(AppearanceOptions));
                OnPropertyChanged(nameof(AccentOptions));
                OnPropertyChanged(nameof(LanguageOptions));

                SetSelectedAppearanceOptionCore(
                    _appearanceOptions.FirstOrDefault(option => option.Mode == _appearanceSettings.Mode));
                SetSelectedAccentOptionCore(
                    _accentOptions.FirstOrDefault(option => option.Color == _appearanceSettings.Accent));
                SetSelectedLanguageOptionCore(
                    _languageOptions.FirstOrDefault(option => option.Language == _appearanceSettings.Language)
                    ?? _languageOptions.FirstOrDefault());

                // Draft exception: dirty AutoDim editors are the user's in-progress edit and are
                // never overwritten by a rebuild; explicit adoption points mirror them first.
                if (!IsAutoDimSettingsDirty)
                    MirrorAutoDimEditors();

                NotifySettingsPageDerivedState();
            }
            catch (Exception exception)
            {
                // A sync rebuild inside an intent setter must never propagate into the caller
                // (it could block unrelated loads); isolate, log, and keep the stored truth.
                DiagnosticLog.Write("ERROR", "settings.page.refresh.failed", $"error={exception}");
            }
            finally
            {
                _suppressSettingsPageWriteBack = wasSuppressed;
            }
        }
    }

    /// <summary>Raises every derived settings-page flag and command state; the only place they originate.</summary>
    private void NotifySettingsPageDerivedState()
    {
        // Options (ItemsSource) notifications deliberately live only in RefreshSettingsPageState,
        // before the core selections: re-raising them here, after selections were pushed from
        // the new arrays, would undo that ordering for pickers that clear selection on swap.
        // Unconditional re-reads, like AutoDimEnabled below: after a failed apply the selection
        // field never changed (no notification fired), yet the bound picker must be told to
        // revert its visual selection to the stored value.
        OnPropertyChanged(nameof(SelectedAppearanceOption));
        OnPropertyChanged(nameof(SelectedAccentOption));
        OnPropertyChanged(nameof(SelectedLanguageOption));
        OnPropertyChanged(nameof(AutoDimEnabled));
        OnPropertyChanged(nameof(AutoDimStatus));
        OnPropertyChanged(nameof(HasAutoDimStatus));
        OnPropertyChanged(nameof(CanToggleAutoDim));
        OnPropertyChanged(nameof(CanEditAutoDimSettings));
        OnPropertyChanged(nameof(CanApplyAutoDimSettings));
        OnPropertyChanged(nameof(IsLoginStartupSupported));
        OnPropertyChanged(nameof(LoginStartupEnabled));
        OnPropertyChanged(nameof(LoginStartupStatus));
        OnPropertyChanged(nameof(CanToggleLoginStartup));
        ToggleAutoDimCommand.RaiseCanExecuteChanged();
        ApplyAutoDimSettingsCommand.RaiseCanExecuteChanged();
        ToggleLoginStartupCommand.RaiseCanExecuteChanged();
    }

    // Test seam (Debug builds only; Release stub below keeps the shape). When true,
    // BuildSettingsOptions throws after the first array is built, before stamping the language.
#if DEBUG
    internal bool FailSettingsOptionsBuildForTests { get; set; }
#else
    internal bool FailSettingsOptionsBuildForTests { get => false; set { } }
#endif

    private void BuildSettingsOptions()
    {
        var appearanceOptions = new[]
        {
            new AppearanceOption(AppearanceMode.System, LocalizationService.Translate("Appearance.System")),
            new AppearanceOption(AppearanceMode.Light, LocalizationService.Translate("Appearance.Light")),
            new AppearanceOption(AppearanceMode.Dark, LocalizationService.Translate("Appearance.Dark"))
        };
#if DEBUG
        if (FailSettingsOptionsBuildForTests)
            throw new InvalidOperationException("simulated settings options build failure");
#endif
        // One option set per language (not per rebuild): AccentColorOption carries an IBrush and
        // recreating brushes on every refresh would break SelectedItem reference identity.
        var accentOptions = new[]
        {
            new AccentColorOption(AccentColor.SoftBlue, LocalizationService.Translate("Accent.Blue"), new SolidColorBrush(Color.FromRgb(105, 151, 190))),
            new AccentColorOption(AccentColor.SoftGreen, LocalizationService.Translate("Accent.Green"), new SolidColorBrush(Color.FromRgb(105, 157, 130))),
            new AccentColorOption(AccentColor.SoftOrange, LocalizationService.Translate("Accent.Orange"), new SolidColorBrush(Color.FromRgb(204, 139, 94))),
            new AccentColorOption(AccentColor.Charcoal, LocalizationService.Translate("Accent.Charcoal"), new SolidColorBrush(Color.FromRgb(80, 88, 96)))
        };
        var languageOptions = LanguageCatalog.All
            .Select(pack => new LanguageOption(pack.Id, pack.DisplayName))
            .ToArray();

        _appearanceOptions = appearanceOptions;
        _accentOptions = accentOptions;
        _languageOptions = languageOptions;
        // Stamped last, only after every array built: a failed build must leave the marker at
        // the old language so the next refresh retries instead of keeping stale labels forever.
        _appearanceOptionsLanguage = _appearanceSettings.Language;
    }

    /// <summary>
    /// Re-reads every localized view-model string after a language switch (moved here from the
    /// window's UpdateLocalizedOptions so the language intent is one flow). Every target is
    /// isolated: one throwing subscriber logs and is skipped, never aborting the remaining
    /// fan-out or escaping the intent setter. Returns false when any target failed, so the
    /// caller leaves the completed-language marker unset and a same-language re-pick retries.
    /// The window cycles the InputSourcePicker on <see cref="SettingsLanguageChanged"/>, raised
    /// only after this fan-out and the refresh both ran.
    /// </summary>
    private bool NotifySettingsLocalizationChanged()
    {
        var completed = true;

        void SafeNotify(string target, Action notify)
        {
            try
            {
                notify();
            }
            catch (Exception exception)
            {
                completed = false;
                DiagnosticLog.Write("WARN", "settings.localization.notify.failed",
                    $"target={target}; error={exception.Message}");
            }
        }

        SafeNotify("viewmodel", NotifyLocalizationChanged);
        foreach (var control in ContinuousControls.Concat(DiscreteControls))
        {
            SafeNotify("control", control.NotifyLocalizationChanged);
            foreach (var option in control.Options)
                SafeNotify("option", option.NotifyLocalizationChanged);
        }

        // The control page's derived flags and per-control selections are re-read through its
        // single rebuild entry, so a language switch repaints picker labels from the same
        // funnel every other flow uses (the window's selection cycle then only repaints).
        SafeNotify("control-page", RefreshControlPageState);

        // The curve page binds channel, chart and automatic-curve view models as list item data
        // contexts, so the root notification above never reaches them.
        foreach (var curve in Curves)
        {
            SafeNotify("curve", curve.NotifyLocalizationChanged);
            SafeNotify("curve-chart", curve.Chart.NotifyLocalizationChanged);
        }

        SafeNotify("curve-auto", CurveAuto.NotifyLocalizationChanged);

        // The color page's localized-on-get statuses and labels: re-notify them explicitly
        // instead of relying on the empty-name broadcast from NotifyLocalizationChanged.
        SafeNotify("color-page", NotifyColorManagementDerivedState);
        return completed;
    }

    /// <summary>Named save point for the appearance triple; a failed save is logged, the adopted value stays.</summary>
    private void SaveAppearanceSettings()
    {
        if (_appearanceStore is null) return;
        try
        {
            _appearanceStore.Save(_appearanceSettings);
        }
        catch (Exception exception)
        {
            DiagnosticLog.Write("WARN", "appearance.settings.save.failed", $"error={exception.Message}");
        }
    }

    /// <summary>Writes the AutoDim editor fields from the stored settings and notifies on change.</summary>
    private void MirrorAutoDimEditors()
    {
        SetField(ref _autoDimDimPercent, _autoDimSettings.DimBrightnessPercent, nameof(AutoDimDimPercent));
        SetField(ref _autoDimIdleTimeoutSecondsText,
            _autoDimSettings.IdleTimeout.TotalSeconds.ToString("0.##", CultureInfo.InvariantCulture),
            nameof(AutoDimIdleTimeoutSecondsText));
    }
}
