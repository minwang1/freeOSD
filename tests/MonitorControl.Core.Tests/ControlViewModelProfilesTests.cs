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
/// Headless ViewModel-level checks for the Profiles &amp; Automation page: per-monitor
/// filtering, selection survival across rebuilds, per-monitor defaults (incl. the migrated
/// legacy slot), delete/rename cascades and foreground targeting. Everything underneath is
/// faked or temp-directory seeded — no monitors, no Avalonia platform, no dispatcher loop;
/// foreground application is driven through the enable toggle rather than the dispatcher
/// event path. These are characterization tests: they pin current behavior before the page
/// refactor and must keep passing after it.
/// </summary>
internal static class ControlViewModelProfilesTests
{
    private const string SlotA = "eaebfa67-ad10-5240-91a2-803b9b4015ea";
    private const string SlotB = "fd99a37c-5111-5db5-86a7-21707034d82b";

    private static MonitorProfile BrightnessProfile(string name, string slot, uint value) =>
        new(1, name, DateTimeOffset.UnixEpoch, slot,
            new Dictionary<byte, uint> { [0x10] = value },
            new Dictionary<string, IdentifiedControlMetadata>());

    private static MonitorProfile ProfileA() => BrightnessProfile("PA", SlotA, 80);
    private static MonitorProfile ProfileB() => BrightnessProfile("PB", SlotB, 60);

    // --- Harness --------------------------------------------------------------

    private sealed class FakeMonitorBackend : IMonitorBackend
    {
        private IReadOnlyList<MonitorDescriptor> _monitors;
        private readonly Dictionary<(MonitorId, byte), uint> _values = [];
        public List<(MonitorId Monitor, byte Code, uint Value)> Writes { get; } = [];

        public FakeMonitorBackend(IReadOnlyList<MonitorDescriptor> monitors) => _monitors = monitors;

        public ValueTask<IReadOnlyList<MonitorDescriptor>> DiscoverMonitorsAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(_monitors);

        public Dictionary<MonitorId, MonitorCapabilities> CapabilitiesByMonitor { get; } = new();
        public Func<MonitorId, Task>? CapabilitiesGate { get; set; }

        public async ValueTask<MonitorCapabilities> GetCapabilitiesAsync(MonitorId monitorId, CancellationToken cancellationToken = default)
        {
            if (CapabilitiesGate is not null) await CapabilitiesGate(monitorId);
            return CapabilitiesByMonitor.TryGetValue(monitorId, out var capabilities)
                ? capabilities
                : new MonitorCapabilities(
                    [new VcpFeature(0x10, "Brightness", VcpFeatureKind.Continuous, MaximumValue: 100)]);
        }

        public ValueTask<VcpValue> ReadVcpAsync(MonitorId monitorId, byte code, CancellationToken cancellationToken = default)
        {
            var current = _values.TryGetValue((monitorId, code), out var value) ? value : 50u;
            var maximum = CapabilitiesByMonitor.TryGetValue(monitorId, out var capabilities)
                ? capabilities.VcpFeatures.FirstOrDefault(feature => feature.Code == code)?.MaximumValue ?? 100u
                : 100u;
            return ValueTask.FromResult(new VcpValue(code, current, maximum));
        }

        public ValueTask WriteVcpAsync(MonitorId monitorId, byte code, uint value, CancellationToken cancellationToken = default)
        {
            lock (Writes) Writes.Add((monitorId, code, value));
            _values[(monitorId, code)] = value;
            return ValueTask.CompletedTask;
        }

        public void ReplaceMonitors(IReadOnlyList<MonitorDescriptor> monitors)
        {
            lock (Writes) _monitors = monitors;
        }

        public bool HasWrittenTo(string slotId)
        {
            lock (Writes) return Writes.Any(write => write.Monitor.Value == slotId);
        }
    }

    private sealed class FakeForegroundMonitor : IForegroundApplicationMonitor
    {
        public string? CurrentExecutablePath { get; set; }

#pragma warning disable CS0067 // Event is subscribed by the VM but never raised headlessly.
        public event EventHandler<ForegroundApplicationChangedEventArgs>? ForegroundApplicationChanged;
#pragma warning restore CS0067

        public ValueTask<string?> GetPreviousForegroundExecutablePathAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult<string?>(null);

        public ValueTask<string?> GetCurrentForegroundExecutablePathAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(CurrentExecutablePath);

        public ValueTask StartAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask StopAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public void Dispose() { }
    }

    private sealed class VmHarness : IDisposable
    {
        private readonly string _directory;
        public FakeMonitorBackend Backend { get; }
        public FakeForegroundMonitor Foreground { get; } = new();
        public ProfileStore Profiles { get; }
        public AutomationRuleStore Rules { get; }
        public ControlViewModel Vm { get; }

        public VmHarness(
            IReadOnlyList<MonitorProfile>? profiles = null,
            ApplicationAutomationSettings? automation = null,
            IPlatformDisplaySettingsBackend? displaySettings = null)
        {
            _directory = Path.Combine(Path.GetTempPath(), "freeosd-vm-tests-" + Guid.NewGuid().ToString("N"));
            Profiles = new ProfileStore(Path.Combine(_directory, "Profiles"));
            // The rules file lives outside the profile directory, mirroring the production
            // layout: LoadAll treats every JSON under Profiles/ as a profile document.
            Rules = new AutomationRuleStore(Path.Combine(_directory, "automation-rules.json"));

            foreach (var profile in profiles ?? [ProfileA(), ProfileB()])
                Profiles.SaveAsync(profile).GetAwaiter().GetResult();
            if (automation is not null)
                Rules.SaveAsync(automation).GetAwaiter().GetResult();

            Backend = new FakeMonitorBackend(
            [
                new MonitorDescriptor(new MonitorId(SlotA), "DELL U2415"),
                new MonitorDescriptor(new MonitorId(SlotB), "Mi Monitor")
            ]);
            Vm = new ControlViewModel(
                Backend,
                displaySettingsBackend: displaySettings,
                profileStore: Profiles,
                curveStore: new CurveSettingsStore(Path.Combine(_directory, "Curves")),
                automationRuleStore: Rules,
                foregroundApplicationMonitor: Foreground);
        }

        public async Task WaitForLoadsAsync()
        {
            var loads = Vm.ProfilesAndAutomationLoadsForTests;
            var finished = await Task.WhenAny(loads, Task.Delay(TimeSpan.FromSeconds(15)));
            if (finished != loads)
            {
                throw new InvalidOperationException(
                    $"Timed out waiting for profile/automation loads. loadsCompleted={loads.IsCompleted}; " +
                    $"syncContext={SynchronizationContext.Current?.GetType().FullName ?? "<null>"}; " +
                    $"isLoadingProfiles={Vm.IsLoadingProfiles}; profiles={Vm.Profiles.Count}; visible={Vm.VisibleProfiles.Count}; status={Vm.ProfileStatus}");
            }
            await loads;
        }

        public async Task InitializeAsync()
        {
            await Vm.InitializeAsync();
            await WaitForLoadsAsync();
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

        public async Task<ApplicationAutomationSettings> ReloadAutomationAsync() => await Rules.LoadAsync();

        public void Dispose()
        {
            Vm.Dispose();
            try { Directory.Delete(_directory, recursive: true); } catch (IOException) { }
        }
    }

    private sealed class ThrowingHdrDisplaySettingsBackend : IPlatformDisplaySettingsBackend
    {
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
            => throw new InvalidOperationException("display path query failed (simulated)");

        public ValueTask SetHdrStateAsync(MonitorId monitorId, bool enabled, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;
    }

    // --- Tests ----------------------------------------------------------------

    /// <summary>After init, switching monitors filters the visible list to that monitor's profiles.</summary>
    public static async Task MonitorSwitchFiltersVisibleProfiles()
    {
        using var harness = new VmHarness();
        await harness.InitializeAsync();

        Check.Equal(SlotA, harness.Vm.SelectedMonitor!.Id.Value);
        Check.Equal("PA", string.Join(",", harness.Vm.VisibleProfiles.Select(profile => profile.Name)));

        harness.SelectMonitor(SlotB);
        Check.Equal("PB", string.Join(",", harness.Vm.VisibleProfiles.Select(profile => profile.Name)));

        harness.Vm.SelectedMonitor = null;
        Check.Equal(2, harness.Vm.VisibleProfiles.Count);
    }

    /// <summary>Selection follows the visible list across switches and restores when returning.</summary>
    public static async Task SelectionRestoredAfterFilterRebuild()
    {
        using var harness = new VmHarness();
        await harness.InitializeAsync();

        Check.Equal("PA", harness.Vm.SelectedProfile?.Name);
        harness.SelectMonitor(SlotB);
        Check.Equal("PB", harness.Vm.SelectedProfile?.Name);
        harness.SelectMonitor(SlotA);
        Check.Equal("PA", harness.Vm.SelectedProfile?.Name);
        Check.True(harness.Vm.ProfileSettingItems.Any(item => item.Key == "vcp:10"), "detail items should follow selection");
    }

    /// <summary>Setting the fallback default persists per monitor and reappears on return.</summary>
    public static async Task DefaultPickerSetPersistsPerMonitor()
    {
        using var harness = new VmHarness();
        await harness.InitializeAsync();

        harness.Vm.DefaultAutomationProfile = harness.Vm.Profiles.First(profile => profile.Name == "PA");
        await harness.WaitForAsync(
            () => harness.ReloadAutomationAsync().GetAwaiter().GetResult().Defaults
                .Any(entry => entry.MonitorKey == SlotA && entry.ProfileName == "PA"),
            "default for A persisted");

        harness.SelectMonitor(SlotB);
        Check.Equal(null, harness.Vm.DefaultAutomationProfile?.Name);
        harness.SelectMonitor(SlotA);
        Check.Equal("PA", harness.Vm.DefaultAutomationProfile?.Name);
    }

    /// <summary>Clearing the legacy-derived default on its own monitor clears it for good.</summary>
    public static async Task DefaultPickerClearPersistsAndClearsLegacy()
    {
        var automation = new ApplicationAutomationSettings([], [], false, "PB");
        using var harness = new VmHarness(automation: automation);
        await harness.InitializeAsync();
        harness.SelectMonitor(SlotB);
        Check.Equal("PB", harness.Vm.DefaultAutomationProfile?.Name);

        harness.Vm.DefaultAutomationProfile = null;
        await harness.WaitForAsync(
            () => harness.ReloadAutomationAsync().GetAwaiter().GetResult().LegacyDefaultProfileName is null,
            "legacy default cleared in file");

        harness.SelectMonitor(SlotA);
        harness.SelectMonitor(SlotB);
        Check.Equal(null, harness.Vm.DefaultAutomationProfile?.Name);
    }

    /// <summary>Defaults for two monitors coexist in one settings file.</summary>
    public static async Task DefaultsForTwoMonitorsCoexist()
    {
        using var harness = new VmHarness();
        await harness.InitializeAsync();

        harness.Vm.DefaultAutomationProfile = harness.Vm.Profiles.First(profile => profile.Name == "PA");
        await harness.WaitForAsync(
            () => harness.ReloadAutomationAsync().GetAwaiter().GetResult().Defaults.Count == 1,
            "A default persisted");

        harness.SelectMonitor(SlotB);
        harness.Vm.DefaultAutomationProfile = harness.Vm.Profiles.First(profile => profile.Name == "PB");
        await harness.WaitForAsync(
            () => harness.ReloadAutomationAsync().GetAwaiter().GetResult().Defaults.Count == 2,
            "both defaults persisted");

        var defaults = harness.ReloadAutomationAsync().GetAwaiter().GetResult().Defaults;
        Check.True(defaults.Any(entry => entry.MonitorKey == SlotA && entry.ProfileName == "PA"));
        Check.True(defaults.Any(entry => entry.MonitorKey == SlotB && entry.ProfileName == "PB"));
    }

    /// <summary>Toggling automation persists the enabled flag both ways.</summary>
    public static async Task AutomationEnabledTogglePersists()
    {
        using var harness = new VmHarness();
        await harness.InitializeAsync();
        harness.Foreground.CurrentExecutablePath = "unmatched.exe";

        harness.Vm.IsAutomationEnabled = true;
        await harness.WaitForAsync(
            () => harness.ReloadAutomationAsync().GetAwaiter().GetResult().IsEnabled,
            "enabled persisted");

        harness.Vm.IsAutomationEnabled = false;
        await harness.WaitForAsync(
            () => !harness.ReloadAutomationAsync().GetAwaiter().GetResult().IsEnabled,
            "disabled persisted");
    }

    /// <summary>Enabling automation applies the foreground rule only to its owning monitor.</summary>
    public static async Task ForegroundEnableAppliesRuleToOwningMonitorOnly()
    {
        var automation = new ApplicationAutomationSettings(
            [
                new ApplicationProfileRule("game.exe", "PA", MonitorKey: SlotA),
                new ApplicationProfileRule("other.exe", "PB", MonitorKey: SlotB)
            ],
            [], false);
        using var harness = new VmHarness(automation: automation);
        await harness.InitializeAsync();

        harness.Foreground.CurrentExecutablePath = "game.exe";
        harness.Vm.IsAutomationEnabled = true;
        try
        {
            await harness.WaitForAsync(() => harness.Backend.HasWrittenTo(SlotA), "PA written to A");
        }
        catch (InvalidOperationException)
        {
            var suppressed = (bool)typeof(ControlViewModel).GetField("_suppressProfilesPageWriteBack",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(harness.Vm)!;
            throw new InvalidOperationException(
                $"PA not written: enabled={harness.Vm.IsAutomationEnabled}; suppressed={suppressed}; status={harness.Vm.AutomationStatus}; " +
                $"selected={harness.Vm.SelectedMonitor?.Id.Value}; rules={harness.Vm.AutomationRules.Count}; writes={harness.Backend.Writes.Count}");
        }
        Check.False(harness.Backend.HasWrittenTo(SlotB), "PB must not be written to B");

        var writesToA = harness.Backend.Writes.Count(write => write.Monitor.Value == SlotA);
        harness.Foreground.CurrentExecutablePath = "other.exe";
        harness.Vm.IsAutomationEnabled = false;
        harness.Vm.IsAutomationEnabled = true;
        await harness.WaitForAsync(() => harness.Backend.HasWrittenTo(SlotB), "PB written to B");
        Check.Equal(writesToA, harness.Backend.Writes.Count(write => write.Monitor.Value == SlotA));
    }

    /// <summary>Editing a value and renaming cascades into rules/defaults and refreshes the list.</summary>
    public static async Task EditSaveRenameCascades()
    {
        var automation = new ApplicationAutomationSettings(
            [new ApplicationProfileRule("game.exe", "PA", MonitorKey: SlotA)],
            [new MonitorProfileDefault(SlotA, "PA")], false);
        using var harness = new VmHarness(automation: automation);
        await harness.InitializeAsync();
        harness.Vm.DefaultAutomationProfile = harness.Vm.Profiles.First(profile => profile.Name == "PA");
        await harness.WaitForAsync(
            () => harness.ReloadAutomationAsync().GetAwaiter().GetResult().Defaults.Any(entry => entry.ProfileName == "PA"),
            "seeded default persisted");

        ((ICommand)harness.Vm.EditProfileCommand).Execute(null);
        await harness.WaitForAsync(() => harness.Vm.IsEditingProfile, "editing started");
        var item = harness.Vm.ProfileSettingItems.First(setting => setting.Key == "vcp:10");
        item.Value = "70";
        harness.Vm.DraftProfileName = "Cinema";
        ((ICommand)harness.Vm.SaveProfileEditsCommand).Execute(null);
        await harness.WaitForAsync(() => !harness.Vm.IsEditingProfile, "editing finished");

        Check.Equal("Cinema", harness.Vm.SelectedProfile?.Name);
        Check.True(harness.Vm.VisibleProfiles.Any(profile => profile.Name == "Cinema"));
        Check.False(harness.Vm.VisibleProfiles.Any(profile => profile.Name == "PA"));
        await harness.WaitForAsync(
            () =>
            {
                var settings = harness.ReloadAutomationAsync().GetAwaiter().GetResult();
                return settings.Rules.Any(rule => rule.ProfileName == "Cinema") &&
                       settings.Defaults.Any(entry => entry.ProfileName == "Cinema");
            },
            "rename cascaded into automation file");
    }

    /// <summary>Deleting the selected profile removes it and every automation reference to it.</summary>
    public static async Task DeleteCascadesAndClearsReferences()
    {
        var automation = new ApplicationAutomationSettings(
            [new ApplicationProfileRule("game.exe", "PA", MonitorKey: SlotA)],
            [new MonitorProfileDefault(SlotA, "PA")], false, "PA");
        using var harness = new VmHarness(automation: automation);
        await harness.InitializeAsync();
        harness.Vm.ConfirmProfileDeletionAsync = _ => Task.FromResult(true);

        ((ICommand)harness.Vm.DeleteProfileCommand).Execute(null);
        await harness.WaitForAsync(
            () => harness.Vm.Profiles.All(profile => profile.Name != "PA") &&
                  harness.Vm.VisibleProfiles.All(profile => profile.Name != "PA"),
            "profile removed");

        Check.False(harness.Vm.VisibleProfiles.Any(profile => profile.Name == "PA"));
        await harness.WaitForAsync(
            () =>
            {
                var settings = harness.ReloadAutomationAsync().GetAwaiter().GetResult();
                return settings.Rules.All(rule => rule.ProfileName != "PA") &&
                       settings.Defaults.All(entry => entry.ProfileName != "PA") &&
                       settings.LegacyDefaultProfileName != "PA";
            },
            "automation references cleared");
    }

    /// <summary>The detail rows always reflect the currently selected profile's saved values.</summary>
    public static async Task SettingItemsReflectSelection()
    {
        using var harness = new VmHarness();
        await harness.InitializeAsync();

        Check.Equal("80", harness.Vm.ProfileSettingItems.First(item => item.Key == "vcp:10").Value);
        harness.SelectMonitor(SlotB);
        Check.Equal("PB", harness.Vm.SelectedProfile?.Name);
        Check.Equal("60", harness.Vm.ProfileSettingItems.First(item => item.Key == "vcp:10").Value);
    }

    /// <summary>Refreshing the default raises the DefaultAutomationProfile notification itself.</summary>
    public static async Task DefaultAutomationProfileRaisesOwnNotification()
    {
        var automation = new ApplicationAutomationSettings(
            [], [new MonitorProfileDefault(SlotA, "PA")], false);
        using var harness = new VmHarness(automation: automation);
        await harness.InitializeAsync();

        var raised = new List<string?>();
        harness.Vm.PropertyChanged += (_, args) => raised.Add(args.PropertyName);
        harness.SelectMonitor(SlotB);
        harness.SelectMonitor(SlotA);
        Check.True(raised.Contains(nameof(ControlViewModel.DefaultAutomationProfile)),
            "expected a DefaultAutomationProfile PropertyChanged notification after monitor switches");
    }

    /// <summary>A same-Id descriptor refresh does not lose the selection or its detail rows.</summary>
    public static async Task SelectionPreservedAcrossMonitorInstanceRefresh()
    {
        using var harness = new VmHarness();
        await harness.InitializeAsync();
        Check.Equal("PA", harness.Vm.SelectedProfile?.Name);

        harness.Vm.SelectedMonitor = new MonitorDescriptor(new MonitorId(SlotA), "DELL U2415");
        Check.Equal("PA", harness.Vm.SelectedProfile?.Name);
        Check.Equal("80", harness.Vm.ProfileSettingItems.First(item => item.Key == "vcp:10").Value);
    }

    /// <summary>Switching monitors no longer overwrites a status produced by a failed save.</summary>
    public static async Task ProfileStatusNotOverwrittenByMonitorSwitch()
    {
        using var harness = new VmHarness();
        await harness.InitializeAsync();

        harness.Vm.ProfileName = "PA";
        ((ICommand)harness.Vm.SaveProfileCommand).Execute(null);
        await harness.WaitForAsync(
            () => harness.Vm.ProfileStatus.Contains("已存在", StringComparison.Ordinal),
            "duplicate-name status");
        var status = harness.Vm.ProfileStatus;

        harness.SelectMonitor(SlotB);
        Check.Equal(status, harness.Vm.ProfileStatus);
    }

    /// <summary>Loads finishing before initialization still converge to the seeded state.</summary>
    public static async Task LoadOrderConvergesWithoutMonitorSwitch()
    {
        var automation = new ApplicationAutomationSettings(
            [], [new MonitorProfileDefault(SlotA, "PA")], false);
        using var harness = new VmHarness(automation: automation);
        await harness.WaitForLoadsAsync();
        await harness.Vm.InitializeAsync();

        Check.Equal(SlotA, harness.Vm.SelectedMonitor!.Id.Value);
        Check.Equal("PA", harness.Vm.SelectedProfile?.Name);
        Check.Equal("PA", harness.Vm.DefaultAutomationProfile?.Name);
    }

    /// <summary>An in-progress edit draft survives a same-Id monitor refresh.</summary>
    public static async Task EditDraftSurvivesRefreshWhileEditing()
    {
        using var harness = new VmHarness();
        await harness.InitializeAsync();

        ((ICommand)harness.Vm.EditProfileCommand).Execute(null);
        await harness.WaitForAsync(() => harness.Vm.IsEditingProfile, "editing started");
        harness.Vm.ProfileSettingItems.First(item => item.Key == "vcp:10").Value = "70";

        harness.Vm.SelectedMonitor = new MonitorDescriptor(new MonitorId(SlotA), "DELL U2415");
        Check.True(harness.Vm.IsEditingProfile);
        Check.Equal("70", harness.Vm.ProfileSettingItems.First(item => item.Key == "vcp:10").Value);
    }

    /// <summary>Deleting the default profile clears it everywhere; switching away and back stays cleared.</summary>
    public static async Task DeleteDefaultProfileDoesNotResurrect()
    {
        var automation = new ApplicationAutomationSettings(
            [], [new MonitorProfileDefault(SlotA, "PA")], false);
        using var harness = new VmHarness(automation: automation);
        await harness.InitializeAsync();
        Check.Equal("PA", harness.Vm.DefaultAutomationProfile?.Name);
        harness.Vm.ConfirmProfileDeletionAsync = _ => Task.FromResult(true);

        ((ICommand)harness.Vm.DeleteProfileCommand).Execute(null);
        await harness.WaitForAsync(
            () => harness.Vm.Profiles.All(profile => profile.Name != "PA") &&
                  harness.Vm.DefaultAutomationProfile is null,
            "profile and default removed");
        harness.SelectMonitor(SlotB);
        harness.SelectMonitor(SlotA);
        Check.Equal(null, harness.Vm.DefaultAutomationProfile?.Name);
        Check.False(harness.ReloadAutomationAsync().GetAwaiter().GetResult().Defaults
            .Any(entry => entry.ProfileName == "PA"));
    }

    /// <summary>An unmatched foreground app with no default revokes without writing anything new.</summary>
    public static async Task ForegroundUnmatchedRevokesWithoutWrites()
    {
        var automation = new ApplicationAutomationSettings(
            [new ApplicationProfileRule("game.exe", "PA", MonitorKey: SlotA)],
            [], false);
        using var harness = new VmHarness(automation: automation);
        await harness.InitializeAsync();

        harness.Foreground.CurrentExecutablePath = "game.exe";
        harness.Vm.IsAutomationEnabled = true;
        await harness.WaitForAsync(() => harness.Backend.HasWrittenTo(SlotA), "PA written to A");
        await Task.Delay(300);
        var writeCount = harness.Backend.Writes.Count;

        harness.Foreground.CurrentExecutablePath = "unmatched.exe";
        harness.Vm.IsAutomationEnabled = false;
        await harness.WaitForAsync(
            () => harness.Vm.AutomationStatus.Contains("撤销", StringComparison.Ordinal),
            $"candidates revoked (status={harness.Vm.AutomationStatus})");
        harness.Vm.IsAutomationEnabled = true;
        // Re-enabling re-runs the unmatched foreground path; with nothing left to revoke it
        // must settle without producing any new backend writes.
        await harness.WaitForAsync(
            () => harness.Vm.AutomationStatus.Contains("已启用", StringComparison.Ordinal),
            $"re-enabled (status={harness.Vm.AutomationStatus})");
        await Task.Delay(500);
        Check.Equal(writeCount, harness.Backend.Writes.Count);
    }

    /// <summary>
    /// Regression: switching monitors mid-edit (programmatically, bypassing the picker guard)
    /// must keep the edited profile selected, and saving must operate on that profile — the
    /// other monitor's same-named slot profile stays byte-for-byte intact.
    /// </summary>
    public static async Task EditSurvivesMonitorSwitchDuringEdit()
    {
        using var harness = new VmHarness();
        await harness.InitializeAsync();

        ((ICommand)harness.Vm.EditProfileCommand).Execute(null);
        await harness.WaitForAsync(() => harness.Vm.IsEditingProfile, "editing started");
        harness.Vm.DraftProfileName = "PA2";

        harness.SelectMonitor(SlotB);
        Check.Equal("PA", harness.Vm.SelectedProfile?.Name);

        ((ICommand)harness.Vm.SaveProfileEditsCommand).Execute(null);
        await harness.WaitForAsync(() => !harness.Vm.IsEditingProfile, "editing finished");
        // After saving, selection settles on the current monitor's first visible profile.
        Check.Equal("PB", harness.Vm.SelectedProfile?.Name);
        Check.True(harness.Vm.Profiles.Any(profile => profile.Name == "PB"), "PB must survive the PA edit-save");
        Check.False(harness.Vm.Profiles.Any(profile => profile.Name == "PA"), "PA file must be replaced by PA2");
    }

    /// <summary>
    /// Regression: a background target whose HDR probe throws still receives its VCP writes;
    /// only the HDR field is skipped.
    /// </summary>
    public static async Task HdrProbeFailureDoesNotAbortApply()
    {
        var profileBWithHdr = BrightnessProfile("PB", SlotB, 60) with { HdrEnabled = true };
        var automation = new ApplicationAutomationSettings(
            [new ApplicationProfileRule("game.exe", "PB", MonitorKey: SlotB)],
            [], false);
        using var harness = new VmHarness(
            profiles: [ProfileA(), profileBWithHdr],
            automation: automation,
            displaySettings: new ThrowingHdrDisplaySettingsBackend());
        await harness.InitializeAsync();
        Check.Equal(SlotA, harness.Vm.SelectedMonitor!.Id.Value);

        harness.Foreground.CurrentExecutablePath = "game.exe";
        harness.Vm.IsAutomationEnabled = true;
        await harness.WaitForAsync(() => harness.Backend.HasWrittenTo(SlotB), "VCP written to B despite HDR probe failure");
        Check.False(harness.Backend.HasWrittenTo(SlotA));
    }

    /// <summary>
    /// Topology invariance: the same physical monitors rediscovered under different GDI
    /// names/indexes (duplicate mode, second-screen-only, replug) keep their profiles,
    /// defaults and selection because identity is the stable key, not the slot.
    /// </summary>
    public static async Task TopologyChangeKeepsAttachments()
    {
        var automation = new ApplicationAutomationSettings(
            [new ApplicationProfileRule("game.exe", "PA", MonitorKey: SlotA)],
            [new MonitorProfileDefault(SlotA, "PA")], false);
        using var harness = new VmHarness(automation: automation);
        await harness.InitializeAsync();
        Check.Equal("PA", harness.Vm.SelectedProfile?.Name);

        // Same panels, new topology assignments: GDI names and friendly names all change.
        harness.Backend.ReplaceMonitors(
        [
            new MonitorDescriptor(new MonitorId(SlotA), "Renamed Dell", ConnectionDescription: @"\\.\DISPLAY7"),
            new MonitorDescriptor(new MonitorId(SlotB), "Renamed Other", ConnectionDescription: @"\\.\DISPLAY3")
        ]);
        await harness.Vm.InitializeAsync();
        Check.Equal(SlotA, harness.Vm.SelectedMonitor!.Id.Value);
        Check.Equal("PA", string.Join(",", harness.Vm.VisibleProfiles.Select(profile => profile.Name)));
        Check.Equal("PA", harness.Vm.SelectedProfile?.Name);
        Check.Equal("PA", harness.Vm.DefaultAutomationProfile?.Name);

        // Monitor A powered off for one scan, then back: attachments survive the gap.
        harness.Backend.ReplaceMonitors(
        [
            new MonitorDescriptor(new MonitorId(SlotB), "Mi Monitor", ConnectionDescription: @"\\.\DISPLAY1")
        ]);
        await harness.Vm.InitializeAsync();
        Check.Equal("PB", string.Join(",", harness.Vm.VisibleProfiles.Select(profile => profile.Name)));

        harness.Backend.ReplaceMonitors(
        [
            new MonitorDescriptor(new MonitorId(SlotA), "DELL U2415", ConnectionDescription: @"\\.\DISPLAY2"),
            new MonitorDescriptor(new MonitorId(SlotB), "Mi Monitor", ConnectionDescription: @"\\.\DISPLAY1")
        ]);
        await harness.Vm.InitializeAsync();
        harness.SelectMonitor(SlotA);
        Check.Equal("PA", string.Join(",", harness.Vm.VisibleProfiles.Select(profile => profile.Name)));
        Check.Equal("PA", harness.Vm.SelectedProfile?.Name);
    }

    /// <summary>
    /// The same profile name can be saved independently on two monitors: both files exist,
    /// each monitor's list shows its own, and saving the second is not refused as a duplicate.
    /// </summary>
    public static async Task SameNameProfileSavedOnSecondMonitor()
    {
        using var harness = new VmHarness();
        await harness.InitializeAsync();

        harness.Vm.ProfileName = "new";
        ((ICommand)harness.Vm.SaveProfileCommand).Execute(null);
        await harness.WaitForAsync(
            () => harness.Vm.Profiles.Any(profile => profile.Name == "new" && profile.MonitorIdentity == SlotA),
            "new saved on A");

        harness.SelectMonitor(SlotB);
        await harness.WaitForAsync(() => !harness.Vm.IsLoading, "B load settled");
        harness.Vm.ProfileName = "new";
        ((ICommand)harness.Vm.SaveProfileCommand).Execute(null);
        await harness.WaitForAsync(
            () => harness.Vm.Profiles.Any(profile => profile.Name == "new" && profile.MonitorIdentity == SlotB),
            "new saved on B");

        Check.Equal(2, harness.Vm.Profiles.Count(profile => profile.Name == "new"));
        Check.Equal(1, harness.Vm.VisibleProfiles.Count(profile => profile.Name == "new"));
        Check.Equal(SlotB, harness.Vm.VisibleProfiles.First(profile => profile.Name == "new").MonitorIdentity);
    }

    /// <summary>The automation rule picker shows only the selected monitor's rules.</summary>
    public static async Task VisibleRulesFollowSelectedMonitor()
    {
        var automation = new ApplicationAutomationSettings(
            [
                new ApplicationProfileRule("game.exe", "PA", MonitorKey: SlotA),
                new ApplicationProfileRule("other.exe", "PB", MonitorKey: SlotB),
                new ApplicationProfileRule("legacy.exe", "PA")
            ], [], false);
        using var harness = new VmHarness(automation: automation);
        await harness.InitializeAsync();

        // PA's keyless legacy rule belongs to A through its profile.
        Check.Equal("game.exe,legacy.exe",
            string.Join(",", harness.Vm.VisibleAutomationRules.Select(rule => Path.GetFileName(rule.ExecutablePath))));

        harness.SelectMonitor(SlotB);
        Check.Equal("other.exe",
            string.Join(",", harness.Vm.VisibleAutomationRules.Select(rule => Path.GetFileName(rule.ExecutablePath))));

        harness.Vm.SelectedMonitor = null;
        Check.Equal(3, harness.Vm.VisibleAutomationRules.Count);
    }

    /// <summary>Removing a rule from the filtered view leaves the other monitor's rules intact on disk.</summary>
    public static async Task RemoveRuleFromFilteredViewKeepsOtherMonitorsRules()
    {
        var automation = new ApplicationAutomationSettings(
            [
                new ApplicationProfileRule("game.exe", "PA", MonitorKey: SlotA),
                new ApplicationProfileRule("other.exe", "PB", MonitorKey: SlotB)
            ], [], false);
        using var harness = new VmHarness(automation: automation);
        await harness.InitializeAsync();
        harness.SelectMonitor(SlotB);
        harness.Vm.SelectedAutomationRule = harness.Vm.VisibleAutomationRules[0];

        ((ICommand)harness.Vm.RemoveAutomationRuleCommand).Execute(null);
        await harness.WaitForAsync(
            () => harness.ReloadAutomationAsync().GetAwaiter().GetResult().Rules.Count == 1,
            "B rule removed from file");

        var remaining = harness.ReloadAutomationAsync().GetAwaiter().GetResult();
        Check.Equal(SlotA, remaining.Rules[0].MonitorKey);
        Check.Equal(0, harness.Vm.VisibleAutomationRules.Count);
        harness.SelectMonitor(SlotA);
        Check.Equal(1, harness.Vm.VisibleAutomationRules.Count);
    }

    /// <summary>Switching monitors shows the loading status synchronously, before any load stage runs.</summary>
    public static async Task SwitchSetsLoadingStatusSynchronously()
    {
        using var harness = new VmHarness();
        await harness.InitializeAsync();

        var gate = new TaskCompletionSource();
        harness.Backend.CapabilitiesGate = _ => gate.Task;
        harness.SelectMonitor(SlotB);

        Check.True(harness.Vm.IsLoading, "IsLoading must be set synchronously by the setter");
        Check.True(harness.Vm.StatusText.Contains("Mi Monitor", StringComparison.Ordinal),
            $"status should name the new monitor, got '{harness.Vm.StatusText}'");

        gate.SetResult();
        await harness.WaitForAsync(() => !harness.Vm.IsLoading, "B load finished");
        Check.Equal("PB", string.Join(",", harness.Vm.VisibleProfiles.Select(profile => profile.Name)));
    }

    /// <summary>After a switch completes, profile setting items are rebuilt from the new monitor's hardware state.</summary>
    public static async Task PostLoadProfileItemsUseNewMonitorState()
    {
        using var harness = new VmHarness();
        harness.Backend.CapabilitiesByMonitor[new MonitorId(SlotB)] = new MonitorCapabilities(
            [new VcpFeature(0x10, "Brightness", VcpFeatureKind.Continuous, MaximumValue: 80)]);
        await harness.InitializeAsync();
        Check.Equal(100u, harness.Vm.ProfileSettingItems.First(item => item.Key == "vcp:10").VcpMaximum);

        harness.SelectMonitor(SlotB);
        await harness.WaitForAsync(
            () => harness.Vm.ProfileSettingItems.Any(item => item.Key == "vcp:10" && item.VcpMaximum == 80),
            "profile items rebuilt with B maximum");
    }

    /// <summary>Saving while the new monitor is still loading is refused instead of capturing stale controls.</summary>
    public static async Task SaveDuringLoadIsRefused()
    {
        using var harness = new VmHarness();
        await harness.InitializeAsync();

        var gate = new TaskCompletionSource();
        harness.Backend.CapabilitiesGate = _ => gate.Task;
        harness.SelectMonitor(SlotB);
        harness.Vm.ProfileName = "during";
        ((ICommand)harness.Vm.SaveProfileCommand).Execute(null);
        gate.SetResult();
        await harness.WaitForAsync(() => !harness.Vm.IsLoading, "B load finished");

        Check.False(harness.Vm.Profiles.Any(profile => profile.Name == "during"));
    }

    /// <summary>
    /// Deleting one monitor's same-named profile removes only that monitor's automation
    /// references; the other monitor's rule and default survive.
    /// </summary>
    public static async Task DeleteSameNameOtherMonitorRulesSurvive()
    {
        var automation = new ApplicationAutomationSettings(
            [
                new ApplicationProfileRule("game-a.exe", "Game", MonitorKey: SlotA),
                new ApplicationProfileRule("game-b.exe", "Game", MonitorKey: SlotB)
            ],
            [new MonitorProfileDefault(SlotA, "Game"), new MonitorProfileDefault(SlotB, "Game")], false);
        using var harness = new VmHarness(
            profiles: [BrightnessProfile("Game", SlotA, 80), BrightnessProfile("Game", SlotB, 60)],
            automation: automation);
        await harness.InitializeAsync();
        harness.Vm.ConfirmProfileDeletionAsync = _ => Task.FromResult(true);

        ((ICommand)harness.Vm.DeleteProfileCommand).Execute(null);
        await harness.WaitForAsync(
            () => harness.Vm.Profiles.All(profile => profile.MonitorIdentity != SlotA),
            "A Game removed");

        Check.True(harness.Vm.Profiles.Any(profile => profile.Name == "Game" && profile.MonitorIdentity == SlotB));
        var settings = harness.ReloadAutomationAsync().GetAwaiter().GetResult();
        Check.Equal(1, settings.Rules.Count);
        Check.Equal(SlotB, settings.Rules[0].MonitorKey);
        Check.Equal(1, settings.Defaults.Count);
        Check.Equal(SlotB, settings.Defaults[0].MonitorKey);
    }

    /// <summary>Renaming one monitor's same-named profile leaves the other monitor's references alone.</summary>
    public static async Task RenameSameNameOtherMonitorRulesUntouched()
    {
        var automation = new ApplicationAutomationSettings(
            [
                new ApplicationProfileRule("game-a.exe", "Game", MonitorKey: SlotA),
                new ApplicationProfileRule("game-b.exe", "Game", MonitorKey: SlotB)
            ],
            [new MonitorProfileDefault(SlotA, "Game"), new MonitorProfileDefault(SlotB, "Game")], false);
        using var harness = new VmHarness(
            profiles: [BrightnessProfile("Game", SlotA, 80), BrightnessProfile("Game", SlotB, 60)],
            automation: automation);
        await harness.InitializeAsync();

        ((ICommand)harness.Vm.EditProfileCommand).Execute(null);
        await harness.WaitForAsync(() => harness.Vm.IsEditingProfile, "editing started");
        harness.Vm.DraftProfileName = "GameA";
        ((ICommand)harness.Vm.SaveProfileEditsCommand).Execute(null);
        await harness.WaitForAsync(() => !harness.Vm.IsEditingProfile, "editing finished");

        await harness.WaitForAsync(
            () => harness.ReloadAutomationAsync().GetAwaiter().GetResult().Rules
                .Any(rule => rule.ProfileName == "GameA"),
            "A rename cascaded");
        var settings = harness.ReloadAutomationAsync().GetAwaiter().GetResult();
        Check.True(settings.Rules.Any(rule => rule.ProfileName == "Game" && rule.MonitorKey == SlotB));
        Check.True(settings.Defaults.Any(entry => entry.ProfileName == "Game" && entry.MonitorKey == SlotB));
        Check.True(settings.Defaults.Any(entry => entry.ProfileName == "GameA" && entry.MonitorKey == SlotA));
        Check.True(harness.Vm.Profiles.Any(profile => profile.Name == "Game" && profile.MonitorIdentity == SlotB));
    }

    /// <summary>A rescan that switches selection and then fails must not leave the old monitor's controls on screen.</summary>
    public static async Task RescanFailureDoesNotShowForeignControls()
    {
        using var harness = new VmHarness();
        await harness.InitializeAsync();
        Check.True(harness.Vm.ContinuousControls.Any(control => control.MonitorId.Value == SlotA));

        harness.Backend.CapabilitiesGate = monitor =>
            monitor.Value == SlotB ? throw new InvalidOperationException("simulated DDC failure") : Task.CompletedTask;
        harness.Backend.ReplaceMonitors(
        [
            new MonitorDescriptor(new MonitorId(SlotB), "Mi Monitor", ConnectionDescription: @"\\.\DISPLAY1")
        ]);
        await harness.Vm.InitializeAsync();

        var shown = harness.Vm.ContinuousControls.Concat(harness.Vm.DiscreteControls).ToArray();
        Check.True(shown.All(control => control.MonitorId.Value == SlotB),
            "no foreign controls from the previous monitor may remain displayed");
    }

    /// <summary>After the initial scan completes, profile commands are enabled without further input.</summary>
    public static async Task RescanCompletionReEnablesSaveCommand()
    {
        using var harness = new VmHarness();
        harness.Vm.ProfileName = "early";
        await harness.InitializeAsync();
        await harness.WaitForAsync(() => !harness.Vm.IsLoading, "initial load finished");
        Check.True(((ICommand)harness.Vm.SaveProfileCommand).CanExecute(null));
    }

    /// <summary>
    /// Legacy ownership is decided by the identity recorded in the profiles themselves:
    /// deleting the profile whose (name, identity) the legacy default resolves to clears
    /// it, even when the other same-named twin survives — and the survivor is untouched.
    /// </summary>
    public static async Task LegacyDefaultClearedWhenOwningProfileDeleted()
    {
        var automation = new ApplicationAutomationSettings([], [], false, "Game");
        using var harness = new VmHarness(
            profiles: [BrightnessProfile("Game", SlotA, 80), BrightnessProfile("Game", SlotB, 60)],
            automation: automation);
        await harness.InitializeAsync();
        harness.Vm.ConfirmProfileDeletionAsync = _ => Task.FromResult(true);

        // A is selected; deleting A's Game clears the legacy default (its name+identity
        // record is exactly the deleted profile), while B's Game profile itself remains.
        ((ICommand)harness.Vm.DeleteProfileCommand).Execute(null);
        await harness.WaitForAsync(
            () => harness.Vm.Profiles.All(profile => profile.MonitorIdentity != SlotA),
            "A Game removed");
        await harness.WaitForAsync(
            () => harness.ReloadAutomationAsync().GetAwaiter().GetResult().LegacyDefaultProfileName is null,
            "legacy default cleared in file");
        Check.True(harness.Vm.Profiles.Any(profile => profile.Name == "Game" && profile.MonitorIdentity == SlotB));
    }

    /// <summary>Construction plus initialization converges to the seeded per-monitor state.</summary>
    public static async Task LoadConvergesAfterInit()
    {
        var automation = new ApplicationAutomationSettings(
            [], [new MonitorProfileDefault(SlotA, "PA")], false);
        using var harness = new VmHarness(automation: automation);
        await harness.InitializeAsync();

        Check.Equal(SlotA, harness.Vm.SelectedMonitor!.Id.Value);
        Check.True(harness.Vm.VisibleProfiles.Count == 1 && harness.Vm.VisibleProfiles[0].Name == "PA",
            $"visible expected [PA], got [{string.Join(",", harness.Vm.VisibleProfiles.Select(profile => profile.Name))}]; profiles={harness.Vm.Profiles.Count}; profileStatus={harness.Vm.ProfileStatus}");
        Check.True(harness.Vm.DefaultAutomationProfile?.Name == "PA",
            $"default expected PA, got '{harness.Vm.DefaultAutomationProfile?.Name}'; automationStatus={harness.Vm.AutomationStatus}; profileStatus={harness.Vm.ProfileStatus}");
        Check.Equal("PA", harness.Vm.SelectedProfile?.Name);
    }
}
