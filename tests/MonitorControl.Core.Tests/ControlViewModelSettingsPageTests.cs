using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using MonitorControl.App.Services;
using MonitorControl.App.ViewModels;
using MonitorControl.Core.Abstractions;
using MonitorControl.Core.Models;
using MonitorControl.Core.Services;

namespace MonitorControl.Core.Tests;

/// <summary>
/// Headless ViewModel-level checks for the Settings page unidirectional refactor: appearance
/// intents apply-then-adopt-then-persist through a fake applier with a real temp-file store,
/// login-startup toggles adopt only on service success, and AutoDim failure rollback mirrors the
/// persisted preferences through the unified settings refresh. No monitors, no Avalonia app.
/// </summary>
internal static class ControlViewModelSettingsPageTests
{
    private static readonly MonitorId Slot = new("settings-page-slot");

    // --- Harness --------------------------------------------------------------

    private sealed class FakeMonitorBackend : IMonitorBackend
    {
        public ValueTask<IReadOnlyList<MonitorDescriptor>> DiscoverMonitorsAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<MonitorDescriptor>>([new MonitorDescriptor(Slot, "DELL U2415")]);

        public ValueTask<MonitorCapabilities> GetCapabilitiesAsync(MonitorId monitorId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new MonitorCapabilities(
                [new VcpFeature(0x10, "Brightness", VcpFeatureKind.Continuous, MaximumValue: 100)]));

        public ValueTask<VcpValue> ReadVcpAsync(MonitorId monitorId, byte code, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new VcpValue(code, 50, 100));

        public ValueTask WriteVcpAsync(MonitorId monitorId, byte code, uint value, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;
    }

    private sealed class FakeLoginStartupService : ILoginStartupService
    {
        public bool IsSupported { get; set; } = true;
        public bool Enabled { get; set; }
        public Exception? SetFailure { get; set; }
        public TaskCompletionSource? LoadGate { get; set; }

        public async ValueTask<bool> GetEnabledAsync(CancellationToken cancellationToken = default)
        {
            if (LoadGate is not null) await LoadGate.Task;
            return Enabled;
        }

        public ValueTask SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
        {
            if (SetFailure is not null) throw SetFailure;
            Enabled = enabled;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeAppearanceApplier : IAppearanceSettingsApplier
    {
        public List<(AppearanceMode Mode, AccentColor Accent)> Applied { get; } = [];
        public List<(AppearanceMode Mode, AccentColor Accent)> Attempts { get; } = [];
        public List<UiLanguage> Languages { get; } = [];
        public bool ThrowOnApply { get; set; }

        /// <summary>When set, the pack switches first and the apply then throws (partial apply).</summary>
        public bool ThrowAfterLanguageSwitch { get; set; }

        /// <summary>When set, the pair is recorded as applied and the apply then throws (theme mutated part-way).</summary>
        public bool PartialApplyThenThrow { get; set; }

        public void ApplyAppearance(AppearanceMode mode, AccentColor accent)
        {
            Attempts.Add((mode, accent));
            if (ThrowOnApply) throw new InvalidOperationException("theme apply failed (simulated)");
            Applied.Add((mode, accent));
            if (PartialApplyThenThrow) throw new InvalidOperationException("theme apply failed part-way (simulated)");
        }

        public bool IsAppearanceApplied(AppearanceMode mode, AccentColor accent) =>
            Applied.Count > 0 && Applied[^1] == (mode, accent);

        public void ApplyLanguage(UiLanguage language)
        {
            Languages.Add(language);
            LocalizationService.SetLanguage(language);
            if (ThrowAfterLanguageSwitch) throw new InvalidOperationException("language apply failed (simulated)");
        }
    }

    private sealed class ThrowingAppearanceStore : IAppearanceSettingsStore
    {
        public AppearanceSettings Load() => new(AppearanceMode.System, AccentColor.SoftBlue, UiLanguage.Chinese);
        public void Save(AppearanceSettings settings) => throw new IOException("simulated save failure");
    }

    private sealed class FakeAutoDimStore : IAutoDimSettingsStore
    {
        public AutoDimSettings Settings { get; set; } = AutoDimSettings.Default;
        public Exception? SaveFailure { get; set; }

        public ValueTask<AutoDimSettings> LoadAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Settings);

        public ValueTask<AutoDimSettingsSaveResult> SaveAsync(AutoDimSettings settings, CancellationToken cancellationToken = default)
        {
            if (SaveFailure is not null) return ValueTask.FromResult(AutoDimSettingsSaveResult.Failure(SaveFailure.Message));
            Settings = settings;
            return ValueTask.FromResult(AutoDimSettingsSaveResult.Success);
        }
    }

    private sealed class NullGateway : IBrightnessOutputOverrideGateway
    {
        public Task SetBrightnessOverrideAsync(MonitorId monitorId, double percent, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task ClearBrightnessOverrideAsync(MonitorId monitorId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task ForgetMonitorAsync(MonitorId monitorId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class NullPointerMonitor : IPointerMonitor
    {
        public ValueTask<MonitorId?> GetActiveMonitorIdAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult<MonitorId?>(null);
    }

    private sealed class EmptyLayoutProvider : IMonitorLayoutProvider
    {
        public ValueTask<IReadOnlyList<MonitorPlacement>> GetPlacementsAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<MonitorPlacement>>([]);
    }

    private sealed class Harness : IDisposable
    {
        private readonly string _directory;
        public FakeLoginStartupService Login { get; } = new();
        public FakeAppearanceApplier Applier { get; } = new();
        public AppearanceSettingsStore AppearanceFile { get; }
        public FakeAutoDimStore AutoDimStore { get; } = new();
        public ControlViewModel Vm { get; }

        public Harness(
            AppearanceSettings? appearance = null,
            IAppearanceSettingsStore? appearanceStore = null,
            AutoDimAvailability autoDimAvailability = AutoDimAvailability.RuntimeNotConnected,
            Action<FakeLoginStartupService>? configureLogin = null,
            bool withoutApplier = false)
        {
            configureLogin?.Invoke(Login);
            _directory = Path.Combine(Path.GetTempPath(), "freeosd-settings-tests-" + Guid.NewGuid().ToString("N"));
            AppearanceFile = new AppearanceSettingsStore(Path.Combine(_directory, "appearance-settings.json"));
            Vm = new ControlViewModel(
                new FakeMonitorBackend(),
                profileStore: new ProfileStore(Path.Combine(_directory, "Profiles")),
                curveStore: new CurveSettingsStore(Path.Combine(_directory, "Curves")),
                automationRuleStore: new AutomationRuleStore(Path.Combine(_directory, "automation-rules.json")),
                loginStartupService: Login,
                autoDimSettingsStore: AutoDimStore,
                autoDimAvailability: autoDimAvailability,
                appearanceSettings: appearance ?? new AppearanceSettings(AppearanceMode.System, AccentColor.SoftBlue, UiLanguage.Chinese),
                appearanceStore: appearanceStore ?? AppearanceFile,
                appearanceApplier: withoutApplier ? null : Applier);
        }

        public async Task WaitForAsync(Func<bool> condition, string what)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                if (condition()) return;
                await Task.Delay(20);
            }
            throw new InvalidOperationException($"Timed out waiting for: {what}");
        }

        public void Dispose()
        {
            Vm.Dispose();
            try { Directory.Delete(_directory, recursive: true); } catch (IOException) { }
        }
    }

    // --- Appearance store -------------------------------------------------------

    public static void AppearanceStoreDefaultsAndPerFieldFallback()
    {
        var directory = Path.Combine(Path.GetTempPath(), "freeosd-appearance-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = Path.Combine(directory, "appearance-settings.json");
            var store = new AppearanceSettingsStore(path);

            // Missing file -> documented defaults.
            Check.Equal(new AppearanceSettings(AppearanceMode.System, AccentColor.SoftBlue, UiLanguage.Chinese), store.Load());

            // Round-trip preserves all three values.
            store.Save(new AppearanceSettings(AppearanceMode.Dark, AccentColor.Charcoal, UiLanguage.Japanese));
            Check.Equal(new AppearanceSettings(AppearanceMode.Dark, AccentColor.Charcoal, UiLanguage.Japanese), store.Load());

            // Each malformed field falls back independently; valid fields survive.
            Directory.CreateDirectory(directory);
            File.WriteAllText(path, """{"Mode":"Light","Accent":"Nope","Language":"xx-YY"}""");
            var loaded = store.Load();
            Check.Equal(AppearanceMode.Light, loaded.Mode);
            Check.Equal(AccentColor.SoftBlue, loaded.Accent);
            Check.Equal(UiLanguage.Chinese, loaded.Language);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch (IOException) { }
        }
    }

    // --- Appearance intents -------------------------------------------------------

    public static async Task AppearanceIntentAppliesAdoptsAndPersists()
    {
        using var harness = new Harness();
        var vm = harness.Vm;
        await vm.LoginStartupLoadForTests;

        Check.Equal(AppearanceMode.System, vm.SelectedAppearanceOption?.Mode);

        vm.SelectedAppearanceOption = vm.AppearanceOptions.First(option => option.Mode == AppearanceMode.Dark);

        Check.Equal(1, harness.Applier.Applied.Count);
        Check.Equal((AppearanceMode.Dark, AccentColor.SoftBlue), harness.Applier.Applied[0]);
        Check.Equal(AppearanceMode.Dark, vm.SelectedAppearanceOption?.Mode);
        Check.Equal(AppearanceMode.Dark, harness.AppearanceFile.Load().Mode);
    }

    public static async Task AppearanceApplyFailureKeepsStoredSelectionAndFile()
    {
        using var harness = new Harness();
        var vm = harness.Vm;
        await vm.LoginStartupLoadForTests;

        harness.Applier.ThrowOnApply = true;
        vm.SelectedAppearanceOption = vm.AppearanceOptions.First(option => option.Mode == AppearanceMode.Light);

        // Picker, stored truth and file all stay on the previous value; nothing was persisted.
        Check.Equal(AppearanceMode.System, vm.SelectedAppearanceOption?.Mode);
        Check.Equal(AppearanceMode.System, harness.AppearanceFile.Load().Mode);

        // Once the applier recovers, the same intent succeeds.
        harness.Applier.ThrowOnApply = false;
        vm.SelectedAppearanceOption = vm.AppearanceOptions.First(option => option.Mode == AppearanceMode.Light);
        Check.Equal(AppearanceMode.Light, vm.SelectedAppearanceOption?.Mode);
        Check.Equal(AppearanceMode.Light, harness.AppearanceFile.Load().Mode);
    }

    public static async Task AppearanceSaveFailureKeepsAdoptedValue()
    {
        using var harness = new Harness(appearanceStore: new ThrowingAppearanceStore());
        var vm = harness.Vm;
        await vm.LoginStartupLoadForTests;

        vm.SelectedAccentOption = vm.AccentOptions.First(option => option.Color == AccentColor.SoftGreen);

        // Apply succeeded so the value is adopted in memory; the failed save is log-only.
        Check.Equal(AccentColor.SoftGreen, vm.SelectedAccentOption?.Color);
        Check.Equal(1, harness.Applier.Applied.Count);
    }

    public static async Task LanguageIntentSwitchesPackRebuildsOptionsAndPersists()
    {
        var original = LocalizationService.Instance.Language;
        try
        {
            using var harness = new Harness();
            var vm = harness.Vm;
            await vm.LoginStartupLoadForTests;

            vm.SelectedLanguageOption = vm.LanguageOptions.First(option => option.Language == UiLanguage.English);

            Check.Equal(1, harness.Applier.Languages.Count);
            Check.Equal(UiLanguage.English, LocalizationService.Instance.Language);
            Check.Equal(UiLanguage.English, vm.SelectedLanguageOption?.Language);
            Check.Equal(UiLanguage.English, harness.AppearanceFile.Load().Language);
            // Options were rebuilt for the new pack and the selection was restored by value.
            Check.Equal(3, vm.AppearanceOptions.Count);
            Check.Equal(AppearanceMode.System, vm.SelectedAppearanceOption?.Mode);
        }
        finally
        {
            LocalizationService.SetLanguage(original);
        }
    }

    // --- Login startup -------------------------------------------------------------

    public static async Task LoginStartupLoadAdoptsAndTogglePersists()
    {
        using var harness = new Harness(configureLogin: login => login.Enabled = true);
        var vm = harness.Vm;

        await vm.LoginStartupLoadForTests;
        Check.True(vm.LoginStartupEnabled);
        Check.True(vm.CanToggleLoginStartup);

        vm.ToggleLoginStartupCommand.Execute(null);
        await harness.WaitForAsync(() => !vm.LoginStartupEnabled, "toggle adopts disabled");
        Check.False(harness.Login.Enabled);
        Check.True(vm.LoginStartupStatus.Contains("已关闭"));
    }

    public static async Task LoginStartupToggleFailureRollsBack()
    {
        using var harness = new Harness(configureLogin: login => login.Enabled = true);
        var vm = harness.Vm;
        await vm.LoginStartupLoadForTests;

        harness.Login.SetFailure = new InvalidOperationException("simulated registry failure");
        vm.ToggleLoginStartupCommand.Execute(null);
        await harness.WaitForAsync(() => vm.LoginStartupStatus.Contains("失败"), "failure status shown");

        Check.True(vm.LoginStartupEnabled, "adopted value unchanged after failed toggle");
        Check.True(harness.Login.Enabled);
    }

    public static async Task LoginStartupUnsupportedStaysDisabled()
    {
        using var harness = new Harness(configureLogin: login => login.IsSupported = false);
        var vm = harness.Vm;

        await vm.LoginStartupLoadForTests;
        Check.False(vm.IsLoginStartupSupported);
        Check.False(vm.CanToggleLoginStartup);
        Check.True(vm.LoginStartupStatus.Contains("不支持"));
    }

    public static async Task LoginStartupToggleDuringLoadIsGated()
    {
        var gate = new TaskCompletionSource();
        using var harness = new Harness(configureLogin: login => login.LoadGate = gate);
        var vm = harness.Vm;

        // Load still in flight: the switch must not be toggleable yet.
        Check.False(vm.CanToggleLoginStartup);

        gate.SetResult();
        await vm.LoginStartupLoadForTests;
        Check.True(vm.CanToggleLoginStartup);
    }

    // --- AutoDim ---------------------------------------------------------------------

    public static async Task AutoDimToggleFailureRollsBackAndSuccessAdopts()
    {
        using var harness = new Harness(autoDimAvailability: AutoDimAvailability.Available);
        var vm = harness.Vm;
        await vm.LoginStartupLoadForTests;

        await using var policy = new AutoDimPolicyService(
            new NullGateway(), new NullPointerMonitor(), new EmptyLayoutProvider(), harness.AutoDimStore,
            pollInterval: TimeSpan.FromMilliseconds(20));
        vm.AttachAutoDimPolicy(policy);
        await harness.WaitForAsync(() => vm.CanToggleAutoDim, "autodim load completed");
        Check.False(vm.AutoDimEnabled);

        harness.AutoDimStore.SaveFailure = new InvalidOperationException("simulated save failure");
        vm.ToggleAutoDimCommand.Execute(null);
        await harness.WaitForAsync(() => vm.HasAutoDimStatus, "save-failure status shown");
        Check.False(vm.AutoDimEnabled, "switch stays off when the save fails");
        Check.False(harness.AutoDimStore.Settings.Enabled);

        harness.AutoDimStore.SaveFailure = null;
        vm.ToggleAutoDimCommand.Execute(null);
        await harness.WaitForAsync(() => vm.AutoDimEnabled, "toggle adopts enabled");
        Check.True(harness.AutoDimStore.Settings.Enabled);
    }

    public static async Task AutoDimApplyFailureReMirrorsEditors()
    {
        using var harness = new Harness(autoDimAvailability: AutoDimAvailability.Available);
        var vm = harness.Vm;
        await vm.LoginStartupLoadForTests;

        await using var policy = new AutoDimPolicyService(
            new NullGateway(), new NullPointerMonitor(), new EmptyLayoutProvider(), harness.AutoDimStore,
            pollInterval: TimeSpan.FromMilliseconds(20));
        vm.AttachAutoDimPolicy(policy);
        await harness.WaitForAsync(() => vm.CanEditAutoDimSettings, "autodim load completed");

        vm.AutoDimDimPercent = 55;
        Check.True(vm.CanApplyAutoDimSettings, "dirty editor enables Apply");

        harness.AutoDimStore.SaveFailure = new InvalidOperationException("simulated save failure");
        vm.ApplyAutoDimSettingsCommand.Execute(null);
        await harness.WaitForAsync(() => vm.HasAutoDimStatus, "save-failure status shown");

        // Editors re-mirror the persisted preferences: they never claim unsaved values.
        Check.Equal(25.0, vm.AutoDimDimPercent, 0.0001);
        Check.Equal(25.0, harness.AutoDimStore.Settings.DimBrightnessPercent, 0.0001);
    }

    public static async Task SettingsRefreshKeepsDirtyEditorsAndStatusText()
    {
        using var harness = new Harness(autoDimAvailability: AutoDimAvailability.UnavailablePlatform);
        var vm = harness.Vm;
        await vm.LoginStartupLoadForTests;
        await vm.LoadAutoDimAsync();

        var statusBefore = vm.AutoDimStatus;
        Check.True(vm.HasAutoDimStatus, "unavailable platform explains itself");

        vm.AutoDimDimPercent = 55;
        vm.RefreshSettingsPageState();

        // Draft exception: the dirty editor survives a rebuild untouched, and the rebuild never
        // overwrites a status line a flow just wrote.
        Check.Equal(55.0, vm.AutoDimDimPercent, 0.0001);
        Check.Equal(statusBefore, vm.AutoDimStatus);
    }

    // --- Review regressions ---------------------------------------------------------

    public static async Task FailedApplyReraisesSelectionNotification()
    {
        using var harness = new Harness();
        var vm = harness.Vm;
        await vm.LoginStartupLoadForTests;

        var notifications = new List<string?>();
        vm.PropertyChanged += (_, change) => notifications.Add(change.PropertyName);

        harness.Applier.ThrowOnApply = true;
        vm.SelectedAppearanceOption = vm.AppearanceOptions.First(option => option.Mode == AppearanceMode.Light);

        // The selection field never changed, so only an unconditional re-read can tell the
        // TwoWay-bound picker to revert its visual selection to the stored value.
        Check.True(notifications.Contains(nameof(ControlViewModel.SelectedAppearanceOption)),
            "failed apply must re-raise SelectedAppearanceOption so the picker reverts");
        Check.Equal(AppearanceMode.System, vm.SelectedAppearanceOption?.Mode);
    }

    public static async Task LanguageRebuildNotifiesOptionsBeforeSelections()
    {
        var original = LocalizationService.Instance.Language;
        try
        {
            using var harness = new Harness();
            var vm = harness.Vm;
            await vm.LoginStartupLoadForTests;

            var notifications = new List<string?>();
            vm.PropertyChanged += (_, change) => notifications.Add(change.PropertyName);

            vm.SelectedLanguageOption = vm.LanguageOptions.First(option => option.Language == UiLanguage.English);

            // ItemsSource (new option arrays) must be announced before selections taken from
            // those arrays, or the combobox drops the selection to null. Last occurrences: the
            // derived-state re-read at the end of the rebuild must not re-raise Options after
            // the selections either.
            var optionsIndex = notifications.LastIndexOf(nameof(ControlViewModel.AppearanceOptions));
            var selectionIndex = notifications.LastIndexOf(nameof(ControlViewModel.SelectedAppearanceOption));
            Check.True(optionsIndex >= 0 && selectionIndex > optionsIndex,
                $"expected AppearanceOptions before SelectedAppearanceOption, got options={optionsIndex} selection={selectionIndex}");
        }
        finally
        {
            LocalizationService.SetLanguage(original);
        }
    }

    public static async Task LanguageFanOutPrecedesSelectionChange()
    {
        var original = LocalizationService.Instance.Language;
        try
        {
            using var harness = new Harness();
            var vm = harness.Vm;
            await vm.LoginStartupLoadForTests;

            // A hand-built control stands in for the loaded monitor controls: driving a real
            // monitor load needs the UI dispatcher, which headless checks deliberately avoid.
            var control = new VcpControlViewModel(
                vm, 0x60, "Input", isContinuous: false, Slot, maximum: 10, errorText: null,
                currentValue: 1, options: [new VcpValueOption(1, "HDMI 1")]);
            vm.ContinuousControls.Add(control);

            var order = new List<string>();
            var option = control.Options[0];
            option.PropertyChanged += (_, _) => order.Add("OPTION");
            vm.PropertyChanged += (_, change) =>
            {
                if (change.PropertyName == nameof(ControlViewModel.SelectedLanguageOption))
                    order.Add("SELECTED_LANGUAGE");
            };

            vm.SelectedLanguageOption = vm.LanguageOptions.First(option => option.Language == UiLanguage.English);

            // The window cycles the input-source picker on SelectedLanguageOption; the option
            // labels must already be re-notified by then or the shown label stays stale.
            var optionIndex = order.IndexOf("OPTION");
            var selectionIndex = order.IndexOf("SELECTED_LANGUAGE");
            Check.True(optionIndex >= 0 && selectionIndex > optionIndex,
                $"expected option localization before SelectedLanguageOption, got option={optionIndex} selection={selectionIndex}");
        }
        finally
        {
            LocalizationService.SetLanguage(original);
        }
    }

    public static async Task LanguageApplyFailureRollsBackPackAndKeepsStored()
    {
        var original = LocalizationService.Instance.Language;
        try
        {
            using var harness = new Harness();
            var vm = harness.Vm;
            await vm.LoginStartupLoadForTests;

            harness.Applier.ThrowAfterLanguageSwitch = true;
            vm.SelectedLanguageOption = vm.LanguageOptions.First(option => option.Language == UiLanguage.English);

            // Partial apply (pack switched, then threw): pack rolls back, nothing adopted/persisted.
            Check.Equal(original, LocalizationService.Instance.Language);
            Check.Equal(UiLanguage.Chinese, vm.SelectedLanguageOption?.Language);
            Check.Equal(UiLanguage.Chinese, harness.AppearanceFile.Load().Language);
        }
        finally
        {
            LocalizationService.SetLanguage(original);
        }
    }

    public static async Task OptionsBuildFailureRetriesOnNextRefresh()
    {
        var original = LocalizationService.Instance.Language;
        try
        {
            using var harness = new Harness();
            var vm = harness.Vm;
            await vm.LoginStartupLoadForTests;

            var chineseLabel = vm.AppearanceOptions[0].Label;
            vm.FailSettingsOptionsBuildForTests = true;
            vm.SelectedLanguageOption = vm.LanguageOptions.First(option => option.Language == UiLanguage.English);

            // Build failed mid-refresh: labels are still the old language's (marker not stamped).
            Check.Equal(chineseLabel, vm.AppearanceOptions[0].Label);

            vm.FailSettingsOptionsBuildForTests = false;
            vm.RefreshSettingsPageState();

            Check.True(vm.AppearanceOptions[0].Label != chineseLabel,
                "next refresh must retry the failed options build");
            Check.Equal(AppearanceMode.System, vm.SelectedAppearanceOption?.Mode);
        }
        finally
        {
            LocalizationService.SetLanguage(original);
        }
    }

    public static async Task StoredButUnappliedValueStaysRetryable()
    {
        using var harness = new Harness();
        var vm = harness.Vm;
        await vm.LoginStartupLoadForTests;

        // Startup-apply-failure analogue: the stored (System, SoftBlue) was never applied.
        Check.False(vm.StoredAppearanceIsApplied);
        harness.Applier.ThrowOnApply = true;
        vm.SelectedAppearanceOption = vm.AppearanceOptions.First(option => option.Mode == AppearanceMode.Dark);
        Check.Equal(0, harness.Applier.Applied.Count);
        Check.False(vm.StoredAppearanceIsApplied);

        harness.Applier.ThrowOnApply = false;
        vm.SelectedAppearanceOption = vm.AppearanceOptions.First(option => option.Mode == AppearanceMode.System);

        // Re-picking the stored value must retry the apply instead of no-oping on equality.
        Check.True(harness.Applier.Applied.Contains((AppearanceMode.System, AccentColor.SoftBlue)),
            "re-pick of stored-but-unapplied value must retry the apply");
        Check.True(vm.StoredAppearanceIsApplied);
    }

    public static async Task MissingApplierDoesNotAdoptOrPersist()
    {
        using var harness = new Harness(withoutApplier: true);
        var vm = harness.Vm;
        await vm.LoginStartupLoadForTests;

        vm.SelectedAppearanceOption = vm.AppearanceOptions.First(option => option.Mode == AppearanceMode.Dark);
        vm.SelectedAccentOption = vm.AccentOptions.First(option => option.Color == AccentColor.SoftGreen);
        vm.SelectedLanguageOption = vm.LanguageOptions.First(option => option.Language == UiLanguage.English);

        Check.Equal(AppearanceMode.System, vm.SelectedAppearanceOption?.Mode);
        Check.Equal(AccentColor.SoftBlue, vm.SelectedAccentOption?.Color);
        Check.Equal(UiLanguage.Chinese, vm.SelectedLanguageOption?.Language);
        Check.Equal(AppearanceMode.System, harness.AppearanceFile.Load().Mode);
        Check.Equal(UiLanguage.Chinese, harness.AppearanceFile.Load().Language);
    }

    public static async Task SuppressedSetterIsIgnored()
    {
        using var harness = new Harness();
        var vm = harness.Vm;
        await vm.LoginStartupLoadForTests;

        // Simulates a binding write-back arriving while the page state is being rebuilt.
        var flag = typeof(ControlViewModel).GetField(
            "_suppressSettingsPageWriteBack", BindingFlags.NonPublic | BindingFlags.Instance);
        Check.True(flag is not null, "suppression field must exist");
        flag!.SetValue(vm, true);
        try
        {
            vm.SelectedAppearanceOption = vm.AppearanceOptions.First(option => option.Mode == AppearanceMode.Dark);
        }
        finally
        {
            flag.SetValue(vm, false);
        }

        Check.Equal(0, harness.Applier.Attempts.Count);
        Check.Equal(AppearanceMode.System, vm.SelectedAppearanceOption?.Mode);
    }

    // --- Round-2 review regressions ---------------------------------------------------

    public static async Task AppliedStoredValueIsNoOp()
    {
        using var harness = new Harness();
        var vm = harness.Vm;
        await vm.LoginStartupLoadForTests;

        vm.SelectedAppearanceOption = vm.AppearanceOptions.First(option => option.Mode == AppearanceMode.Dark);
        Check.Equal(1, harness.Applier.Attempts.Count);

        // Re-picking the already-applied stored mode/accent must not re-apply or re-persist.
        harness.Applier.Attempts.Clear();
        vm.SelectedAppearanceOption = vm.AppearanceOptions.First(option => option.Mode == AppearanceMode.Dark);
        Check.Equal(0, harness.Applier.Attempts.Count);

        vm.SelectedAccentOption = vm.AccentOptions.First(option => option.Color == AccentColor.SoftGreen);
        Check.Equal(1, harness.Applier.Attempts.Count);
        harness.Applier.Attempts.Clear();
        vm.SelectedAccentOption = vm.AccentOptions.First(option => option.Color == AccentColor.SoftGreen);
        Check.Equal(0, harness.Applier.Attempts.Count);
    }

    public static async Task LanguageChangedSignalOnlyOnSwitch()
    {
        var original = LocalizationService.Instance.Language;
        try
        {
            using var harness = new Harness();
            var vm = harness.Vm;
            await vm.LoginStartupLoadForTests;

            var signals = 0;
            vm.SettingsLanguageChanged += (_, _) => signals++;

            // Ordinary refreshes re-raise SelectedLanguageOption but must not signal a switch.
            vm.RefreshSettingsPageState();
            Check.Equal(0, signals);

            harness.Applier.ThrowAfterLanguageSwitch = true;
            vm.SelectedLanguageOption = vm.LanguageOptions.First(option => option.Language == UiLanguage.English);
            Check.Equal(0, signals);
            Check.Equal(UiLanguage.Chinese, vm.SelectedLanguageOption?.Language);

            harness.Applier.ThrowAfterLanguageSwitch = false;
            vm.SelectedLanguageOption = vm.LanguageOptions.First(option => option.Language == UiLanguage.English);
            Check.Equal(1, signals);
        }
        finally
        {
            LocalizationService.SetLanguage(original);
        }
    }

    public static async Task FanOutFailureIsolatedAndRetryable()
    {
        var original = LocalizationService.Instance.Language;
        try
        {
            using var harness = new Harness();
            var vm = harness.Vm;
            await vm.LoginStartupLoadForTests;

            var control = new VcpControlViewModel(
                vm, 0x60, "Input", isContinuous: false, Slot, maximum: 10, errorText: null,
                currentValue: 1, options: [new VcpValueOption(1, "HDMI 1")]);
            vm.ContinuousControls.Add(control);
            var option = control.Options[0];

            var notifications = 0;
            System.ComponentModel.PropertyChangedEventHandler throwing = (_, _) =>
            {
                notifications++;
                throw new InvalidOperationException("simulated subscriber failure");
            };
            option.PropertyChanged += throwing;

            // The throwing subscriber is isolated: the intent adopts/persists and completes.
            vm.SelectedLanguageOption = vm.LanguageOptions.First(option => option.Language == UiLanguage.English);
            Check.True(notifications >= 1, "fan-out reached the throwing subscriber");
            Check.Equal(UiLanguage.English, vm.SelectedLanguageOption?.Language);
            Check.Equal(UiLanguage.English, harness.AppearanceFile.Load().Language);

            // Same-language re-pick retries the incomplete fan-out (removed thrower now counts).
            option.PropertyChanged -= throwing;
            var retried = 0;
            option.PropertyChanged += (_, _) => retried++;
            vm.SelectedLanguageOption = vm.LanguageOptions.First(option => option.Language == UiLanguage.English);
            Check.True(retried >= 1, "same-language re-pick must retry the incomplete fan-out");

            // Completed now: a further re-pick does not re-run the fan-out.
            vm.SelectedLanguageOption = vm.LanguageOptions.First(option => option.Language == UiLanguage.English);
            Check.Equal(1, retried);
        }
        finally
        {
            LocalizationService.SetLanguage(original);
        }
    }

    public static async Task PartialApplyInvalidatesAppliedPair()
    {
        using var harness = new Harness();
        var vm = harness.Vm;
        await vm.LoginStartupLoadForTests;

        // The fake records the pair as applied, then throws — simulating a theme mutated
        // part-way. The stored pair must read as unapplied so re-picking it retries.
        harness.Applier.PartialApplyThenThrow = true;
        vm.SelectedAppearanceOption = vm.AppearanceOptions.First(option => option.Mode == AppearanceMode.Dark);
        Check.Equal(AppearanceMode.System, vm.SelectedAppearanceOption?.Mode);
        Check.False(harness.Applier.IsAppearanceApplied(AppearanceMode.System, AccentColor.SoftBlue),
            "partial apply must not leave the stored pair reading as applied");
        Check.False(vm.StoredAppearanceIsApplied);

        harness.Applier.PartialApplyThenThrow = false;
        vm.SelectedAppearanceOption = vm.AppearanceOptions.First(option => option.Mode == AppearanceMode.System);
        Check.True(vm.StoredAppearanceIsApplied);
    }

    public static async Task QueuedWriteBackFromRebuildIsSwallowed()
    {
        using var harness = new Harness();
        var vm = harness.Vm;
        await vm.LoginStartupLoadForTests;

        var gateField = typeof(ControlViewModel).GetField(
            "_settingsPageRefreshGate", BindingFlags.NonPublic | BindingFlags.Instance);
        var epoch = typeof(ControlViewModel).GetField(
            "_settingsRefreshEpoch", BindingFlags.NonPublic | BindingFlags.Instance);
        Check.True(gateField is not null && epoch is not null, "refresh gate/epoch fields must exist");
        var gate = gateField!.GetValue(vm); // the gate object itself, not the FieldInfo

        var systemOption = vm.AppearanceOptions.First(option => option.Mode == AppearanceMode.System);
        Monitor.Enter(gate);
        Task setterTask;
        try
        {
            using var started = new ManualResetEventSlim();
            setterTask = Task.Run(() =>
            {
                started.Set();
                vm.SelectedAppearanceOption = systemOption;
            });
            // Synchronous wait: the gate must be released by the thread that took it, so no
            // await may resume this method onto another thread while holding it. The setter
            // captures the epoch as its first step, so once it has started and had a grace
            // interval to reach the gate, simulate the rebuild's epoch bump.
            if (!started.Wait(TimeSpan.FromSeconds(10)))
                throw new InvalidOperationException("setter thread never started");
            Thread.Sleep(1000);
            epoch!.SetValue(vm, (long)epoch.GetValue(vm)! + 1); // a rebuild ran while queued
        }
        finally
        {
            Monitor.Exit(gate);
        }
        await setterTask;

        // Marshalled write-back of the value the rebuild installed: swallowed, no phantom apply.
        Check.Equal(0, harness.Applier.Attempts.Count);

        // A genuine re-pick afterwards (epoch stable, stored-but-unapplied) still retries.
        vm.SelectedAppearanceOption = systemOption;
        Check.Equal(1, harness.Applier.Attempts.Count);
    }
}
