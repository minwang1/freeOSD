using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using MonitorControl.App.Diagnostics;
using MonitorControl.App.Services;
using MonitorControl.Core.Abstractions;
using MonitorControl.Core.Models;
using MonitorControl.Core.Services;

namespace MonitorControl.App.ViewModels;

/// <summary>
/// How much of the inactive-monitor dim runtime the host managed to compose. The preference is always
/// readable; only <see cref="Available"/> may present the feature as running.
/// </summary>
public enum AutoDimAvailability
{
    /// <summary>The platform cannot report a global pointer position (every non-Windows build today).</summary>
    UnavailablePlatform,

    /// <summary>
    /// Pointer and layout exist, but no brightness output override gateway (the setting-source
    /// arbitration coordinator) is wired, so nothing may be written to hardware.
    /// </summary>
    RuntimeNotConnected,

    /// <summary>Pointer, layout, settings store and override gateway are all in place.</summary>
    Available,
}

public sealed partial class ControlViewModel : ObservableObject
{
    private readonly IAutoDimSettingsStore? _autoDimSettingsStore;
    private readonly AutoDimAvailability _autoDimAvailability;
    private AutoDimSettings _autoDimSettings = AutoDimSettings.Default;
    private string _autoDimStatus = "";
    private string _autoDimStatusDetail = "";
    private bool _autoDimToggling;
    private bool _autoDimFaulted;
    private bool _autoDimLoadCompleted;
    private double _autoDimDimPercent = 25;
    private string _autoDimIdleTimeoutSecondsText = "30";
    private AsyncCommand? _toggleAutoDimCommand;
    private AsyncCommand? _applyAutoDimSettingsCommand;
    private AutoDimPolicyService? _autoDimPolicy;
    private Task? _autoDimStopTask;

    /// <summary>Which parts of the dim runtime this build could compose; drives the capability gate.</summary>
    public AutoDimAvailability AutoDimAvailability => _autoDimAvailability;

    /// <summary>Whether the platform can locate the pointer at all; false hides the feature as unsupported.</summary>
    public bool IsAutoDimSupported => _autoDimAvailability != AutoDimAvailability.UnavailablePlatform;

    /// <summary>
    /// Whether the switch may be used. Saving the preference is only offered when the whole runtime is
    /// connected, so the app never shows an "enabled" feature that cannot write anything.
    /// </summary>
    public bool CanToggleAutoDim => _autoDimAvailability == AutoDimAvailability.Available && !_autoDimToggling && !_autoDimFaulted && _autoDimLoadCompleted;

    /// <summary>Persisted <see cref="AutoDimSettings.Enabled"/>; the switch reads this one-way.</summary>
    public bool AutoDimEnabled => _autoDimSettings.Enabled;

    /// <summary>Localized status line under the switch (empty when there is nothing to say).</summary>
    public string AutoDimStatus => LocalizeAutoDimStatus();

    /// <summary>Whether <see cref="AutoDimStatus"/> has content.</summary>
    public bool HasAutoDimStatus => !string.IsNullOrEmpty(_autoDimStatus);

    /// <summary>Whether any display currently carries a dim override; gates the shutdown restore.</summary>
    public bool HasActiveAutoDimOverrides => _autoDimPolicy?.States.Any(static state => state.IsDimmed) == true;

    /// <summary>Whether the dim polling loop is running; a running loop always joins the shutdown path.</summary>
    public bool HasRunningAutoDim => _autoDimPolicy?.IsRunning == true;

    /// <summary>
    /// Set by the owning window: shows a modal message when Apply rejects the timeout editors
    /// (non-digit input, or a value above the 24 h maximum). The dim slider cannot exceed 100
    /// and is clamped per-screen at runtime, so it has no popup. Null in tests/headless hosts —
    /// the status line still reports the rejection.
    /// </summary>
    public Func<string, string, Task>? ShowAutoDimLimitDialogAsync { get; set; }

    /// <summary>Flips the persisted preference through the policy, rolling the switch back on failure.</summary>
    public AsyncCommand ToggleAutoDimCommand =>
        _toggleAutoDimCommand ??= new AsyncCommand(ToggleAutoDimAsync, () => CanToggleAutoDim);

    /// <summary>Commits the dim-level / idle-timeout editors through the policy (persist-then-adopt).</summary>
    public AsyncCommand ApplyAutoDimSettingsCommand =>
        _applyAutoDimSettingsCommand ??= new AsyncCommand(ApplyAutoDimSettingsAsync, () => CanApplyAutoDimSettings);

    /// <summary>Dim brightness slider value (percent, 0–100 by the slider's own range).</summary>
    public double AutoDimDimPercent
    {
        get => _autoDimDimPercent;
        set
        {
            if (SetField(ref _autoDimDimPercent, value)) RaiseAutoDimDirtyChanged();
        }
    }

    /// <summary>
    /// Idle timeout editor text (whole seconds). Input is free text; Apply requires digits only
    /// and rejects anything else with a popup (see ApplyAutoDimSettingsAsync).
    /// </summary>
    public string AutoDimIdleTimeoutSecondsText
    {
        get => _autoDimIdleTimeoutSecondsText;
        set
        {
            if (SetField(ref _autoDimIdleTimeoutSecondsText, value)) RaiseAutoDimDirtyChanged();
        }
    }

    /// <summary>
    /// Whether the dim-level editors may be used: the runtime must be connected and not busy.
    /// Independent of <see cref="AutoDimEnabled"/> so values can be prepared before enabling.
    /// </summary>
    public bool CanEditAutoDimSettings =>
        _autoDimAvailability == AutoDimAvailability.Available && _autoDimPolicy is not null && !_autoDimToggling && !_autoDimFaulted && _autoDimLoadCompleted;

    /// <summary>
    /// Whether the editors hold unsaved changes and Apply may run. Anything that differs from the
    /// persisted settings counts — including a non-digit timeout text, which must stay clickable
    /// so Apply can reject it with the digits-only popup instead of stranding the field.
    /// </summary>
    public bool CanApplyAutoDimSettings => CanEditAutoDimSettings && IsAutoDimSettingsDirty;

    private bool IsAutoDimSettingsDirty
    {
        get
        {
            // Slider values are continuous doubles; an epsilon keeps "dragged back to the saved
            // value" from staying dirty over floating-point dust.
            if (Math.Abs(_autoDimDimPercent - _autoDimSettings.DimBrightnessPercent) > 0.001) return true;

            // Numeric comparison (not text form): a mirrored fractional-second value from an
            // older/hand-edited file parses equal to the saved value and is not dirty, while
            // anything unparseable (including non-digit text) counts as dirty so Apply stays
            // reachable and can reject it with the digits-only popup.
            var text = _autoDimIdleTimeoutSecondsText.Trim();
            return !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
                || seconds != _autoDimSettings.IdleTimeout.TotalSeconds;
        }
    }

    private void RaiseAutoDimDirtyChanged()
    {
        OnPropertyChanged(nameof(CanApplyAutoDimSettings));
        ApplyAutoDimSettingsCommand.RaiseCanExecuteChanged();
    }

    private string LocalizeAutoDimStatus()
    {
        if (string.IsNullOrEmpty(_autoDimStatus)) return "";
        return string.IsNullOrEmpty(_autoDimStatusDetail)
            ? Localize(_autoDimStatus)
            : LocalizationService.LocalizeFormat(_autoDimStatus, _autoDimStatusDetail);
    }

    /// <summary>
    /// Attaches the composed dim policy exactly once (composition root only). Starting loads the
    /// persisted preferences inside the policy — the single load path — and mirrors them here; the
    /// constructor deliberately does not load on its own, so the two loads can never race.
    /// </summary>
    internal void AttachAutoDimPolicy(AutoDimPolicyService policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (_autoDimPolicy is not null) return;

        _autoDimPolicy = policy;
        policy.Error += OnAutoDimPolicyError;
        _ = StartAutoDimAsync();
    }

    private async Task StartAutoDimAsync()
    {
        var policy = _autoDimPolicy;
        if (policy is null) return;

        try
        {
            await policy.StartAsync().ConfigureAwait(true);
            MirrorAutoDimSettings(policy.Settings);
            _autoDimFaulted = false;
            _autoDimStatus = _autoDimSettings.Enabled ? "Settings.AutoDimEnabled" : "";
            _autoDimStatusDetail = "";
        }
        catch (Exception exception)
        {
            // A broken settings file must not wedge the switch on a stale mirror: gate it off and
            // say why, instead of claiming a runtime that never started.
            DiagnosticLog.Write("WARN", "autodim.start.failed", $"error={exception.Message}");
            _autoDimFaulted = true;
            _autoDimSettings = AutoDimSettings.Default;
            _autoDimStatus = "Settings.AutoDimLoadFailed";
            _autoDimStatusDetail = exception.Message;
        }
        finally
        {
            _autoDimLoadCompleted = true;
            OnPropertyChanged(nameof(AutoDimEnabled));
            OnPropertyChanged(nameof(AutoDimStatus));
            OnPropertyChanged(nameof(HasAutoDimStatus));
            RaiseAutoDimCommands();
        }
    }

    /// <summary>
    /// Reads the saved preference so the switch shows what is actually stored, then explains why the
    /// feature may still be unavailable. Used only by builds with no policy attached (non-Windows);
    /// with a policy attached, <see cref="StartAutoDimAsync"/> is the single load path.
    /// </summary>
    internal async Task LoadAutoDimAsync()
    {
        if (_autoDimPolicy is not null) return;

        try
        {
            if (_autoDimSettingsStore is null)
            {
                _autoDimStatus = "Settings.AutoDimStoreUnavailable";
                _autoDimStatusDetail = "";
                return;
            }

            try
            {
                var loaded = await _autoDimSettingsStore.LoadAsync().ConfigureAwait(false);
                loaded.Validate();
                _autoDimSettings = loaded;
                OnPropertyChanged(nameof(AutoDimEnabled));
            }
            catch (Exception exception)
            {
                _autoDimSettings = AutoDimSettings.Default;
                OnPropertyChanged(nameof(AutoDimEnabled));
                _autoDimStatus = "Settings.AutoDimLoadFailed";
                _autoDimStatusDetail = exception.Message;
                return;
            }

            _autoDimStatus = _autoDimAvailability switch
            {
                AutoDimAvailability.UnavailablePlatform => "Settings.AutoDimUnavailablePlatform",
                AutoDimAvailability.RuntimeNotConnected => "Settings.AutoDimRuntimeNotConnected",
                _ => "",
            };
            _autoDimStatusDetail = "";
        }
        finally
        {
            _autoDimLoadCompleted = true;
            // The load completes after the first render, so the bound status line has to be re-read.
            OnPropertyChanged(nameof(AutoDimStatus));
            OnPropertyChanged(nameof(HasAutoDimStatus));
            RaiseAutoDimCommands();
        }
    }

    /// <summary>
    /// Hands the flipped preference to the policy, which persists it first and only then adopts it.
    /// The view model must not save through the store itself: that would bypass the policy's settings
    /// gate ordering. The switch is bound one-way to <see cref="AutoDimEnabled"/>, so a failed save
    /// leaves the previous value on screen and only the status line reports the failure.
    /// </summary>
    private async Task ToggleAutoDimAsync()
    {
        if (!CanToggleAutoDim) return;

        var requested = !_autoDimSettings.Enabled;
        var next = _autoDimSettings with { Enabled = requested };

        _autoDimToggling = true;
        RaiseAutoDimCommands();
        try
        {
            if (_autoDimPolicy is null)
            {
                // Available without a policy is a composition bug, never a silent success.
                _autoDimStatus = "Settings.AutoDimRuntimeNotConnected";
                _autoDimStatusDetail = "";
                return;
            }

            await _autoDimPolicy.SetSettingsAsync(next).ConfigureAwait(true);
            MirrorAutoDimSettings(_autoDimPolicy.Settings);
            _autoDimStatus = requested
                ? "Settings.AutoDimEnabled"
                : "Settings.AutoDimDisabled";
            _autoDimStatusDetail = "";
        }
        catch (Exception exception)
        {
            // Save failure (AutoDimSettingsSaveException) or validation: the previous preference is
            // still in effect and stays mirrored, so the one-way switch rolls back visually.
            _autoDimStatus = "Settings.AutoDimSaveFailed";
            _autoDimStatusDetail = exception.Message;
        }
        finally
        {
            _autoDimToggling = false;
            RaiseAutoDimCommands();
            // Force the OneWay switch to re-read the source: on failure _autoDimSettings never
            // changed, so without this the visual check state would stay wherever the user left it.
            OnPropertyChanged(nameof(AutoDimEnabled));
            OnPropertyChanged(nameof(AutoDimStatus));
            OnPropertyChanged(nameof(HasAutoDimStatus));
        }
    }

    /// <summary>
    /// Validates the editor texts and commits them through the policy (which persists first, then
    /// adopts and, when already enabled, re-applies the dim level to dimmed screens). Invalid input
    /// never reaches the store: the status line names the offending field and its accepted range.
    /// Values above a field's maximum (24 h timeout) are blocked with a modal popup as well, so
    /// they can never be saved. The dim level is NOT compared with any brightness here: displays
    /// have different current brightness, so the per-screen runtime clamp in the gateway
    /// (min of saved level and that screen's brightness at the dim instant) owns that rule; the
    /// slider range (0–100) is this field's only Apply-time limit.
    /// </summary>
    private async Task ApplyAutoDimSettingsAsync()
    {
        if (!CanEditAutoDimSettings || _autoDimPolicy is null) return;

        // The slider's own 0–100 range makes an over-limit dim percent unreachable from the UI;
        // clamp defensively anyway so a mirrored out-of-range file value can never be saved back.
        var dimPercent = Math.Clamp(_autoDimDimPercent, AutoDimSettings.MinimumPercent, AutoDimSettings.MaximumPercent);

        var maxTimeoutSeconds = AutoDimSettings.MaximumIdleTimeout.TotalSeconds;
        if (!IsDigitsOnly(_autoDimIdleTimeoutSecondsText))
        {
            SetAutoDimRangeStatus("Settings.AutoDimIdleTimeoutRange");
            await ShowAutoDimLimitAsync("Settings.AutoDimTimeoutDigitsOnly").ConfigureAwait(true);
            return;
        }

        if (!TryParseEditorFinite(_autoDimIdleTimeoutSecondsText, out var timeoutSeconds))
        {
            SetAutoDimRangeStatus("Settings.AutoDimIdleTimeoutRange");
            return;
        }

        if (timeoutSeconds > maxTimeoutSeconds)
        {
            SetAutoDimRangeStatus("Settings.AutoDimIdleTimeoutRange");
            await ShowAutoDimLimitAsync(
                "Settings.AutoDimIdleTimeoutExceeds",
                maxTimeoutSeconds.ToString("0.##", CultureInfo.InvariantCulture)).ConfigureAwait(true);
            return;
        }

        var next = _autoDimSettings with
        {
            DimBrightnessPercent = dimPercent,
            IdleTimeout = TimeSpan.FromSeconds(timeoutSeconds),
        };

        _autoDimToggling = true;
        RaiseAutoDimCommands();
        try
        {
            await _autoDimPolicy.SetSettingsAsync(next).ConfigureAwait(true);
            MirrorAutoDimSettings(_autoDimPolicy.Settings);
            _autoDimStatus = "Settings.AutoDimSettingsSaved";
            _autoDimStatusDetail = "";
        }
        catch (Exception exception)
        {
            // Save failure: previous preferences stay in effect (and mirrored); editor texts are
            // re-mirrored from them so the fields never claim values that were not saved.
            MirrorAutoDimSettings(_autoDimSettings);
            _autoDimStatus = "Settings.AutoDimSaveFailed";
            _autoDimStatusDetail = exception.Message;
        }
        finally
        {
            _autoDimToggling = false;
            RaiseAutoDimCommands();
            OnPropertyChanged(nameof(AutoDimStatus));
            OnPropertyChanged(nameof(HasAutoDimStatus));
        }
    }

    /// <summary>Adopts policy settings as the mirror and refreshes switch + editors from them.</summary>
    private void MirrorAutoDimSettings(AutoDimSettings settings)
    {
        _autoDimSettings = settings;
        _autoDimDimPercent = settings.DimBrightnessPercent;
        _autoDimIdleTimeoutSecondsText = settings.IdleTimeout.TotalSeconds.ToString("0.##", CultureInfo.InvariantCulture);
        OnPropertyChanged(nameof(AutoDimEnabled));
        OnPropertyChanged(nameof(AutoDimDimPercent));
        OnPropertyChanged(nameof(AutoDimIdleTimeoutSecondsText));
        OnPropertyChanged(nameof(CanApplyAutoDimSettings));
    }

    private void RaiseAutoDimCommands()
    {
        ToggleAutoDimCommand.RaiseCanExecuteChanged();
        ApplyAutoDimSettingsCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(CanToggleAutoDim));
        OnPropertyChanged(nameof(CanEditAutoDimSettings));
        OnPropertyChanged(nameof(CanApplyAutoDimSettings));
    }

    private void SetAutoDimRangeStatus(string statusKey)
    {
        _autoDimStatus = statusKey;
        _autoDimStatusDetail = "";
        OnPropertyChanged(nameof(AutoDimStatus));
        OnPropertyChanged(nameof(HasAutoDimStatus));
    }

    /// <summary>Shows the modal limit popup through the window callback; the status line remains.</summary>
    private async Task ShowAutoDimLimitAsync(string messageKey, params string[] args)
    {
        if (ShowAutoDimLimitDialogAsync is not { } show) return;
        var title = Localize("Settings.AutoDimLimitTitle");
        var message = LocalizationService.LocalizeFormat(messageKey, args);
        await show(title, message).ConfigureAwait(true);
    }

    /// <summary>True when the timeout text is a non-empty run of ASCII digits (whole seconds).</summary>
    private static bool IsDigitsOnly(string? text)
    {
        var trimmed = text?.Trim() ?? "";
        return trimmed.Length > 0 && trimmed.All(static c => c is >= '0' and <= '9');
    }

    private static bool TryParseEditorFinite(string? text, out double value)
    {
        // Callers pass digits-only text (checked before), so an invariant parse is sufficient and
        // culture fallbacks would be dead code. Finiteness is still verified explicitly — NaN and
        // Infinity parse successfully in .NET, the same trap AutoDimSettings.Validate guards.
        // Range checks live in the caller so exceeding a maximum can be reported differently
        // (popup) from a plain unparseable value (status line).
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
        {
            return double.IsFinite(value);
        }

        value = 0;
        return false;
    }

    /// <summary>
    /// Stops the policy and clears every dim override, restoring each display to the arbitration
    /// winner current at this moment. Exactly-once per successful stop (cached task); the policy's
    /// own stop is idempotent.
    /// </summary>
    public Task StopAutoDimAsync() => _autoDimStopTask ??= StopAutoDimCoreAsync();

    private async Task StopAutoDimCoreAsync()
    {
        var policy = _autoDimPolicy;
        if (policy is null) return;
        await policy.StopAsync().ConfigureAwait(true);
    }

    /// <summary>
    /// Shutdown path: a failed restore keeps the window alive (returning <c>false</c>) so the close
    /// can be retried instead of discarding dimmed displays with no in-memory override left to undo.
    /// </summary>
    public async Task<bool> StopAutoDimBeforeExitAsync()
    {
        try
        {
            await StopAutoDimAsync().ConfigureAwait(true);
            return true;
        }
        catch (Exception exception)
        {
            DiagnosticLog.Write("ERROR", "autodim.stop.failed", $"error={exception.Message}");
            _autoDimStopTask = null; // allow the next close attempt a fresh stop
            return false;
        }
    }

    /// <summary>Backstop disposal from <see cref="Dispose"/>; the awaited shutdown path is authoritative.</summary>
    internal async Task DisposeAutoDimPolicyAsync()
    {
        var policy = _autoDimPolicy;
        if (policy is null) return;

        policy.Error -= OnAutoDimPolicyError;
        try
        {
            await policy.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            DiagnosticLog.Write("WARN", "autodim.dispose.failed", $"error={exception.Message}");
        }
    }

    private void OnAutoDimPolicyError(object? sender, AutoDimPolicyErrorEventArgs args)
    {
        // The policy reports from its polling thread; the status line is UI state, so only Post.
        Dispatcher.UIThread.Post(() =>
        {
            _autoDimStatus = "Settings.AutoDimWriteFailed";
            _autoDimStatusDetail = args.Message;
            OnPropertyChanged(nameof(AutoDimStatus));
            OnPropertyChanged(nameof(HasAutoDimStatus));
        });
    }
}
