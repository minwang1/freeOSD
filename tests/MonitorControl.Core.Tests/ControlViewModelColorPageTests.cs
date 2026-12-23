using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using MonitorControl.App.Services;
using MonitorControl.App.ViewModels;
using MonitorControl.Core.Abstractions;
using MonitorControl.Core.Models;
using MonitorControl.Core.Services;

namespace MonitorControl.Core.Tests;

/// <summary>
/// Headless ViewModel-level checks for the Color Management page.
///
/// The first group is characterization tests written BEFORE the unidirectional refactor of
/// the page (see docs/color-page-unidirectional-data-flow.md); they pin behavior that the
/// refactor preserves. Two pre-refactor quirks are now pinned to their corrected
/// expectations instead: inspection adoption no longer schedules a preview
/// (InspectionDefaultAdoptsGainsWithoutPreview) and a monitor switch resets the draft
/// (MonitorSwitchRestoresPreviewAndResetsDraft). The remaining tests are the post-refactor
/// regression checks for the incident shapes the refactor fixed: stale async completions
/// after a monitor switch, dirty-draft clobbering, write-back re-inspection, switch-state
/// reset, notification fan-out and dialog-period monitor switches.
/// Everything underneath is faked — no LUT hardware, no ICC files on disk (the VM's inspector
/// seam fabricates IccProfileInspection records), no Avalonia platform.
/// </summary>
internal static class ControlViewModelColorPageTests
{
    private const string SlotA = "eaebfa67-ad10-5240-91a2-803b9b4015ea";
    private const string SlotB = "fd99a37c-5111-5db5-86a7-21707034d82b";
    private const string DisplayA = @"\\.\DISPLAY1";
    private const string DisplayB = @"\\.\DISPLAY2";

    private static DisplayColorProfile Profile(string fileName, bool isDefault) =>
        new(Path.GetFileName(fileName), @"C:/fake-color/" + fileName, isDefault);

    private static IccProfileInspection MakeInspection(string path, RgbGainAdjustment? gains, string? originHash16 = null) =>
        new(path, 1024, "mntr", "RGB ", "XYZ ", "", "", [], null, null, gains, originHash16);

    private static DisplayColorPipelineCapabilities Capabilities(bool vcgt, bool calibration = true) =>
        new(1, true, vcgt, 0, true, false, 0, 0, 0, 0, true, calibration, 0);

    // --- Harness --------------------------------------------------------------

    private sealed class FakeMonitorBackend(IReadOnlyList<MonitorDescriptor> monitors) : IMonitorBackend
    {
        public ValueTask<IReadOnlyList<MonitorDescriptor>> DiscoverMonitorsAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(monitors);

        public ValueTask<MonitorCapabilities> GetCapabilitiesAsync(MonitorId monitorId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new MonitorCapabilities(
                [new VcpFeature(0x10, "Brightness", VcpFeatureKind.Continuous, MaximumValue: 100)]));

        public ValueTask<VcpValue> ReadVcpAsync(MonitorId monitorId, byte code, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new VcpValue(code, 50, 100));

        public ValueTask WriteVcpAsync(MonitorId monitorId, byte code, uint value, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;
    }

    private sealed class FakeDisplaySettingsBackend : IPlatformDisplaySettingsBackend
    {
        public HdrState Hdr { get; set; } = new(false, false);

        public ValueTask<PlatformDisplayCapabilities> GetCapabilitiesAsync(MonitorId monitorId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new PlatformDisplayCapabilities(
                CapabilityAvailability.Unsupported, CapabilityAvailability.Unsupported,
                CapabilityAvailability.Unsupported, CapabilityAvailability.Unsupported,
                CapabilityAvailability.Unsupported));

        public ValueTask<IReadOnlyList<DisplayMode>> GetAvailableModesAsync(MonitorId monitorId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<DisplayMode>>(Array.Empty<DisplayMode>());

        public ValueTask<DisplayModeTrial> ApplyDisplayModeTrialAsync(
            string trialId, MonitorId monitorId, DisplayMode requestedMode,
            DisplayModeChangeKind changeKind, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("unused in this check");

        public ValueTask ConfirmDisplayModeTrialAsync(string trialId, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask RestoreDisplayModeTrialAsync(string trialId) => ValueTask.CompletedTask;

        public ValueTask<HdrState> GetHdrStateAsync(MonitorId monitorId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Hdr);

        public ValueTask SetHdrStateAsync(MonitorId monitorId, bool enabled, CancellationToken cancellationToken = default)
        {
            Hdr = new HdrState(Hdr.IsSupported, enabled);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeColorProfileService : IDisplayColorProfileService
    {
        private readonly object _gate = new();
        private readonly List<(string Display, RgbGainAdjustment Gains)> _previewCalls = [];
        private readonly List<string> _restorePreviewCalls = [];
        private readonly List<(string Display, RgbGainAdjustment Gains, string? FileName, string? BaseProfilePath)> _appliedRgb = [];
        private readonly List<(string Display, RgbGainAdjustment Gains, string? BaseProfilePath)> _defaultNameRequests = [];
        private readonly List<(string Display, string Path)> _appliedProfiles = [];
        private readonly List<(string Display, string Path)> _deletedProfiles = [];

        public bool IsSupported { get; set; } = true;
        // Keyed by composite (slot id, display name) — deliberately NOT by display name alone,
        // so shared-GDI-name routing tests can tell the two monitors' files apart.
        public Dictionary<string, List<DisplayColorProfile>> ProfilesByDisplay { get; } = new();
        /// <summary>Base candidates per display; falls back to that display's profiles when unset,
        /// so pre-existing apply tests each have something selectable.</summary>
        public Dictionary<string, List<DisplayColorProfile>> BaseCandidatesByDisplay { get; } = new();
        public Dictionary<string, string?> ActiveByDisplay { get; } = new();
        public static string KeyOf(string slotId, string displayName) => slotId + "\n" + displayName;
        private static string KeyOf(DisplayColorTarget target) => KeyOf(target.Id.Value, target.DisplayName);
        public DisplayColorPipelineCapabilities PipelineCapabilities { get; set; } = Capabilities(true);
        /// <summary>Optional async gate awaited inside GetProfilesAsync (stale-load tests).</summary>
        public Func<DisplayColorTarget, Task>? GetProfilesGate { get; set; }
        /// <summary>Optional async gate awaited at the start of ApplyRgbAdjustmentAsync (mid-submit switch tests).</summary>
        public Func<Task>? ApplyRgbGate { get; set; }
        /// <summary>Optional async gate awaited inside GetPipelineCapabilitiesAsync (publish-point tests).</summary>
        public Func<Task>? PipelineGate { get; set; }
        /// <summary>When set, RestoreRgbPreviewAsync records the attempt and then throws this exception.</summary>
        public Exception? RestorePreviewFailure { get; set; }
        private int _restorePreviewAttempts;
        public int RestorePreviewAttempts { get { lock (_gate) return _restorePreviewAttempts; } }

        public int PreviewCount { get { lock (_gate) return _previewCalls.Count; } }
        public IReadOnlyList<(string Display, RgbGainAdjustment Gains)> PreviewCallsSnapshot()
        { lock (_gate) return _previewCalls.ToArray(); }
        public int AppliedRgbCount { get { lock (_gate) return _appliedRgb.Count; } }
        public IReadOnlyList<(string Display, RgbGainAdjustment Gains, string? FileName, string? BaseProfilePath)> AppliedRgbSnapshot()
        { lock (_gate) return _appliedRgb.ToArray(); }
        public IReadOnlyList<(string Display, RgbGainAdjustment Gains, string? BaseProfilePath)> DefaultNameRequestsSnapshot()
        { lock (_gate) return _defaultNameRequests.ToArray(); }
        public int AppliedProfileCount { get { lock (_gate) return _appliedProfiles.Count; } }
        public IReadOnlyList<(string Display, string Path)> AppliedProfilesSnapshot()
        { lock (_gate) return _appliedProfiles.ToArray(); }
        public int DeletedCount { get { lock (_gate) return _deletedProfiles.Count; } }
        public IReadOnlyList<(string Display, string Path)> DeletedProfilesSnapshot()
        { lock (_gate) return _deletedProfiles.ToArray(); }
        public IReadOnlyList<string> RestorePreviewSnapshot()
        { lock (_gate) return _restorePreviewCalls.ToArray(); }

        public void ResetCounts()
        {
            lock (_gate)
            {
                _previewCalls.Clear();
                _restorePreviewCalls.Clear();
                _appliedRgb.Clear();
                _defaultNameRequests.Clear();
                _appliedProfiles.Clear();
                _deletedProfiles.Clear();
            }
        }

        public Task<IReadOnlyList<DisplayColorProfile>> GetProfilesAsync(DisplayColorTarget target, CancellationToken cancellationToken = default)
            => GetProfilesCoreAsync(target);

        private async Task<IReadOnlyList<DisplayColorProfile>> GetProfilesCoreAsync(DisplayColorTarget target)
        {
            if (GetProfilesGate is not null) await GetProfilesGate(target);
            lock (_gate)
            {
                return ProfilesByDisplay.TryGetValue(KeyOf(target), out var profiles)
                    ? profiles.ToArray()
                    : Array.Empty<DisplayColorProfile>();
            }
        }

        public Task<string?> GetActiveProfilePathAsync(DisplayColorTarget target, CancellationToken cancellationToken = default)
            => Task.FromResult(ActiveByDisplay.TryGetValue(KeyOf(target), out var active) ? active : null);

        public async Task<DisplayColorPipelineCapabilities> GetPipelineCapabilitiesAsync(DisplayColorTarget target, CancellationToken cancellationToken = default)
        {
            if (PipelineGate is not null) await PipelineGate();
            return PipelineCapabilities;
        }

        public Task<string> ImportProfileAsync(DisplayColorTarget target, string sourcePath, CancellationToken cancellationToken = default)
        {
            var installedPath = @"C:/fake-color/" + Path.GetFileName(sourcePath);
            lock (_gate)
            {
                var list = ProfilesByDisplay.GetValueOrDefault(KeyOf(target)) ?? [];
                ProfilesByDisplay[KeyOf(target)] = list;
                if (list.All(profile => !string.Equals(profile.Path, installedPath, StringComparison.OrdinalIgnoreCase)))
                    list.Add(new DisplayColorProfile(Path.GetFileName(sourcePath), installedPath, false));
            }
            return Task.FromResult(installedPath);
        }

        public Task<IReadOnlyList<DisplayColorProfile>> GetBaseProfileCandidatesAsync(DisplayColorTarget target, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                var source = BaseCandidatesByDisplay.TryGetValue(KeyOf(target), out var candidates)
                    ? candidates
                    : ProfilesByDisplay.GetValueOrDefault(KeyOf(target));
                return Task.FromResult<IReadOnlyList<DisplayColorProfile>>(source?.ToArray() ?? Array.Empty<DisplayColorProfile>());
            }
        }

        public Task<string> GetDefaultRgbProfileFileNameAsync(DisplayColorTarget target, RgbGainAdjustment gains, string baseProfilePath, CancellationToken cancellationToken = default)
        {
            lock (_gate) _defaultNameRequests.Add((target.DisplayName, gains, baseProfilePath));
            return Task.FromResult("MonitorControl-RGB-test.icc");
        }

        public Task PreviewRgbAdjustmentAsync(DisplayColorTarget target, RgbGainAdjustment gains, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate) _previewCalls.Add((target.DisplayName, gains));
            return Task.CompletedTask;
        }

        public Task RestoreRgbPreviewAsync(DisplayColorTarget target, CancellationToken cancellationToken = default)
        {
            lock (_gate) _restorePreviewAttempts++;
            if (RestorePreviewFailure is not null) throw RestorePreviewFailure;
            lock (_gate) _restorePreviewCalls.Add(target.DisplayName);
            return Task.CompletedTask;
        }

        public async Task<string> ApplyRgbAdjustmentAsync(
            DisplayColorTarget target, RgbGainAdjustment gains, string? profileFileName = null, string baseProfilePath = null!,
            CancellationToken cancellationToken = default)
        {
            if (ApplyRgbGate is not null) await ApplyRgbGate();
            var path = @"C:/fake-color/" + (profileFileName ?? "MonitorControl-RGB-test.icc");
            lock (_gate)
            {
                _appliedRgb.Add((target.DisplayName, gains, profileFileName, baseProfilePath));
                // Mirror the real service: the generated profile becomes this display's active
                // (default) profile, so the VM's reload + readback inspection sees it.
                var list = ProfilesByDisplay.GetValueOrDefault(KeyOf(target)) ?? [];
                ProfilesByDisplay[KeyOf(target)] = list;
                for (var i = 0; i < list.Count; i++)
                    list[i] = list[i] with { IsDefault = false };
                list.Add(new DisplayColorProfile(Path.GetFileName(path), path, true));
                ActiveByDisplay[KeyOf(target)] = path;
            }
            return path;
        }

        public Task DeleteGeneratedRgbProfileAsync(DisplayColorTarget target, string profilePath, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                _deletedProfiles.Add((target.DisplayName, profilePath));
                if (ProfilesByDisplay.TryGetValue(KeyOf(target), out var list))
                    list.RemoveAll(profile => string.Equals(profile.Path, profilePath, StringComparison.OrdinalIgnoreCase));
            }
            return Task.CompletedTask;
        }

        public Task ApplyProfileAsync(DisplayColorTarget target, string profilePath, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                _appliedProfiles.Add((target.DisplayName, profilePath));
                ActiveByDisplay[KeyOf(target)] = profilePath;
                if (ProfilesByDisplay.TryGetValue(KeyOf(target), out var list))
                    for (var i = 0; i < list.Count; i++)
                        list[i] = list[i] with { IsDefault = string.Equals(list[i].Path, profilePath, StringComparison.OrdinalIgnoreCase) };
            }
            return Task.CompletedTask;
        }
    }

    private sealed class FakeAppearanceApplier : IAppearanceSettingsApplier
    {
        public void ApplyAppearance(AppearanceMode mode, AccentColor accent) { }
        public bool IsAppearanceApplied(AppearanceMode mode, AccentColor accent) => true;
        public void ApplyLanguage(UiLanguage language) => LocalizationService.SetLanguage(language);
    }

    private sealed class VmHarness : IDisposable
    {
        private readonly string _directory;
        private int _inspectorCalls;
        public FakeDisplaySettingsBackend DisplaySettings { get; } = new();
        public FakeColorProfileService ColorService { get; } = new();
        public ProfileStore Profiles { get; }
        public ControlViewModel Vm { get; }

        /// <summary>Per-path mcRG gains the inspector seam fabricates; null = profile has none.</summary>
        public Func<string, RgbGainAdjustment?>? InspectionGains { get; set; }
        /// <summary>
        /// Per-path provenance token the seam fabricates. Default (null func): gains-bearing
        /// inspections carry the currently selected monitor's own token, matching what a real
        /// v2 file generated for that monitor would report.
        /// </summary>
        public Func<string, string?>? InspectionOrigin { get; set; }
        public string? PromptResult { get; set; } = "MonitorControl-RGB-test.icc";
        public bool ConfirmDeleteResult { get; set; } = true;
        public bool PromptCalled { get; private set; }
        public bool ConfirmDeleteCalled { get; private set; }
        public int InspectorCalls => Volatile.Read(ref _inspectorCalls);

        public VmHarness(
            Action<FakeColorProfileService>? configureColorService = null,
            IAppearanceSettingsApplier? appearanceApplier = null,
            IReadOnlyList<MonitorProfile>? seedProfiles = null,
            IReadOnlyList<MonitorDescriptor>? monitors = null)
        {
            _directory = Path.Combine(Path.GetTempPath(), "freeosd-color-tests-" + Guid.NewGuid().ToString("N"));
            configureColorService?.Invoke(ColorService);

            Profiles = new ProfileStore(Path.Combine(_directory, "Profiles"));
            foreach (var profile in seedProfiles ?? [])
                Profiles.SaveAsync(profile).GetAwaiter().GetResult();

            var backend = new FakeMonitorBackend(monitors ??
            [
                new MonitorDescriptor(new MonitorId(SlotA), "DELL U2415", ConnectionDescription: DisplayA),
                new MonitorDescriptor(new MonitorId(SlotB), "Mi Monitor", ConnectionDescription: DisplayB)
            ]);
            Vm = new ControlViewModel(
                backend,
                displaySettingsBackend: DisplaySettings,
                profileStore: Profiles,
                curveStore: new CurveSettingsStore(Path.Combine(_directory, "Curves")),
                automationRuleStore: new AutomationRuleStore(Path.Combine(_directory, "automation-rules.json")),
                displayColorProfileService: ColorService,
                appearanceApplier: appearanceApplier);
            // Short (but not zero) debounce: synchronous slider writes must cancel each other,
            // and a zero delay would let the preview run between two setter calls.
            Vm.RgbPreviewDelayForTests = TimeSpan.FromMilliseconds(150);
            Vm.InspectColorProfileForTests = path =>
            {
                Interlocked.Increment(ref _inspectorCalls);
                var gains = InspectionGains?.Invoke(path);
                // An explicitly set InspectionOrigin may deliberately return null (unprovenanced);
                // only the unset default falls back to the selected monitor's own token.
                var origin = InspectionOrigin is not null
                    ? InspectionOrigin(path)
                    : gains is null ? null : MonitorColorIdentity.Hash16(Vm.SelectedMonitor!.Id);
                return MakeInspection(path, gains, origin);
            };
            Vm.PromptRgbProfileFileNameAsync = _ =>
            {
                PromptCalled = true;
                return Task.FromResult(PromptResult);
            };
            Vm.PickDisplayColorProfileFileAsync = () => Task.FromResult<string?>(@"C:/fake-color/imported.icc");
            Vm.ConfirmGeneratedRgbProfileDeletionAsync = _ =>
            {
                ConfirmDeleteCalled = true;
                return Task.FromResult(ConfirmDeleteResult);
            };
        }

        public void ResetCounters()
        {
            ColorService.ResetCounts();
            Volatile.Write(ref _inspectorCalls, 0);
            PromptCalled = false;
            ConfirmDeleteCalled = false;
        }

        public async Task InitializeAsync()
        {
            await Vm.InitializeAsync();
            await Vm.ProfilesAndAutomationLoadsForTests;
            await WaitForColorIdleAsync();
        }

        public async Task WaitForColorIdleAsync()
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                var load = Vm.ColorLoadForTests;
                var inspection = Vm.ColorInspectionForTests;
                if (load.IsCompleted && inspection.IsCompleted && !Vm.IsLoading) return;
                await Task.Delay(25);
            }
            throw new InvalidOperationException("Timed out waiting for the color load/inspection to settle.");
        }

        public async Task WaitForAsync(Func<bool> condition, string what)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                if (condition()) return;
                await Task.Delay(25);
            }
            throw new InvalidOperationException($"Timed out waiting for: {what}");
        }

        public void SelectMonitor(string slotId) =>
            Vm.SelectedMonitor = Vm.Monitors.First(monitor => monitor.Id.Value == slotId);

        public DisplayColorProfile ProfileOnPage(string fileName) =>
            Vm.DisplayColorProfiles.First(profile => profile.Name == fileName);

        public void Dispose()
        {
            Vm.Dispose();
            try { Directory.Delete(_directory, recursive: true); } catch (IOException) { }
        }
    }

    private static void Exec(ICommand command) => command.Execute(null);

    /// <summary>Pins the first base candidate so a manual RGB apply has a derivation base
    /// (the page command is disabled until one is picked; see CanSelectRgbBaseProfile).</summary>
    private static void SelectFirstBaseCandidate(VmHarness harness)
    {
        var candidate = harness.Vm.RgbBaseProfiles.FirstOrDefault();
        Check.True(candidate is not null, "expected at least one base candidate after load");
        harness.Vm.SelectedRgbBaseProfile = candidate;
    }

    private static void ConfigureTwoProfiles(FakeColorProfileService service)
    {
        service.ProfilesByDisplay[FakeColorProfileService.KeyOf(SlotA, DisplayA)] =
        [
            Profile("srgb.icc", true),
            Profile("other.icc", false)
        ];
        service.ActiveByDisplay[FakeColorProfileService.KeyOf(SlotA, DisplayA)] = @"C:/fake-color/srgb.icc";
        service.ProfilesByDisplay[FakeColorProfileService.KeyOf(SlotB, DisplayB)] =
        [
            Profile("b-only.icc", true)
        ];
        service.ActiveByDisplay[FakeColorProfileService.KeyOf(SlotB, DisplayB)] = @"C:/fake-color/b-only.icc";
    }

    // --- Tests ----------------------------------------------------------------

    /// <summary>Initial load lists the display's profiles and selects the active one; supported pipeline allows RGB apply.</summary>
    public static async Task LoadSelectsActiveProfile()
    {
        using var harness = new VmHarness(ConfigureTwoProfiles);
        await harness.InitializeAsync();

        Check.Equal(2, harness.Vm.DisplayColorProfiles.Count);
        Check.Equal(@"C:/fake-color/srgb.icc", harness.Vm.SelectedDisplayColorProfile!.Path);
        Check.True(harness.Vm.IsDisplayColorProfileSupported);
        Check.False(harness.Vm.ApplyRgbAdjustmentCommand.CanExecute(null),
            "manual RGB apply stays disabled until a derivation base is picked");
        SelectFirstBaseCandidate(harness);
        Check.True(harness.Vm.ApplyRgbAdjustmentCommand.CanExecute(null),
            "supported VCGT + calibration loader + no HDR + picked base should allow RGB apply");
    }

    /// <summary>A display with no associated profiles loads an empty list and no selection.</summary>
    public static async Task EmptyProfileListLeavesSelectionNull()
    {
        using var harness = new VmHarness(service => ConfigureTwoProfiles(service));
        harness.ColorService.ProfilesByDisplay[FakeColorProfileService.KeyOf(SlotA, DisplayA)] = [];
        harness.ColorService.ActiveByDisplay[FakeColorProfileService.KeyOf(SlotA, DisplayA)] = null;
        await harness.InitializeAsync();

        Check.Equal(0, harness.Vm.DisplayColorProfiles.Count);
        Check.True(harness.Vm.SelectedDisplayColorProfile is null);
    }

    /// <summary>Without VCGT support the RGB apply command stays disabled after load.</summary>
    public static async Task PipelineWithoutVcgtGatesApplyRgb()
    {
        using var harness = new VmHarness(service =>
        {
            ConfigureTwoProfiles(service);
            service.PipelineCapabilities = Capabilities(vcgt: false);
        });
        await harness.InitializeAsync();

        Check.False(harness.Vm.ApplyRgbAdjustmentCommand.CanExecute(null));
    }

    /// <summary>An unsupported platform service loads nothing and reports no support.</summary>
    public static async Task UnsupportedServiceLoadsNothing()
    {
        using var harness = new VmHarness(service =>
        {
            ConfigureTwoProfiles(service);
            service.IsSupported = false;
        });
        await harness.InitializeAsync();

        Check.False(harness.Vm.IsDisplayColorProfileSupported);
        Check.Equal(0, harness.Vm.DisplayColorProfiles.Count);
        Check.True(harness.Vm.SelectedDisplayColorProfile is null);
    }

    /// <summary>Three rapid slider writes debounce into exactly one preview carrying the latest triple.</summary>
    public static async Task SliderDragDebouncesToSinglePreview()
    {
        using var harness = new VmHarness(ConfigureTwoProfiles);
        await harness.InitializeAsync();
        harness.ResetCounters();

        harness.Vm.RedRgbGainPercent = 80;
        harness.Vm.GreenRgbGainPercent = 90;
        harness.Vm.BlueRgbGainPercent = 110;

        await harness.WaitForAsync(() => harness.ColorService.PreviewCount == 1, "one debounced preview");
        var preview = harness.ColorService.PreviewCallsSnapshot()[0];
        Check.Equal(new RgbGainAdjustment(80, 90, 110), preview.Gains);
        Check.True(harness.Vm.IsRgbAdjustmentPending, "draft differs from the (unknown) applied gains");
    }

    /// <summary>
    /// Inspecting the active profile adopts its mcRG gains into the applied mirror and (when
    /// the draft is not dirty) the draft — through Core setters only, so no preview fires.
    /// Pre-refactor this went through the public slider setters and scheduled a preview as a
    /// side effect; that quirk is the corrected expectation pinned here.
    /// </summary>
    public static async Task InspectionDefaultAdoptsGainsWithoutPreview()
    {
        using var harness = new VmHarness(ConfigureTwoProfiles);
        await harness.InitializeAsync();
        harness.ResetCounters();

        harness.InspectionGains = _ => new RgbGainAdjustment(120, 90, 80);
        harness.Vm.SelectedDisplayColorProfile = harness.ProfileOnPage("other.icc");
        await harness.WaitForColorIdleAsync();
        harness.ResetCounters();
        harness.Vm.SelectedDisplayColorProfile = harness.ProfileOnPage("srgb.icc");
        await harness.WaitForColorIdleAsync();

        Check.Equal(120, harness.Vm.RedRgbGainPercent);
        Check.Equal(90, harness.Vm.GreenRgbGainPercent);
        Check.Equal(80, harness.Vm.BlueRgbGainPercent);
        Check.False(harness.Vm.IsRgbAdjustmentPending);
        await Task.Delay(300); // well past the 150 ms test debounce: still no preview
        Check.Equal(0, harness.ColorService.PreviewCount);
    }

    /// <summary>Inspecting a non-default profile never touches the RGB gains or previews.</summary>
    public static async Task InspectionNonDefaultDoesNotTouchGains()
    {
        using var harness = new VmHarness(ConfigureTwoProfiles);
        await harness.InitializeAsync();
        harness.ResetCounters();

        harness.InspectionGains = _ => new RgbGainAdjustment(120, 90, 80);
        harness.Vm.SelectedDisplayColorProfile = harness.ProfileOnPage("other.icc");
        await harness.WaitForColorIdleAsync();

        Check.Equal(100, harness.Vm.RedRgbGainPercent);
        Check.Equal(0, harness.ColorService.PreviewCount);
    }

    /// <summary>Apply RGB submits the triple once (atomically), adopts it, and the reload readback keeps pending false.</summary>
    public static async Task ApplyRgbWritesOnceAndClearsPending()
    {
        using var harness = new VmHarness(ConfigureTwoProfiles)
        {
            InspectionGains = path => path.Contains("MonitorControl-RGB", StringComparison.OrdinalIgnoreCase)
                ? new RgbGainAdjustment(80, 90, 110)
                : null
        };
        await harness.InitializeAsync();
        harness.ResetCounters();

        harness.Vm.RedRgbGainPercent = 80;
        harness.Vm.GreenRgbGainPercent = 90;
        harness.Vm.BlueRgbGainPercent = 110;
        SelectFirstBaseCandidate(harness);
        Exec(harness.Vm.ApplyRgbAdjustmentCommand);

        await harness.WaitForAsync(() => harness.ColorService.AppliedRgbCount == 1, "one atomic RGB apply");
        var applied = harness.ColorService.AppliedRgbSnapshot()[0];
        Check.Equal(new RgbGainAdjustment(80, 90, 110), applied.Gains);
        Check.Equal("MonitorControl-RGB-test.icc", applied.FileName);

        await harness.WaitForColorIdleAsync();
        Check.False(harness.Vm.IsRgbAdjustmentPending);
        Check.Equal(80, harness.Vm.RedRgbGainPercent);
    }

    /// <summary>Without a picked derivation base the manual apply command is disabled and writes nothing.</summary>
    public static async Task ManualApplyWithoutPickedBaseWritesNothing()
    {
        using var harness = new VmHarness(ConfigureTwoProfiles);
        await harness.InitializeAsync();
        harness.ResetCounters();

        Check.Equal(2, harness.Vm.RgbBaseProfiles.Count);
        Check.False(harness.Vm.HasSelectedRgbBaseProfile);
        Check.False(harness.Vm.ApplyRgbAdjustmentCommand.CanExecute(null));
        Exec(harness.Vm.ApplyRgbAdjustmentCommand);
        await Task.Delay(200);

        Check.Equal(0, harness.ColorService.AppliedRgbCount);
        Check.Equal(0, harness.ColorService.DefaultNameRequestsSnapshot().Count);
    }

    /// <summary>The picked base travels to both the default-name lookup and the platform apply.</summary>
    public static async Task ManualApplyPassesPickedBaseThrough()
    {
        using var harness = new VmHarness(ConfigureTwoProfiles);
        await harness.InitializeAsync();
        harness.ResetCounters();

        var picked = harness.Vm.RgbBaseProfiles.First(profile => profile.Name == "other.icc");
        harness.Vm.SelectedRgbBaseProfile = picked;
        Check.True(harness.Vm.HasSelectedRgbBaseProfile);
        harness.Vm.RedRgbGainPercent = 80;
        Exec(harness.Vm.ApplyRgbAdjustmentCommand);

        await harness.WaitForAsync(() => harness.ColorService.AppliedRgbCount == 1, "one atomic RGB apply");
        var defaultNameRequest = harness.ColorService.DefaultNameRequestsSnapshot()[0];
        Check.Equal(picked.Path, defaultNameRequest.BaseProfilePath);
        var applied = harness.ColorService.AppliedRgbSnapshot()[0];
        Check.Equal(picked.Path, applied.BaseProfilePath);
    }

    /// <summary>Switching monitors clears the base pick; switching back starts unpicked again.</summary>
    public static async Task BaseSelectionClearedOnMonitorSwitch()
    {
        using var harness = new VmHarness(ConfigureTwoProfiles);
        await harness.InitializeAsync();
        SelectFirstBaseCandidate(harness);
        Check.True(harness.Vm.HasSelectedRgbBaseProfile);

        harness.SelectMonitor(SlotB);
        await harness.WaitForColorIdleAsync();
        Check.Equal(1, harness.Vm.RgbBaseProfiles.Count);
        Check.False(harness.Vm.HasSelectedRgbBaseProfile);
        Check.True(harness.Vm.SelectedRgbBaseProfile is null);

        harness.SelectMonitor(SlotA);
        await harness.WaitForColorIdleAsync();
        Check.Equal(2, harness.Vm.RgbBaseProfiles.Count);
        Check.False(harness.Vm.HasSelectedRgbBaseProfile);
    }

    /// <summary>Cancelling the filename prompt writes nothing.</summary>
    public static async Task ApplyRgbPromptCancelWritesNothing()
    {
        using var harness = new VmHarness(ConfigureTwoProfiles) { PromptResult = null };
        await harness.InitializeAsync();
        harness.ResetCounters();

        harness.Vm.RedRgbGainPercent = 80;
        SelectFirstBaseCandidate(harness);
        Exec(harness.Vm.ApplyRgbAdjustmentCommand);

        await harness.WaitForAsync(() => harness.PromptCalled, "filename prompt shown");
        await Task.Delay(300);
        Check.Equal(0, harness.ColorService.AppliedRgbCount);
    }

    /// <summary>Delete gate: only a freeOSD-generated, non-default profile of the selected monitor can be deleted.</summary>
    public static async Task DeleteGateMatrix()
    {
        using var harness = new VmHarness(service =>
        {
            ConfigureTwoProfiles(service);
            service.ProfilesByDisplay[FakeColorProfileService.KeyOf(SlotA, DisplayA)] =
            [
                Profile("srgb.icc", true),
                Profile("MonitorControl-RGB-old.icc", false),
                Profile("other.icc", false)
            ];
        });
        await harness.InitializeAsync();

        harness.Vm.SelectedDisplayColorProfile = harness.ProfileOnPage("MonitorControl-RGB-old.icc");
        Check.True(harness.Vm.CanDeleteSelectedGeneratedRgbProfile);
        harness.Vm.SelectedDisplayColorProfile = harness.ProfileOnPage("srgb.icc");
        Check.False(harness.Vm.CanDeleteSelectedGeneratedRgbProfile, "the active/default profile is protected");
        harness.Vm.SelectedDisplayColorProfile = harness.ProfileOnPage("other.icc");
        Check.True(harness.Vm.CanDeleteSelectedGeneratedRgbProfile,
            "plain imported profiles are deletable too");
    }

    /// <summary>Declining the delete confirmation deletes nothing; confirming deletes exactly the selected generated profile.</summary>
    public static async Task DeleteConfirmDeclinedNoOpsAndConfirmedDeletes()
    {
        using var harness = new VmHarness(service =>
        {
            ConfigureTwoProfiles(service);
            service.ProfilesByDisplay[FakeColorProfileService.KeyOf(SlotA, DisplayA)] =
            [
                Profile("srgb.icc", true),
                Profile("MonitorControl-RGB-old.icc", false)
            ];
        });
        await harness.InitializeAsync();
        harness.Vm.SelectedDisplayColorProfile = harness.ProfileOnPage("MonitorControl-RGB-old.icc");

        harness.ConfirmDeleteResult = false;
        Exec(harness.Vm.DeleteGeneratedRgbProfileCommand);
        await harness.WaitForAsync(() => harness.ConfirmDeleteCalled, "delete confirmation shown");
        await Task.Delay(300);
        Check.Equal(0, harness.ColorService.DeletedCount);

        harness.ConfirmDeleteResult = true;
        Exec(harness.Vm.DeleteGeneratedRgbProfileCommand);
        await harness.WaitForAsync(() => harness.ColorService.DeletedCount == 1, "generated profile deleted");
        await harness.WaitForColorIdleAsync();
        Check.True(harness.Vm.DisplayColorProfiles.All(profile => profile.Name != "MonitorControl-RGB-old.icc"));
    }

    /// <summary>List rows mirror the snapshot: names/default flags match, delete eligibility is
    /// per row (own generated non-default deletable; default and plain profiles protected).</summary>
    public static async Task ProfileRowsMirrorSnapshotAndDeleteGates()
    {
        using var harness = new VmHarness(service =>
        {
            ConfigureTwoProfiles(service);
            service.ProfilesByDisplay[FakeColorProfileService.KeyOf(SlotA, DisplayA)] =
            [
                Profile("srgb.icc", true),
                Profile("MonitorControl-RGB-old.icc", false),
                Profile("other.icc", false)
            ];
        });
        await harness.InitializeAsync();

        Check.Equal(3, harness.Vm.DisplayColorProfileRows.Count);
        var defaultRow = harness.Vm.DisplayColorProfileRows.First(row => row.Name == "srgb.icc");
        Check.True(defaultRow.IsDefault);
        Check.False(defaultRow.CanDelete, "the active/default profile is protected");
        Check.True(harness.Vm.DisplayColorProfileRows.First(row => row.Name == "MonitorControl-RGB-old.icc").CanDelete);
        Check.True(harness.Vm.DisplayColorProfileRows.First(row => row.Name == "other.icc").CanDelete,
            "plain imported profiles are deletable too");
        Check.True(harness.Vm.DisplayColorProfileRows.All(row => row.CanApply));
    }

    /// <summary>A row's Apply button applies that row's profile even when another profile is
    /// selected; the row selection mirror follows SelectedDisplayColorProfile both ways.</summary>
    public static async Task RowApplyTargetsRowProfileAndSelectionMirrors()
    {
        using var harness = new VmHarness(ConfigureTwoProfiles);
        await harness.InitializeAsync();
        harness.ResetCounters();

        // Load selected the active srgb.icc; the row mirror reflects it.
        Check.Equal("srgb.icc", harness.Vm.SelectedDisplayColorProfileRow?.Name);

        // Picking a row routes through the profile intent setter.
        var otherRow = harness.Vm.DisplayColorProfileRows.First(row => row.Name == "other.icc");
        harness.Vm.SelectedDisplayColorProfileRow = otherRow;
        Check.Equal(@"C:/fake-color/other.icc", harness.Vm.SelectedDisplayColorProfile!.Path);

        // Row Apply with an explicit parameter applies srgb.icc, not the selection (other.icc).
        var srgbProfile = harness.ProfileOnPage("srgb.icc");
        harness.Vm.ApplyDisplayColorProfileCommand.Execute(srgbProfile);
        await harness.WaitForAsync(() => harness.ColorService.AppliedProfileCount == 1, "row profile applied");
        Check.Equal(srgbProfile.Path, harness.ColorService.AppliedProfilesSnapshot()[0].Path);
    }

    /// <summary>A row's Delete button deletes that row's generated profile while a different
    /// profile is selected (the explicit target is not aborted by the selection).</summary>
    public static async Task RowDeleteTargetsRowProfileWhileAnotherSelected()
    {
        using var harness = new VmHarness(service =>
        {
            ConfigureTwoProfiles(service);
            service.ProfilesByDisplay[FakeColorProfileService.KeyOf(SlotA, DisplayA)] =
            [
                Profile("srgb.icc", true),
                Profile("MonitorControl-RGB-old.icc", false)
            ];
        });
        await harness.InitializeAsync();
        harness.ResetCounters();

        // srgb.icc stays selected (active); delete targets the generated row explicitly.
        Check.Equal("srgb.icc", harness.Vm.SelectedDisplayColorProfile?.Name);
        var generatedProfile = harness.ProfileOnPage("MonitorControl-RGB-old.icc");
        harness.Vm.DeleteGeneratedRgbProfileCommand.Execute(generatedProfile);

        await harness.WaitForAsync(() => harness.ColorService.DeletedCount == 1, "row generated profile deleted");
        Check.Equal(generatedProfile.Path, harness.ColorService.DeletedProfilesSnapshot()[0].Path);
        await harness.WaitForColorIdleAsync();
        Check.True(harness.Vm.DisplayColorProfiles.All(profile => profile.Name != "MonitorControl-RGB-old.icc"));
    }

    /// <summary>
    /// Switching monitors restores the pending preview ramp AND resets the color state —
    /// the previous monitor's draft must not survive under the new monitor's name.
    /// Pre-refactor the draft (80) stayed on screen; that quirk is corrected here.
    /// </summary>
    public static async Task MonitorSwitchRestoresPreviewAndResetsDraft()
    {
        using var harness = new VmHarness(ConfigureTwoProfiles);
        await harness.InitializeAsync();
        harness.ResetCounters();

        harness.Vm.RedRgbGainPercent = 80;
        await harness.WaitForAsync(() => harness.ColorService.PreviewCount == 1, "preview on display A");

        harness.SelectMonitor(SlotB);
        await harness.WaitForAsync(
            () => harness.ColorService.RestorePreviewSnapshot().Contains(DisplayA),
            "preview ramp restored for display A on switch");
        await harness.WaitForColorIdleAsync();

        Check.Equal("b-only.icc", harness.Vm.DisplayColorProfiles.Single().Name);
        // Corrected: display A's draft was reset on switch (and B's inspection found no gains).
        Check.Equal(100, harness.Vm.RedRgbGainPercent);
    }

    /// <summary>Reset returns all channels to neutral and previews the neutral ramp once.</summary>
    public static async Task ResetRestoresNeutralAndPreviews()
    {
        using var harness = new VmHarness(ConfigureTwoProfiles);
        await harness.InitializeAsync();
        harness.ResetCounters();

        harness.Vm.RedRgbGainPercent = 80;
        harness.Vm.GreenRgbGainPercent = 90;
        harness.Vm.BlueRgbGainPercent = 110;
        await harness.WaitForAsync(() => harness.ColorService.PreviewCount == 1, "preview of dragged gains");

        Exec(harness.Vm.ResetRgbAdjustmentCommand);
        Check.Equal(100, harness.Vm.RedRgbGainPercent);
        Check.Equal(100, harness.Vm.GreenRgbGainPercent);
        Check.Equal(100, harness.Vm.BlueRgbGainPercent);

        await harness.WaitForAsync(() => harness.ColorService.PreviewCount >= 2, "neutral preview after reset");
        Check.Equal(RgbGainAdjustment.Neutral, harness.ColorService.PreviewCallsSnapshot().Last().Gains);
    }

    // --- Post-refactor regression checks ---------------------------------------

    /// <summary>A load that completes after the user switched away must not overwrite the new monitor's state.</summary>
    public static async Task StaleLoadIgnoredAfterMonitorSwitch()
    {
        using var harness = new VmHarness(ConfigureTwoProfiles);
        await harness.InitializeAsync();

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.ColorService.GetProfilesGate = target =>
        {
            if (target.DisplayName == DisplayA) { entered.TrySetResult(); return gate.Task; }
            return Task.CompletedTask;
        };

        harness.SelectMonitor(SlotB);
        await harness.WaitForColorIdleAsync();
        harness.SelectMonitor(SlotA);
        await harness.WaitForAsync(() => entered.Task.IsCompleted, "display A load entered the gate");
        harness.SelectMonitor(SlotB);
        await harness.WaitForColorIdleAsync();

        gate.SetResult();
        await Task.Delay(400);

        Check.Equal(SlotB, harness.Vm.SelectedMonitor!.Id.Value);
        Check.Equal("b-only.icc", harness.Vm.DisplayColorProfiles.Single().Name);
        Check.Equal(@"C:/fake-color/b-only.icc", harness.Vm.SelectedDisplayColorProfile!.Path);
    }

    /// <summary>Rapid A→B→A switching converges to the last load; the superseded first A load is dropped when released.</summary>
    public static async Task RapidSwitchABAConvergesToLastLoad()
    {
        using var harness = new VmHarness(ConfigureTwoProfiles);
        await harness.InitializeAsync();

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callsA = 0;
        harness.ColorService.GetProfilesGate = target =>
        {
            if (target.DisplayName == DisplayA && Interlocked.Increment(ref callsA) == 1)
            {
                entered.TrySetResult();
                return gate.Task;
            }
            return Task.CompletedTask;
        };

        harness.SelectMonitor(SlotB);
        harness.SelectMonitor(SlotA); // first gated load starts and blocks
        harness.SelectMonitor(SlotB);
        harness.SelectMonitor(SlotA); // final load passes the gate (second A call)

        await harness.WaitForAsync(() => entered.Task.IsCompleted, "first A load entered the gate");
        await harness.WaitForColorIdleAsync();
        gate.SetResult();
        await Task.Delay(400);

        Check.Equal(SlotA, harness.Vm.SelectedMonitor!.Id.Value);
        Check.Equal(2, harness.Vm.DisplayColorProfiles.Count);
        Check.Equal(@"C:/fake-color/srgb.icc", harness.Vm.SelectedDisplayColorProfile!.Path);
    }

    /// <summary>Inspection adopts the applied mirror but never overwrites a dirty (user-dragged) draft.</summary>
    public static async Task InspectionDoesNotClobberDirtyDraft()
    {
        using var harness = new VmHarness(ConfigureTwoProfiles);
        await harness.InitializeAsync();
        harness.ResetCounters();

        harness.Vm.RedRgbGainPercent = 80;
        harness.InspectionGains = _ => new RgbGainAdjustment(120, 90, 80);
        harness.Vm.SelectedDisplayColorProfile = harness.ProfileOnPage("other.icc");
        await harness.WaitForColorIdleAsync();
        harness.Vm.SelectedDisplayColorProfile = harness.ProfileOnPage("srgb.icc");
        await harness.WaitForColorIdleAsync();

        Check.Equal(80, harness.Vm.RedRgbGainPercent);
        Check.Equal(100, harness.Vm.GreenRgbGainPercent);
        Check.Equal(100, harness.Vm.BlueRgbGainPercent);
        Check.True(harness.Vm.IsRgbAdjustmentPending,
            "draft (80/100/100) differs from the adopted applied gains (120/90/80)");
    }

    /// <summary>The switch reset is synchronous in the setter: no stale draft/list/selection is observable afterwards.</summary>
    public static async Task MonitorSwitchResetsColorState()
    {
        using var harness = new VmHarness(ConfigureTwoProfiles);
        await harness.InitializeAsync();

        harness.Vm.RedRgbGainPercent = 80;
        // Block B's load so the synchronous post-switch state is observable deterministically
        // (with instant fakes the whole load could otherwise finish inside the setter).
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.ColorService.GetProfilesGate = target =>
            target.DisplayName == DisplayB ? gate.Task : Task.CompletedTask;
        harness.SelectMonitor(SlotB);

        Check.Equal(100, harness.Vm.RedRgbGainPercent);
        Check.Equal(0, harness.Vm.DisplayColorProfiles.Count);
        Check.True(harness.Vm.SelectedDisplayColorProfile is null);

        gate.SetResult();
        await harness.WaitForColorIdleAsync();
        Check.Equal("b-only.icc", harness.Vm.DisplayColorProfiles.Single().Name);
    }

    /// <summary>Rebuild write-backs are suppressed: a reload inspects exactly once; re-picking the same profile is a no-op.</summary>
    public static async Task WriteBackDuringRefreshDoesNotReinspect()
    {
        using var harness = new VmHarness(ConfigureTwoProfiles);
        await harness.InitializeAsync();
        harness.ResetCounters();

        Exec(harness.Vm.RefreshDisplayColorProfilesCommand);
        await harness.WaitForColorIdleAsync();
        Check.Equal(1, harness.InspectorCalls);
        Check.Equal(0, harness.ColorService.PreviewCount);

        harness.Vm.SelectedDisplayColorProfile = harness.Vm.SelectedDisplayColorProfile;
        harness.Vm.RefreshColorManagementPageState();
        await harness.WaitForColorIdleAsync();
        Check.Equal(1, harness.InspectorCalls);
    }

    /// <summary>Selecting a deletable profile raises the delete-derivation notification from the unified notify.</summary>
    public static async Task DeleteGateFlipsAndNotifies()
    {
        using var harness = new VmHarness(service =>
        {
            ConfigureTwoProfiles(service);
            service.ProfilesByDisplay[FakeColorProfileService.KeyOf(SlotA, DisplayA)] =
            [
                Profile("srgb.icc", true),
                Profile("MonitorControl-RGB-old.icc", false)
            ];
        });
        await harness.InitializeAsync();

        var names = new List<string>();
        harness.Vm.PropertyChanged += (_, args) => { lock (names) names.Add(args.PropertyName ?? ""); };
        harness.Vm.SelectedDisplayColorProfile = harness.ProfileOnPage("MonitorControl-RGB-old.icc");

        Check.True(harness.Vm.CanDeleteSelectedGeneratedRgbProfile);
        lock (names)
        {
            Check.True(names.Contains(nameof(ControlViewModel.CanDeleteSelectedGeneratedRgbProfile)),
                "selection intent must notify the delete derivation");
            Check.True(names.Contains(nameof(ControlViewModel.SelectedDisplayColorProfile)));
        }
    }

    /// <summary>Language switch re-notifies the color statuses/labels by name, not only via the empty broadcast.</summary>
    public static async Task LanguageSwitchRenotifiesColorStatuses()
    {
        using var harness = new VmHarness(ConfigureTwoProfiles, new FakeAppearanceApplier());
        await harness.InitializeAsync();

        var names = new List<string>();
        harness.Vm.PropertyChanged += (_, args) => { lock (names) names.Add(args.PropertyName ?? ""); };
        harness.Vm.SelectedLanguageOption = harness.Vm.LanguageOptions.First(option => option.Language == UiLanguage.English);

        string[] expected =
        [
            nameof(ControlViewModel.DisplayColorProfileStatus),
            nameof(ControlViewModel.DisplayColorProfileInspectionStatus),
            nameof(ControlViewModel.DisplayColorPipelineStatus),
            nameof(ControlViewModel.RgbGainStatus),
            nameof(ControlViewModel.RedRgbGainLabel)
        ];
        lock (names)
        {
            foreach (var name in expected)
                Check.True(names.Contains(name), $"language fan-out must re-notify {name}");
        }

        // Restore the process-wide language for later checks in this run.
        harness.Vm.SelectedLanguageOption = harness.Vm.LanguageOptions.First(option => option.Language == UiLanguage.Chinese);
    }

    /// <summary>Switching monitors while the RGB filename prompt is open aborts the apply: nothing is written.</summary>
    public static async Task MonitorSwitchDuringFilenamePromptAbortsApply()
    {
        using var harness = new VmHarness(ConfigureTwoProfiles);
        await harness.InitializeAsync();
        harness.ResetCounters();

        var promptEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var promptGate = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Vm.PromptRgbProfileFileNameAsync = async _ =>
        {
            promptEntered.TrySetResult();
            return await promptGate.Task;
        };

        harness.Vm.RedRgbGainPercent = 80;
        SelectFirstBaseCandidate(harness);
        Exec(harness.Vm.ApplyRgbAdjustmentCommand);
        await harness.WaitForAsync(() => promptEntered.Task.IsCompleted, "filename prompt opened");

        harness.SelectMonitor(SlotB);
        await harness.WaitForColorIdleAsync();
        promptGate.SetResult("MonitorControl-RGB-test.icc");
        await Task.Delay(400);

        Check.Equal(0, harness.ColorService.AppliedRgbCount);
    }

    /// <summary>The rebuild entry never writes status text: statuses survive a refresh byte-for-byte.</summary>
    public static async Task RefreshDoesNotOverwriteStatusText()
    {
        using var harness = new VmHarness(ConfigureTwoProfiles);
        await harness.InitializeAsync();

        var profileStatus = harness.Vm.DisplayColorProfileStatus;
        var inspectionStatus = harness.Vm.DisplayColorProfileInspectionStatus;
        var pipelineStatus = harness.Vm.DisplayColorPipelineStatus;
        var rgbStatus = harness.Vm.RgbGainStatus;

        harness.Vm.RefreshColorManagementPageState();

        Check.Equal(profileStatus, harness.Vm.DisplayColorProfileStatus);
        Check.Equal(inspectionStatus, harness.Vm.DisplayColorProfileInspectionStatus);
        Check.Equal(pipelineStatus, harness.Vm.DisplayColorPipelineStatus);
        Check.Equal(rgbStatus, harness.Vm.RgbGainStatus);
    }

    // --- Code-review regression checks ------------------------------------------

    /// <summary>Switching monitors mid-submit: the write lands on the old display, but no state is adopted under the new one.</summary>
    public static async Task StaleApplyRgbIgnoredAfterMonitorSwitch()
    {
        using var harness = new VmHarness(ConfigureTwoProfiles)
        {
            InspectionGains = path => path.Contains("MonitorControl-RGB", StringComparison.OrdinalIgnoreCase)
                ? new RgbGainAdjustment(80, 90, 110)
                : null
        };
        await harness.InitializeAsync();
        harness.ResetCounters();

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.ColorService.ApplyRgbGate = async () =>
        {
            entered.TrySetResult();
            await gate.Task;
        };

        harness.Vm.RedRgbGainPercent = 80;
        harness.Vm.GreenRgbGainPercent = 90;
        harness.Vm.BlueRgbGainPercent = 110;
        SelectFirstBaseCandidate(harness);
        Exec(harness.Vm.ApplyRgbAdjustmentCommand);
        await harness.WaitForAsync(() => entered.Task.IsCompleted, "RGB apply entered the service");

        harness.SelectMonitor(SlotB);
        await harness.WaitForColorIdleAsync();
        gate.SetResult();

        await harness.WaitForAsync(() => harness.Vm.ColorApplyForTests.IsCompleted, "apply flow finished");

        Check.Equal(100, harness.Vm.RedRgbGainPercent);
        Check.Equal(100, harness.Vm.GreenRgbGainPercent);
        Check.Equal(100, harness.Vm.BlueRgbGainPercent);
        Check.False(harness.Vm.RgbGainStatus.Contains("R 80%", StringComparison.Ordinal),
            "display A's apply result must not be adopted under display B");
    }

    /// <summary>Dragging during the submit keeps the draft dirty, so the post-apply inspection cannot clobber the newer draft.</summary>
    public static async Task ApplyRgbKeepsDirtyDraftMovedDuringSubmit()
    {
        using var harness = new VmHarness(ConfigureTwoProfiles)
        {
            InspectionGains = path => path.Contains("MonitorControl-RGB", StringComparison.OrdinalIgnoreCase)
                ? new RgbGainAdjustment(80, 90, 110)
                : null
        };
        await harness.InitializeAsync();
        harness.ResetCounters();

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.ColorService.ApplyRgbGate = async () =>
        {
            entered.TrySetResult();
            await gate.Task;
        };

        harness.Vm.RedRgbGainPercent = 80;
        harness.Vm.GreenRgbGainPercent = 90;
        harness.Vm.BlueRgbGainPercent = 110;
        SelectFirstBaseCandidate(harness);
        Exec(harness.Vm.ApplyRgbAdjustmentCommand);
        await harness.WaitForAsync(() => entered.Task.IsCompleted, "RGB apply entered the service");

        harness.Vm.RedRgbGainPercent = 95;
        gate.SetResult();

        await harness.WaitForAsync(() => harness.ColorService.AppliedRgbCount == 1, "RGB apply completed");
        await harness.WaitForColorIdleAsync();

        Check.Equal(95, harness.Vm.RedRgbGainPercent);
        Check.True(harness.Vm.IsRgbAdjustmentPending, "the moved draft differs from the applied gains");
    }

    /// <summary>A null selection write-back (collection-swap artifact) never clears the installed selection.</summary>
    public static async Task NullSelectionWriteBackIgnoredAfterRefresh()
    {
        using var harness = new VmHarness(ConfigureTwoProfiles);
        await harness.InitializeAsync();
        harness.ResetCounters();

        harness.Vm.SelectedDisplayColorProfile = null;

        Check.Equal(@"C:/fake-color/srgb.icc", harness.Vm.SelectedDisplayColorProfile!.Path);
        Check.Equal(0, harness.InspectorCalls);
    }

    /// <summary>A user pick made while a load is in flight survives that load's final refresh.</summary>
    public static async Task LoadPreservesUserSelectionMadeDuringLoad()
    {
        using var harness = new VmHarness(ConfigureTwoProfiles);
        await harness.InitializeAsync();
        harness.ResetCounters();

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.ColorService.GetProfilesGate = target =>
        {
            if (target.DisplayName == DisplayA)
            {
                entered.TrySetResult();
                return gate.Task;
            }
            return Task.CompletedTask;
        };

        Exec(harness.Vm.RefreshDisplayColorProfilesCommand);
        await harness.WaitForAsync(() => entered.Task.IsCompleted, "reload entered the gate");
        harness.Vm.SelectedDisplayColorProfile = harness.ProfileOnPage("other.icc");
        await harness.Vm.ColorInspectionForTests;

        gate.SetResult();
        await harness.WaitForColorIdleAsync();

        Check.Equal(@"C:/fake-color/other.icc", harness.Vm.SelectedDisplayColorProfile!.Path);
    }

    /// <summary>Two monitors sharing one display name: an Id change alone still resets the color state.</summary>
    public static async Task SameDisplayNameMonitorSwitchResetsColorState()
    {
        using var harness = new VmHarness(
            service =>
            {
                service.ProfilesByDisplay[FakeColorProfileService.KeyOf(SlotA, DisplayA)] =
                [
                    Profile("srgb.icc", true),
                    Profile("other.icc", false)
                ];
                service.ActiveByDisplay[FakeColorProfileService.KeyOf(SlotA, DisplayA)] = @"C:/fake-color/srgb.icc";
                service.ProfilesByDisplay[FakeColorProfileService.KeyOf(SlotB, DisplayA)] =
                [
                    Profile("srgb.icc", true),
                    Profile("other.icc", false)
                ];
                service.ActiveByDisplay[FakeColorProfileService.KeyOf(SlotB, DisplayA)] = @"C:/fake-color/srgb.icc";
            },
            monitors:
            [
                new MonitorDescriptor(new MonitorId(SlotA), "DELL U2415", ConnectionDescription: DisplayA),
                new MonitorDescriptor(new MonitorId(SlotB), "Mi Monitor", ConnectionDescription: DisplayA)
            ]);
        await harness.InitializeAsync();

        harness.Vm.RedRgbGainPercent = 80;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.ColorService.GetProfilesGate = _ => gate.Task;
        harness.SelectMonitor(SlotB);

        Check.Equal(100, harness.Vm.RedRgbGainPercent);
        Check.Equal(0, harness.Vm.DisplayColorProfiles.Count);

        gate.SetResult();
        await harness.WaitForColorIdleAsync();
        Check.Equal(SlotB, harness.Vm.SelectedMonitor!.Id.Value);
        Check.Equal(@"C:/fake-color/srgb.icc", harness.Vm.SelectedDisplayColorProfile!.Path);
    }

    /// <summary>Preset apply schedules its one preview only when the adopted gains differ from the previous draft.</summary>
    public static async Task PresetApplySchedulesPreviewOnlyWhenGainsChange()
    {
        var seed = new MonitorProfile(
            ProfileStore.CurrentSchemaVersion, "RGBPreset", DateTimeOffset.UnixEpoch, SlotA,
            new Dictionary<byte, uint>(), new Dictionary<string, IdentifiedControlMetadata>(),
            RgbGainAdjustment: new RgbGainAdjustment(80, 90, 110));
        using var harness = new VmHarness(ConfigureTwoProfiles, seedProfiles: [seed]);
        await harness.InitializeAsync();
        Check.Equal("RGBPreset", harness.Vm.SelectedProfile?.Name);
        SelectFirstBaseCandidate(harness);
        harness.ResetCounters();

        // Draft is neutral (100s): gains change -> exactly the adopted preview fires.
        Exec(harness.Vm.ApplyProfileCommand);
        await harness.WaitForAsync(() => harness.ColorService.AppliedRgbCount == 1, "preset RGB written");
        await harness.WaitForAsync(() => harness.ColorService.PreviewCount >= 1, "preview after gain change");
        Check.Equal(80, harness.Vm.RedRgbGainPercent);

        // Draft now equals the preset gains: re-applying schedules no preview.
        harness.ResetCounters();
        Exec(harness.Vm.ApplyProfileCommand);
        await Task.Delay(700);
        Check.Equal(0, harness.ColorService.PreviewCount);
    }

    // --- Second review round ---------------------------------------------------

    /// <summary>The load status text is written at the publish point only — never ahead of the visible list during slow stages.</summary>
    public static async Task LoadStatusWrittenOnlyAtPublishPoint()
    {
        using var harness = new VmHarness(ConfigureTwoProfiles);
        await harness.InitializeAsync();
        var statusBefore = harness.Vm.DisplayColorProfileStatus;

        harness.ColorService.ProfilesByDisplay[FakeColorProfileService.KeyOf(SlotA, DisplayA)] =
        [
            Profile("srgb.icc", true),
            Profile("other.icc", false),
            Profile("third.icc", false)
        ];
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.ColorService.PipelineGate = async () =>
        {
            entered.TrySetResult();
            await gate.Task;
        };

        Exec(harness.Vm.RefreshDisplayColorProfilesCommand);
        await harness.WaitForAsync(() => entered.Task.IsCompleted, "pipeline query entered");

        Check.Equal(statusBefore, harness.Vm.DisplayColorProfileStatus);
        Check.Equal(2, harness.Vm.DisplayColorProfiles.Count);

        gate.SetResult();
        await harness.WaitForColorIdleAsync();
        Check.Equal(3, harness.Vm.DisplayColorProfiles.Count);
        Check.False(statusBefore == harness.Vm.DisplayColorProfileStatus,
            "status text must move to the new snapshot only at the publish point");
    }

    /// <summary>A superseded inspection restores the default inspection status instead of leaving "checking…" forever.</summary>
    public static async Task InspectionStaleCompletionRestoresDefaultStatus()
    {
        using var harness = new VmHarness(ConfigureTwoProfiles);
        await harness.InitializeAsync();

        var otherPath = @"C:/fake-color/other.icc";
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new ManualResetEventSlim(false);
        harness.Vm.InspectColorProfileForTests = path =>
        {
            if (path == otherPath)
            {
                entered.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(30));
            }
            return MakeInspection(path, null);
        };

        harness.Vm.SelectedDisplayColorProfile = harness.ProfileOnPage("other.icc");
        await harness.WaitForAsync(() => entered.Task.IsCompleted, "inspection entered");
        Check.True(harness.Vm.DisplayColorProfileInspectionStatus.Contains("正在只读检查", StringComparison.Ordinal));

        // The display now reports no profiles: the pick is superseded by an empty load.
        harness.ColorService.ProfilesByDisplay[FakeColorProfileService.KeyOf(SlotA, DisplayA)] = [];
        harness.ColorService.ActiveByDisplay[FakeColorProfileService.KeyOf(SlotA, DisplayA)] = null;
        Exec(harness.Vm.RefreshDisplayColorProfilesCommand);
        await harness.WaitForAsync(() => harness.Vm.DisplayColorProfiles.Count == 0, "empty snapshot published");

        release.Set();
        await harness.Vm.ColorInspectionForTests;
        await harness.WaitForColorIdleAsync();

        Check.True(harness.Vm.DisplayColorProfileInspectionStatus.Contains("选择配置文件后", StringComparison.Ordinal),
            "stale inspection must restore the default status when nothing superseded it");
    }

    /// <summary>An off-list selection write-back landing on the reset (empty) page is ignored, not recorded as a user pick.</summary>
    public static async Task StaleSelectionWriteBackIgnoredOnEmptyPage()
    {
        using var harness = new VmHarness(ConfigureTwoProfiles);
        await harness.InitializeAsync();
        var profileFromA = harness.Vm.SelectedDisplayColorProfile!;
        harness.ResetCounters();

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.ColorService.GetProfilesGate = target => target.DisplayName == DisplayB ? gate.Task : Task.CompletedTask;
        harness.SelectMonitor(SlotB);

        harness.Vm.SelectedDisplayColorProfile = profileFromA;
        await Task.Delay(200);
        Check.True(harness.Vm.SelectedDisplayColorProfile is null);
        Check.Equal(0, harness.InspectorCalls);

        gate.SetResult();
        await harness.WaitForColorIdleAsync();
        Check.Equal(@"C:/fake-color/b-only.icc", harness.Vm.SelectedDisplayColorProfile!.Path);
    }

    /// <summary>Restoring the old display's preview during a switch never writes its failure text under the new display.</summary>
    public static async Task RestorePreviewFailureDoesNotWriteUnderNewMonitor()
    {
        using var harness = new VmHarness(ConfigureTwoProfiles);
        await harness.InitializeAsync();
        harness.ResetCounters();

        harness.Vm.RedRgbGainPercent = 80;
        await harness.WaitForAsync(() => harness.ColorService.PreviewCount == 1, "preview on display A");

        harness.ColorService.RestorePreviewFailure = new InvalidOperationException("simulated restore failure");
        harness.SelectMonitor(SlotB);

        await harness.WaitForAsync(() => harness.ColorService.RestorePreviewAttempts >= 1, "preview restore attempted");
        await harness.WaitForColorIdleAsync();
        await Task.Delay(200);

        Check.False(harness.Vm.RgbGainStatus.Contains("恢复临时 RGB 预览失败", StringComparison.Ordinal));
    }

    /// <summary>Dragging back to the captured gains during submit: success cancels the pending debounce, so no preview fires after.</summary>
    public static async Task ApplyRgbSuccessCancelsPendingPreviewWhenDraftBackAtSnapshot()
    {
        using var harness = new VmHarness(ConfigureTwoProfiles)
        {
            InspectionGains = path => path.Contains("MonitorControl-RGB", StringComparison.OrdinalIgnoreCase)
                ? new RgbGainAdjustment(80, 90, 110)
                : null
        };
        await harness.InitializeAsync();
        harness.ResetCounters();

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.ColorService.ApplyRgbGate = async () =>
        {
            entered.TrySetResult();
            await gate.Task;
        };

        harness.Vm.RedRgbGainPercent = 80;
        harness.Vm.GreenRgbGainPercent = 90;
        harness.Vm.BlueRgbGainPercent = 110;
        SelectFirstBaseCandidate(harness);
        Exec(harness.Vm.ApplyRgbAdjustmentCommand);
        await harness.WaitForAsync(() => entered.Task.IsCompleted, "RGB apply entered the service");

        harness.Vm.RedRgbGainPercent = 95;
        harness.Vm.RedRgbGainPercent = 80;
        gate.SetResult();

        await harness.WaitForAsync(() => harness.Vm.ColorApplyForTests.IsCompleted, "apply flow finished");
        await harness.WaitForColorIdleAsync();
        await Task.Delay(400);

        Check.Equal(0, harness.ColorService.PreviewCount);
        Check.False(harness.Vm.IsRgbAdjustmentPending);
    }

    // --- Monitor isolation (provenance) ------------------------------------------

    /// <summary>A generated profile belonging to another monitor is never adopted as this monitor's applied state.</summary>
    public static async Task InspectionOriginMismatchDoesNotAdoptGains()
    {
        using var harness = new VmHarness(ConfigureTwoProfiles)
        {
            InspectionGains = _ => new RgbGainAdjustment(120, 90, 80),
            InspectionOrigin = _ => MonitorColorIdentity.Hash16(new MonitorId(SlotB))
        };
        await harness.InitializeAsync();

        Check.Equal(100, harness.Vm.RedRgbGainPercent);
        Check.Equal(100, harness.Vm.GreenRgbGainPercent);
        Check.Equal(100, harness.Vm.BlueRgbGainPercent);
        Check.True(harness.Vm.IsRgbAdjustmentPending, "foreign gains must not become the applied mirror");
    }

    /// <summary>Unprovenanced gains (origin null) are not adopted either — no legacy compatibility adoption.</summary>
    public static async Task InspectionNoOriginGainsNotAdopted()
    {
        using var harness = new VmHarness(ConfigureTwoProfiles)
        {
            InspectionGains = _ => new RgbGainAdjustment(120, 90, 80),
            InspectionOrigin = _ => null
        };
        await harness.InitializeAsync();

        Check.Equal(100, harness.Vm.RedRgbGainPercent);
        Check.True(harness.Vm.IsRgbAdjustmentPending);
    }

    /// <summary>Own-origin v2 gains adopt exactly as before (applied mirror + clean draft follow).</summary>
    public static async Task InspectionMatchingOriginAdoptsGains()
    {
        using var harness = new VmHarness(ConfigureTwoProfiles)
        {
            InspectionGains = _ => new RgbGainAdjustment(120, 90, 80),
            InspectionOrigin = _ => MonitorColorIdentity.Hash16(new MonitorId(SlotA))
        };
        await harness.InitializeAsync();

        Check.Equal(120, harness.Vm.RedRgbGainPercent);
        Check.Equal(90, harness.Vm.GreenRgbGainPercent);
        Check.Equal(80, harness.Vm.BlueRgbGainPercent);
        Check.False(harness.Vm.IsRgbAdjustmentPending);
    }

    /// <summary>Preset capture stores gains only for own-origin profiles; foreign-origin active profiles store their path.</summary>
    public static async Task PresetCaptureOriginGateStoresGainsOrPath()
    {
        using var harness = new VmHarness(ConfigureTwoProfiles);
        await harness.InitializeAsync();

        var activeFile = Path.Combine(Path.GetTempPath(), "freeosd-capture-" + Guid.NewGuid().ToString("N") + ".icm");
        File.WriteAllBytes(activeFile, [1, 2, 3]);
        try
        {
            harness.ColorService.ActiveByDisplay[FakeColorProfileService.KeyOf(SlotA, DisplayA)] = activeFile;
            harness.InspectionGains = _ => new RgbGainAdjustment(80, 90, 110);

            harness.InspectionOrigin = _ => MonitorColorIdentity.Hash16(new MonitorId(SlotB));
            harness.Vm.ProfileName = "ForeignCapture";
            Exec(harness.Vm.SaveProfileCommand);
            await harness.WaitForAsync(
                () => harness.Profiles.LoadAllAsync().GetAwaiter().GetResult().Any(p => p.Name == "ForeignCapture"),
                "foreign-origin preset saved");
            var foreign = (await harness.Profiles.LoadAllAsync()).First(p => p.Name == "ForeignCapture");
            Check.True(foreign.RgbGainAdjustment is null, "foreign gains must not be captured as this monitor's preset gains");
            Check.True(foreign.ColorProfilePath is null,
                "foreign generated path must not be stored either — it could never apply, and storing it fakes a successful color capture");

            harness.InspectionOrigin = _ => MonitorColorIdentity.Hash16(new MonitorId(SlotA));
            harness.Vm.ProfileName = "OwnCapture";
            await harness.WaitForAsync(() => harness.Vm.SaveProfileCommand.CanExecute(null), "save command ready again");
            Exec(harness.Vm.SaveProfileCommand);
            await harness.WaitForAsync(
                () => harness.Profiles.LoadAllAsync().GetAwaiter().GetResult().Any(p => p.Name == "OwnCapture"),
                "own-origin preset saved");
            var own = (await harness.Profiles.LoadAllAsync()).First(p => p.Name == "OwnCapture");
            Check.Equal(new RgbGainAdjustment(80, 90, 110), own.RgbGainAdjustment);
            Check.True(own.ColorProfilePath is null);
        }
        finally { File.Delete(activeFile); }
    }

    /// <summary>Two monitors sharing one GDI display name route color operations by identity, not by name.</summary>
    public static async Task SharedDisplayNameRoutesProfilesByIdentity()
    {
        using var harness = new VmHarness(
            service =>
            {
                service.ProfilesByDisplay[FakeColorProfileService.KeyOf(SlotA, DisplayA)] = [Profile("a-only.icc", true)];
                service.ActiveByDisplay[FakeColorProfileService.KeyOf(SlotA, DisplayA)] = @"C:/fake-color/a-only.icc";
                service.ProfilesByDisplay[FakeColorProfileService.KeyOf(SlotB, DisplayA)] = [Profile("b-only.icc", true)];
                service.ActiveByDisplay[FakeColorProfileService.KeyOf(SlotB, DisplayA)] = @"C:/fake-color/b-only.icc";
            },
            monitors:
            [
                new MonitorDescriptor(new MonitorId(SlotA), "DELL U2415", ConnectionDescription: DisplayA),
                new MonitorDescriptor(new MonitorId(SlotB), "Mi Monitor", ConnectionDescription: DisplayA)
            ]);
        await harness.InitializeAsync();
        Check.Equal(@"C:/fake-color/a-only.icc", harness.Vm.SelectedDisplayColorProfile!.Path);

        harness.SelectMonitor(SlotB);
        await harness.WaitForColorIdleAsync();

        Check.Equal(1, harness.Vm.DisplayColorProfiles.Count);
        Check.Equal(@"C:/fake-color/b-only.icc", harness.Vm.SelectedDisplayColorProfile!.Path);
    }

    /// <summary>A user-named generated profile (arbitrary name, no identity segment) passes
    /// the delete gate on its own monitor because the file carries mcRG metadata.</summary>
    public static async Task CustomNamedGeneratedProfilePassesDeleteGate()
    {
        using var harness = new VmHarness(service =>
        {
            ConfigureTwoProfiles(service);
            service.ProfilesByDisplay[FakeColorProfileService.KeyOf(SlotA, DisplayA)] =
            [
                Profile("srgb.icc", true),
                new DisplayColorProfile("my-cal", @"C:/fake-color/my-cal.icm", false)
            ];
        });
        await harness.InitializeAsync();

        harness.Vm.SelectedDisplayColorProfile = harness.Vm.DisplayColorProfiles.First(p => p.Name == "my-cal");
        Check.True(harness.Vm.CanDeleteSelectedGeneratedRgbProfile);
    }
}
