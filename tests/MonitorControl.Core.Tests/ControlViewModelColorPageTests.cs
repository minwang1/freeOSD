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

namespace MonitorControl.Core.Tests;

/// <summary>
/// Headless ViewModel-level checks for the Color Management page.
///
/// These are characterization tests written BEFORE the unidirectional refactor of the page
/// (see docs/color-page-unidirectional-data-flow.md): they pin current behavior and must keep
/// passing through the structural refactor. Exactly two behaviors are pinned as known quirks
/// and are flipped to the corrected expectations by the regression tests added after the
/// refactor — search this file for "QUIRK":
///   1. inspecting the active profile adopts its mcRG gains through the public slider setters,
///      which also schedules a temporary preview (InspectionDefaultAdoptsGains);
///   2. switching monitors keeps the previous monitor's RGB draft on screen
///      (MonitorSwitchRestoresPreview).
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

    private static IccProfileInspection MakeInspection(string path, RgbGainAdjustment? gains) =>
        new(path, 1024, "mntr", "RGB ", "XYZ ", "", "", [], null, null, gains);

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
        private readonly List<(string Display, RgbGainAdjustment Gains, string? FileName)> _appliedRgb = [];
        private readonly List<(string Display, string Path)> _appliedProfiles = [];
        private readonly List<(string Display, string Path)> _deletedProfiles = [];

        public bool IsSupported { get; set; } = true;
        public Dictionary<string, List<DisplayColorProfile>> ProfilesByDisplay { get; } = new();
        public Dictionary<string, string?> ActiveByDisplay { get; } = new();
        public Dictionary<string, bool> HasOriginalByDisplay { get; } = new();
        public DisplayColorPipelineCapabilities PipelineCapabilities { get; set; } = Capabilities(true);
        /// <summary>Optional async gate awaited inside GetProfilesAsync (stale-load tests).</summary>
        public Func<string, Task>? GetProfilesGate { get; set; }
        public int RestoreOriginalCalls { get; private set; }

        public int PreviewCount { get { lock (_gate) return _previewCalls.Count; } }
        public IReadOnlyList<(string Display, RgbGainAdjustment Gains)> PreviewCallsSnapshot()
        { lock (_gate) return _previewCalls.ToArray(); }
        public int AppliedRgbCount { get { lock (_gate) return _appliedRgb.Count; } }
        public IReadOnlyList<(string Display, RgbGainAdjustment Gains, string? FileName)> AppliedRgbSnapshot()
        { lock (_gate) return _appliedRgb.ToArray(); }
        public int AppliedProfileCount { get { lock (_gate) return _appliedProfiles.Count; } }
        public int DeletedCount { get { lock (_gate) return _deletedProfiles.Count; } }
        public IReadOnlyList<string> RestorePreviewSnapshot()
        { lock (_gate) return _restorePreviewCalls.ToArray(); }

        public void ResetCounts()
        {
            lock (_gate)
            {
                _previewCalls.Clear();
                _restorePreviewCalls.Clear();
                _appliedRgb.Clear();
                _appliedProfiles.Clear();
                _deletedProfiles.Clear();
                RestoreOriginalCalls = 0;
            }
        }

        public Task<IReadOnlyList<DisplayColorProfile>> GetProfilesAsync(string displayName, CancellationToken cancellationToken = default)
            => GetProfilesCoreAsync(displayName);

        private async Task<IReadOnlyList<DisplayColorProfile>> GetProfilesCoreAsync(string displayName)
        {
            if (GetProfilesGate is not null) await GetProfilesGate(displayName);
            lock (_gate)
            {
                return ProfilesByDisplay.TryGetValue(displayName, out var profiles)
                    ? profiles.ToArray()
                    : Array.Empty<DisplayColorProfile>();
            }
        }

        public Task<string?> GetActiveProfilePathAsync(string displayName, CancellationToken cancellationToken = default)
            => Task.FromResult(ActiveByDisplay.TryGetValue(displayName, out var active) ? active : null);

        public Task<DisplayColorPipelineCapabilities> GetPipelineCapabilitiesAsync(string displayName, CancellationToken cancellationToken = default)
            => Task.FromResult(PipelineCapabilities);

        public Task<string> ImportProfileAsync(string displayName, string sourcePath, CancellationToken cancellationToken = default)
        {
            var installedPath = @"C:/fake-color/" + Path.GetFileName(sourcePath);
            lock (_gate)
            {
                var list = ProfilesByDisplay.GetValueOrDefault(displayName) ?? [];
                ProfilesByDisplay[displayName] = list;
                if (list.All(profile => !string.Equals(profile.Path, installedPath, StringComparison.OrdinalIgnoreCase)))
                    list.Add(new DisplayColorProfile(Path.GetFileName(sourcePath), installedPath, false));
            }
            return Task.FromResult(installedPath);
        }

        public Task<string> GetDefaultRgbProfileFileNameAsync(string displayName, RgbGainAdjustment gains, CancellationToken cancellationToken = default)
            => Task.FromResult("MonitorControl-RGB-test.icc");

        public Task PreviewRgbAdjustmentAsync(string displayName, RgbGainAdjustment gains, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate) _previewCalls.Add((displayName, gains));
            return Task.CompletedTask;
        }

        public Task RestoreRgbPreviewAsync(string displayName, CancellationToken cancellationToken = default)
        {
            lock (_gate) _restorePreviewCalls.Add(displayName);
            return Task.CompletedTask;
        }

        public Task<string> ApplyRgbAdjustmentAsync(
            string displayName, RgbGainAdjustment gains, string? profileFileName = null,
            CancellationToken cancellationToken = default)
        {
            var path = @"C:/fake-color/" + (profileFileName ?? "MonitorControl-RGB-test.icc");
            lock (_gate)
            {
                _appliedRgb.Add((displayName, gains, profileFileName));
                // Mirror the real service: the generated profile becomes this display's active
                // (default) profile, so the VM's reload + readback inspection sees it.
                var list = ProfilesByDisplay.GetValueOrDefault(displayName) ?? [];
                ProfilesByDisplay[displayName] = list;
                for (var i = 0; i < list.Count; i++)
                    list[i] = list[i] with { IsDefault = false };
                list.Add(new DisplayColorProfile(Path.GetFileName(path), path, true));
                ActiveByDisplay[displayName] = path;
            }
            return Task.FromResult(path);
        }

        public Task DeleteGeneratedRgbProfileAsync(string displayName, string profilePath, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                _deletedProfiles.Add((displayName, profilePath));
                if (ProfilesByDisplay.TryGetValue(displayName, out var list))
                    list.RemoveAll(profile => string.Equals(profile.Path, profilePath, StringComparison.OrdinalIgnoreCase));
            }
            return Task.CompletedTask;
        }

        public Task ApplyProfileAsync(string displayName, string profilePath, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                _appliedProfiles.Add((displayName, profilePath));
                ActiveByDisplay[displayName] = profilePath;
                if (ProfilesByDisplay.TryGetValue(displayName, out var list))
                    for (var i = 0; i < list.Count; i++)
                        list[i] = list[i] with { IsDefault = string.Equals(list[i].Path, profilePath, StringComparison.OrdinalIgnoreCase) };
            }
            return Task.CompletedTask;
        }

        public Task RestoreOriginalProfileAsync(string displayName, CancellationToken cancellationToken = default)
        {
            lock (_gate) RestoreOriginalCalls++;
            return Task.CompletedTask;
        }

        public Task<bool> HasOriginalProfileAsync(string displayName, CancellationToken cancellationToken = default)
            => Task.FromResult(HasOriginalByDisplay.TryGetValue(displayName, out var value) && value);
    }

    private sealed class VmHarness : IDisposable
    {
        private readonly string _directory;
        private int _inspectorCalls;
        public FakeDisplaySettingsBackend DisplaySettings { get; } = new();
        public FakeColorProfileService ColorService { get; } = new();
        public ControlViewModel Vm { get; }

        /// <summary>Per-path mcRG gains the inspector seam fabricates; null = profile has none.</summary>
        public Func<string, RgbGainAdjustment?>? InspectionGains { get; set; }
        public string? PromptResult { get; set; } = "MonitorControl-RGB-test.icc";
        public bool ConfirmDeleteResult { get; set; } = true;
        public bool PromptCalled { get; private set; }
        public bool ConfirmDeleteCalled { get; private set; }
        public int InspectorCalls => Volatile.Read(ref _inspectorCalls);

        public VmHarness(Action<FakeColorProfileService>? configureColorService = null)
        {
            _directory = Path.Combine(Path.GetTempPath(), "freeosd-color-tests-" + Guid.NewGuid().ToString("N"));
            configureColorService?.Invoke(ColorService);

            var backend = new FakeMonitorBackend(
            [
                new MonitorDescriptor(new MonitorId(SlotA), "DELL U2415", ConnectionDescription: DisplayA),
                new MonitorDescriptor(new MonitorId(SlotB), "Mi Monitor", ConnectionDescription: DisplayB)
            ]);
            Vm = new ControlViewModel(
                backend,
                displaySettingsBackend: DisplaySettings,
                profileStore: new ProfileStore(Path.Combine(_directory, "Profiles")),
                curveStore: new CurveSettingsStore(Path.Combine(_directory, "Curves")),
                automationRuleStore: new AutomationRuleStore(Path.Combine(_directory, "automation-rules.json")),
                displayColorProfileService: ColorService);
            // Short (but not zero) debounce: synchronous slider writes must cancel each other,
            // and a zero delay would let the preview run between two setter calls.
            Vm.RgbPreviewDelayForTests = TimeSpan.FromMilliseconds(150);
            Vm.InspectColorProfileForTests = path =>
            {
                Interlocked.Increment(ref _inspectorCalls);
                return MakeInspection(path, InspectionGains?.Invoke(path));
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

    private static void ConfigureTwoProfiles(FakeColorProfileService service)
    {
        service.ProfilesByDisplay[DisplayA] =
        [
            Profile("srgb.icc", true),
            Profile("other.icc", false)
        ];
        service.ActiveByDisplay[DisplayA] = @"C:/fake-color/srgb.icc";
        service.ProfilesByDisplay[DisplayB] =
        [
            Profile("b-only.icc", true)
        ];
        service.ActiveByDisplay[DisplayB] = @"C:/fake-color/b-only.icc";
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
        Check.True(harness.Vm.ApplyRgbAdjustmentCommand.CanExecute(null),
            "supported VCGT + calibration loader + no HDR should allow RGB apply");
        Check.False(harness.Vm.HasOriginalDisplayColorProfile);
    }

    /// <summary>A display with no associated profiles loads an empty list and no selection.</summary>
    public static async Task EmptyProfileListLeavesSelectionNull()
    {
        using var harness = new VmHarness(service => ConfigureTwoProfiles(service));
        harness.ColorService.ProfilesByDisplay[DisplayA] = [];
        harness.ColorService.ActiveByDisplay[DisplayA] = null;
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
    /// QUIRK (pinned pre-refactor; flipped by InspectionDoesNotSchedulePreview after the
    /// refactor): inspecting the active profile adopts its mcRG gains through the public
    /// slider setters, so a preview fires even though the user never touched a slider.
    /// </summary>
    public static async Task InspectionDefaultAdoptsGains()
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
        // The quirk: adoption scheduled a temporary preview as a side effect.
        await harness.WaitForAsync(() => harness.ColorService.PreviewCount == 1, "quirk preview from inspection adoption");
        Check.Equal(new RgbGainAdjustment(120, 90, 80), harness.ColorService.PreviewCallsSnapshot()[0].Gains);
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
        Exec(harness.Vm.ApplyRgbAdjustmentCommand);

        await harness.WaitForAsync(() => harness.ColorService.AppliedRgbCount == 1, "one atomic RGB apply");
        var applied = harness.ColorService.AppliedRgbSnapshot()[0];
        Check.Equal(new RgbGainAdjustment(80, 90, 110), applied.Gains);
        Check.Equal("MonitorControl-RGB-test.icc", applied.FileName);

        await harness.WaitForColorIdleAsync();
        Check.False(harness.Vm.IsRgbAdjustmentPending);
        Check.Equal(80, harness.Vm.RedRgbGainPercent);
    }

    /// <summary>Cancelling the filename prompt writes nothing.</summary>
    public static async Task ApplyRgbPromptCancelWritesNothing()
    {
        using var harness = new VmHarness(ConfigureTwoProfiles) { PromptResult = null };
        await harness.InitializeAsync();
        harness.ResetCounters();

        harness.Vm.RedRgbGainPercent = 80;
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
            service.ProfilesByDisplay[DisplayA] =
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
        Check.False(harness.Vm.CanDeleteSelectedGeneratedRgbProfile, "profiles not generated by freeOSD are protected");
    }

    /// <summary>Declining the delete confirmation deletes nothing; confirming deletes exactly the selected generated profile.</summary>
    public static async Task DeleteConfirmDeclinedNoOpsAndConfirmedDeletes()
    {
        using var harness = new VmHarness(service =>
        {
            ConfigureTwoProfiles(service);
            service.ProfilesByDisplay[DisplayA] =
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

    /// <summary>
    /// QUIRK (pinned pre-refactor; flipped by MonitorSwitchResetsColorState after the
    /// refactor): switching monitors restores the pending preview ramp but leaves the
    /// previous monitor's RGB draft on screen, where the new monitor's load may or may
    /// not overwrite it depending on inspection results.
    /// </summary>
    public static async Task MonitorSwitchRestoresPreview()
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
        // The quirk: display A's draft (80) is still shown under display B.
        Check.Equal(80, harness.Vm.RedRgbGainPercent);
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
}
