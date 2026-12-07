using System;
using System.Threading.Tasks;
using MonitorControl.App.Services;
using MonitorControl.Core.Abstractions;
using MonitorControl.Core.Models;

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
    private AsyncCommand? _toggleAutoDimCommand;

    /// <summary>Which parts of the dim runtime this build could compose; drives the capability gate.</summary>
    public AutoDimAvailability AutoDimAvailability => _autoDimAvailability;

    /// <summary>Whether the platform can locate the pointer at all; false hides the feature as unsupported.</summary>
    public bool IsAutoDimSupported => _autoDimAvailability != AutoDimAvailability.UnavailablePlatform;

    /// <summary>
    /// Whether the switch may be used. Saving the preference is only offered when the whole runtime is
    /// connected, so the app never shows an "enabled" feature that cannot write anything.
    /// </summary>
    public bool CanToggleAutoDim => _autoDimAvailability == AutoDimAvailability.Available && !_autoDimToggling;

    /// <summary>Persisted <see cref="AutoDimSettings.Enabled"/>; the switch reads this one-way.</summary>
    public bool AutoDimEnabled => _autoDimSettings.Enabled;

    /// <summary>Localized status line under the switch (empty when there is nothing to say).</summary>
    public string AutoDimStatus => LocalizeAutoDimStatus();

    /// <summary>Whether <see cref="AutoDimStatus"/> has content.</summary>
    public bool HasAutoDimStatus => !string.IsNullOrEmpty(_autoDimStatus);

    /// <summary>Flips the persisted preference, rolling the switch back when the save fails.</summary>
    public AsyncCommand ToggleAutoDimCommand =>
        _toggleAutoDimCommand ??= new AsyncCommand(ToggleAutoDimAsync, () => CanToggleAutoDim);

    private string LocalizeAutoDimStatus()
    {
        if (string.IsNullOrEmpty(_autoDimStatus)) return "";
        return string.IsNullOrEmpty(_autoDimStatusDetail)
            ? Localize(_autoDimStatus)
            : LocalizationService.LocalizeFormat(_autoDimStatus, _autoDimStatusDetail);
    }

    /// <summary>
    /// Reads the saved preference so the switch shows what is actually stored, then explains why the
    /// feature may still be unavailable. A broken file degrades to the shipped default (disabled).
    /// </summary>
    private async Task LoadAutoDimAsync()
    {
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
            // The load completes after the first render, so the bound status line has to be re-read.
            OnPropertyChanged(nameof(AutoDimStatus));
            OnPropertyChanged(nameof(HasAutoDimStatus));
        }
    }

    /// <summary>
    /// Persists the flipped preference. The switch is bound one-way to <see cref="AutoDimEnabled"/>, so
    /// a failed save leaves the previous value on screen and only the status line reports the failure —
    /// the caller can never be told settings were saved that would be lost on the next launch.
    /// </summary>
    private async Task ToggleAutoDimAsync()
    {
        if (!CanToggleAutoDim || _autoDimSettingsStore is null) return;

        var requested = !_autoDimSettings.Enabled;
        var next = _autoDimSettings with { Enabled = requested };

        _autoDimToggling = true;
        ToggleAutoDimCommand.RaiseCanExecuteChanged();
        try
        {
            next.Validate();
            var saved = await _autoDimSettingsStore.SaveAsync(next).ConfigureAwait(false);
            if (!saved.Succeeded)
            {
                _autoDimStatus = "Settings.AutoDimSaveFailed";
                _autoDimStatusDetail = saved.ErrorMessage ?? "";
                return;
            }

            _autoDimSettings = next;
            OnPropertyChanged(nameof(AutoDimEnabled));
            _autoDimStatus = requested
                ? "Settings.AutoDimEnabled"
                : "Settings.AutoDimDisabled";
            _autoDimStatusDetail = "";
        }
        catch (Exception exception)
        {
            // Validation or an unexpected store fault: keep the previous preference and say so.
            _autoDimStatus = "Settings.AutoDimSaveFailed";
            _autoDimStatusDetail = exception.Message;
        }
        finally
        {
            _autoDimToggling = false;
            ToggleAutoDimCommand.RaiseCanExecuteChanged();
            OnPropertyChanged(nameof(AutoDimStatus));
            OnPropertyChanged(nameof(HasAutoDimStatus));
        }
    }
}