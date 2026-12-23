using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using MonitorControl.App.Diagnostics;
using MonitorControl.Core.Models;

namespace MonitorControl.App.ViewModels;

public sealed partial class ControlViewModel
{
    // Control page state model (unidirectional, following the settings/profiles pages):
    // stored truth is _availableDisplayModes (+ its monitor id), each VcpControlViewModel's
    // confirmed value, the adopted _hdrSupported/_hdrEnabled pair, _canSetResolution /
    // _canSetRefreshRate, the trial ids, and the status/error fields. Everything else the page
    // shows — ControlPanelContinuousControls projection, Has* flags, mode-list contents and
    // command states — is derived in RefreshControlPageState, the single rebuild entry point.
    // Public setters are user intent only (resolution/refresh-rate draft selection, slider
    // drags); internal code writes through core setters that only write the backing field and
    // notify. Adoption of a hardware-confirmed value happens at named points only
    // (VcpControlViewModel.SetReadValue / RestoreConfirmedValue, AdoptHdrEnabled), never in a
    // setter. The slider value and the discrete selection are the draft exception: while they
    // differ from the confirmed value a rebuild must not overwrite them. Hardware truth is not
    // persisted from this page; profile persistence reads the confirmed values.
    private readonly object _controlPageRefreshGate = new();
    // While the control page state is rebuilt, bound pickers push write-backs (null selections
    // from collection swaps) into the intent setters; those must be ignored so a rebuild can
    // never populate mode lists or re-select as a side effect. Same-thread re-entry is handled
    // by the flag; cross-thread intents queue on the gate (rebuilds are synchronous).
    private bool _suppressControlPageWriteBack;
    // Bumped at the start of every rebuild (under the gate). An intent setter captures it before
    // queueing on the gate; if a rebuild ran while it queued and it carries the value that
    // rebuild installed, it is a marshalled binding write-back, not a user intent, and is
    // swallowed (same epoch guard as the settings page).
    private long _controlPageRefreshEpoch;
    // Stamp of the last mode-list build: the _availableDisplayModes list reference plus the
    // selected-resolution id it was built for. Rebuilds skip the (picker-churning) list rebuild
    // while the stamp matches, so unrelated refreshes (VCP writes, HDR toggles) stay cheap.
    private IReadOnlyList<DisplayMode> _controlPageBuiltModes = [];
    private string? _controlPageBuiltResolutionId;

    /// <summary>
    /// The single rebuild entry point for the control page: rebuilds the resolution/refresh-rate
    /// lists when the available modes or the selected resolution changed, re-reads every derived
    /// flag and per-control value, then raises all derived notifications. All flows (monitor
    /// load, mode-load, intent, trial end, clear, HDR adoption) funnel through here; it never
    /// writes status text fields — flows write those, then refresh. Dirty drafts (slider drags,
    /// unapplied discrete selections) are re-read as-is, never overwritten from confirmed values;
    /// mirroring a draft back happens only at adoption points (RestoreConfirmedValue).
    /// </summary>
    internal void RefreshControlPageState()
    {
        lock (_controlPageRefreshGate)
        {
            Interlocked.Increment(ref _controlPageRefreshEpoch);
            var wasSuppressed = _suppressControlPageWriteBack;
            _suppressControlPageWriteBack = true;
            try
            {
                RebuildDisplayModeLists();
                NotifyControlPageDerivedState();
            }
            catch (Exception exception)
            {
                // A sync rebuild inside an intent setter or load path must never propagate into
                // the caller; isolate, log, and keep the stored truth.
                DiagnosticLog.Write("ERROR", "control.page.refresh.failed", $"error={exception}");
            }
            finally
            {
                _suppressControlPageWriteBack = wasSuppressed;
            }
        }
    }

    /// <summary>Raises every derived control-page flag and command state; the only place they originate.</summary>
    private void NotifyControlPageDerivedState()
    {
        OnPropertyChanged(nameof(HasContinuousControls));
        OnPropertyChanged(nameof(ControlPanelContinuousControls));
        OnPropertyChanged(nameof(HasNoContinuousControls));
        OnPropertyChanged(nameof(HasInputSource));
        OnPropertyChanged(nameof(HasHdrSection));
        OnPropertyChanged(nameof(HasRefreshRateSection));
        OnPropertyChanged(nameof(HasRefreshRateModes));
        OnPropertyChanged(nameof(HasNoRefreshRateModes));
        OnPropertyChanged(nameof(HasResolutionModes));
        OnPropertyChanged(nameof(HasNoResolutionModes));
        OnPropertyChanged(nameof(IsHdrSupported));
        OnPropertyChanged(nameof(IsHdrEnabled));
        OnPropertyChanged(nameof(HdrStatus));
        OnPropertyChanged(nameof(CanSetRefreshRate));
        OnPropertyChanged(nameof(CanSetResolution));
        OnPropertyChanged(nameof(IsLoadingRefreshRates));
        OnPropertyChanged(nameof(SelectedResolutionMode));
        OnPropertyChanged(nameof(SelectedRefreshRateMode));
        OnPropertyChanged(nameof(ResolutionStatusText));
        OnPropertyChanged(nameof(ResolutionError));
        OnPropertyChanged(nameof(HasResolutionError));
        OnPropertyChanged(nameof(RefreshRateStatusText));
        OnPropertyChanged(nameof(RefreshRateError));
        OnPropertyChanged(nameof(HasRefreshRateError));
        OnPropertyChanged(nameof(HasRefreshRateRestoreFailure));
        foreach (var control in ContinuousControls.Concat(DiscreteControls))
            control.NotifyDerivedState();
        RaiseRefreshRateCommandState();
        if (ToggleHdrCommand is AsyncCommand toggleHdr) toggleHdr.RaiseCanExecuteChanged();
    }

    /// <summary>
    /// Rebuilds the bound mode lists from _availableDisplayModes when the stamp changed: the
    /// resolution list (grouped, current first), then the refresh-rate list for the selected
    /// resolution (current rate, else nearest to the previous selection, else first). Selections
    /// are preserved by ModeId across rebuilds and written through core setters under the
    /// rebuild's write-back suppression, so picker clear write-backs cannot re-enter as intents.
    /// </summary>
    private void RebuildDisplayModeLists()
    {
        var modesChanged = !ReferenceEquals(_controlPageBuiltModes, _availableDisplayModes);
        var resolutionChanged = _controlPageBuiltResolutionId != _selectedResolutionMode?.ModeId;
        if (!modesChanged && !resolutionChanged) return;

        if (modesChanged)
        {
            var previousResolutionId = _selectedResolutionMode?.ModeId;
            ResolutionModes.Clear();
            foreach (var mode in _availableDisplayModes
                         .GroupBy(mode => (mode.Width, mode.Height, mode.BitsPerPixel))
                         .Select(group => group.OrderByDescending(mode => mode.IsCurrent).First())
                         .OrderByDescending(mode => mode.IsCurrent)
                         .ThenByDescending(mode => mode.Width)
                         .ThenByDescending(mode => mode.Height))
            {
                ResolutionModes.Add(mode);
            }

            var resolution = ResolutionModes.FirstOrDefault(mode => mode.ModeId == previousResolutionId)
                ?? ResolutionModes.FirstOrDefault(mode => mode.IsCurrent)
                ?? ResolutionModes.FirstOrDefault();
            SetSelectedResolutionModeCore(resolution);
        }

        var previousRate = _selectedRefreshRateMode;
        RefreshRateModes.Clear();
        var rates = _selectedResolutionMode is null
            ? []
            : _availableDisplayModes
                .Where(mode => mode.Width == _selectedResolutionMode.Width &&
                               mode.Height == _selectedResolutionMode.Height &&
                               mode.BitsPerPixel == _selectedResolutionMode.BitsPerPixel)
                .OrderByDescending(mode => mode.RefreshRateNumerator / (double)Math.Max(1, mode.RefreshRateDenominator))
                .ToArray();
        foreach (var rate in rates) RefreshRateModes.Add(rate);

        var refreshRate = rates.FirstOrDefault(mode => mode.ModeId == previousRate?.ModeId)
            ?? rates.FirstOrDefault(mode => mode.IsCurrent)
            ?? FindNearestRefreshRate(rates, previousRate)
            ?? rates.FirstOrDefault();
        SetSelectedRefreshRateModeCore(refreshRate);

        _controlPageBuiltModes = _availableDisplayModes;
        _controlPageBuiltResolutionId = _selectedResolutionMode?.ModeId;
    }

    /// <summary>Internal write path for the resolution draft: backing field only; lists are rebuilt by the refresh.</summary>
    private void SetSelectedResolutionModeCore(DisplayMode? value) =>
        SetField(ref _selectedResolutionMode, value, nameof(SelectedResolutionMode));

    /// <summary>Internal write path for the refresh-rate draft: backing field only.</summary>
    private void SetSelectedRefreshRateModeCore(DisplayMode? value) =>
        SetField(ref _selectedRefreshRateMode, value, nameof(SelectedRefreshRateMode));

    /// <summary>
    /// Adoption point for the HDR switch: stores the readback-confirmed value, then funnels
    /// through the rebuild. Turning HDR on additionally cancels any pending SDR RGB preview and
    /// restores the pre-preview gains (the side effect that used to live in the property setter);
    /// turning it off has no preview side effect. An actual change also re-notifies the color
    /// page's derived flags (RGB adjustment enablement depends on HDR); notification only —
    /// never a full color-page rebuild from this path. Only an actual change counts as adoption.
    /// </summary>
    internal void AdoptHdrEnabled(bool value)
    {
        if (SetField(ref _hdrEnabled, value, nameof(IsHdrEnabled)))
        {
            NotifyColorManagementDerivedState();
            if (ApplyRgbAdjustmentCommand is AsyncCommand command) command.RaiseCanExecuteChanged();
            if (value)
            {
                CancelRgbPreviewDebounce();
                _ = RestorePendingRgbPreviewAsync();
            }
        }
        RefreshControlPageState();
    }
}
