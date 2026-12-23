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

namespace MonitorControl.Core.Tests;

/// <summary>
/// Headless ViewModel-level checks for the Control page (VCP picture controls, HDR toggle,
/// resolution / refresh-rate pickers): capability-driven control building and panel projection,
/// slider debounce write + readback adoption and failure rollback, discrete draft/apply/cancel,
/// resolution-to-refresh-rate population, HDR adopt-only-on-readback, and clear-on-unselect.
/// Characterization tests: they pin current behavior before the unidirectional refactor and must
/// keep passing after it. Regression tests for the refactor itself are marked as such below.
/// </summary>
internal static class ControlViewModelControlPageTests
{
    private static readonly MonitorId Slot = new("control-page-slot");

    // --- Harness --------------------------------------------------------------

    private sealed class FakeMonitorBackend : IMonitorBackend
    {
        private readonly object _gate = new();
        private readonly Dictionary<byte, uint> _values = new()
        {
            [0x10] = 50, [0x12] = 40, [0x16] = 80, [0x18] = 80, [0x1A] = 80, [0x60] = 0x0F, [0x14] = 0x05
        };

        public List<(byte Code, uint Value)> Writes { get; } = [];
        public HashSet<byte> FailWriteCodes { get; } = [];

        public ValueTask<IReadOnlyList<MonitorDescriptor>> DiscoverMonitorsAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<MonitorDescriptor>>([new MonitorDescriptor(Slot, "DELL U2415")]);

        public ValueTask<MonitorCapabilities> GetCapabilitiesAsync(MonitorId monitorId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new MonitorCapabilities(
            [
                new VcpFeature(0x10, "Brightness", VcpFeatureKind.Continuous, MaximumValue: 100),
                new VcpFeature(0x12, "Contrast", VcpFeatureKind.Continuous, MaximumValue: 100),
                new VcpFeature(0x16, "Red Gain", VcpFeatureKind.Continuous, MaximumValue: 100),
                new VcpFeature(0x18, "Green Gain", VcpFeatureKind.Continuous, MaximumValue: 100),
                new VcpFeature(0x1A, "Blue Gain", VcpFeatureKind.Continuous, MaximumValue: 100),
                new VcpFeature(0x14, "Color Temperature", VcpFeatureKind.NonContinuous,
                    EnumeratedValues: new Dictionary<uint, string> { [0x05] = "6500 K" }),
                new VcpFeature(0x60, "Input Source", VcpFeatureKind.NonContinuous,
                    EnumeratedValues: new Dictionary<uint, string> { [0x0F] = "DisplayPort 1", [0x11] = "HDMI 1" })
            ]));

        public ValueTask<VcpValue> ReadVcpAsync(MonitorId monitorId, byte code, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                var current = _values.TryGetValue(code, out var value) ? value : 0u;
                return ValueTask.FromResult(new VcpValue(code, current, 100));
            }
        }

        public ValueTask WriteVcpAsync(MonitorId monitorId, byte code, uint value, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                if (FailWriteCodes.Contains(code))
                    throw new InvalidOperationException("simulated VCP write failure");
                Writes.Add((code, value));
                _values[code] = value;
            }
            return ValueTask.CompletedTask;
        }

        public bool HasWritten(byte code, uint value)
        {
            lock (_gate) return Writes.Any(write => write.Code == code && write.Value == value);
        }
    }

    private sealed class FakeDisplaySettingsBackend : IPlatformDisplaySettingsBackend
    {
        private static readonly IReadOnlyDictionary<string, string> NoPlatformData = new Dictionary<string, string>();

        public bool HdrEnabled { get; set; }
        /// <summary>When false, SetHdrStateAsync silently keeps the old state (readback mismatch).</summary>
        public bool HdrSetStores { get; set; } = true;

        public static DisplayMode Mode(string id, int width, int height, uint hz, bool isCurrent = false) =>
            new(id, width, height, 32, hz, 1, 0, 0, NoPlatformData, isCurrent);

        public IReadOnlyList<DisplayMode> Modes { get; } =
        [
            Mode("cur240", 2560, 1440, 240, isCurrent: true),
            Mode("a144", 2560, 1440, 144),
            Mode("b240", 1920, 1080, 240),
            Mode("b60", 1920, 1080, 60)
        ];

        public ValueTask<PlatformDisplayCapabilities> GetCapabilitiesAsync(MonitorId monitorId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new PlatformDisplayCapabilities(
                CapabilityAvailability.Supported, CapabilityAvailability.Supported,
                CapabilityAvailability.Supported, CapabilityAvailability.Supported,
                CapabilityAvailability.Supported));

        public ValueTask<IReadOnlyList<DisplayMode>> GetAvailableModesAsync(MonitorId monitorId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Modes);

        public ValueTask<DisplayModeTrial> ApplyDisplayModeTrialAsync(string trialId, MonitorId monitorId, DisplayMode requestedMode,
            DisplayModeChangeKind changeKind, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("unused in this check");

        public ValueTask ConfirmDisplayModeTrialAsync(string trialId, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask RestoreDisplayModeTrialAsync(string trialId) => ValueTask.CompletedTask;

        public ValueTask<HdrState> GetHdrStateAsync(MonitorId monitorId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new HdrState(IsSupported: true, IsEnabled: HdrEnabled));

        public ValueTask SetHdrStateAsync(MonitorId monitorId, bool enabled, CancellationToken cancellationToken = default)
        {
            if (HdrSetStores) HdrEnabled = enabled;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Harness : IDisposable
    {
        private readonly string _directory;
        public FakeMonitorBackend Backend { get; } = new();
        public FakeDisplaySettingsBackend Display { get; } = new();
        public ControlViewModel Vm { get; }

        public Harness(bool withDisplayBackend = true)
        {
            _directory = Path.Combine(Path.GetTempPath(), "freeosd-control-tests-" + Guid.NewGuid().ToString("N"));
            Vm = new ControlViewModel(
                Backend,
                displaySettingsBackend: withDisplayBackend ? Display : null,
                profileStore: new ProfileStore(Path.Combine(_directory, "Profiles")),
                curveStore: new CurveSettingsStore(Path.Combine(_directory, "Curves")),
                automationRuleStore: new AutomationRuleStore(Path.Combine(_directory, "automation-rules.json")));
        }

        public async Task InitializeAsync()
        {
            await Vm.InitializeAsync();
            await WaitForAsync(
                () => !Vm.IsLoading && Vm.ContinuousControls.Count > 0,
                "VCP controls loaded");
            if (Vm.HasRefreshRateSection)
            {
                await WaitForAsync(() => Vm.ResolutionModes.Count > 0, "display modes loaded");
            }
        }

        public async Task WaitForAsync(Func<bool> condition, string what)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                if (condition()) return;
                await Task.Delay(25);
            }
            throw new InvalidOperationException(
                $"Timed out waiting for: {what}. status={Vm.StatusText}; controls={Vm.ContinuousControls.Count};" +
                $" errors={string.Join(",", Vm.ContinuousControls.Concat<VcpControlViewModel>(Vm.DiscreteControls).Select(c => c.ErrorText).OfType<string>())}");
        }

        public VcpControlViewModel Brightness =>
            Vm.ContinuousControls.First(control => control.Code == 0x10);

        public VcpControlViewModel InputSource =>
            Vm.DiscreteControls.First(control => control.Code == 0x60);

        public void Dispose()
        {
            Vm.Dispose();
            try { Directory.Delete(_directory, recursive: true); } catch (IOException) { }
        }
    }

    // --- Characterization tests -------------------------------------------------

    /// <summary>Capability codes become controls; the panel projection hides the RGB gains.</summary>
    public static async Task ControlsBuiltFromCapabilitiesAndPanelProjection()
    {
        using var harness = new Harness();
        await harness.InitializeAsync();

        var codes = harness.Vm.ContinuousControls.Select(control => control.Code).ToArray();
        Check.True(codes.SequenceEqual(new byte[] { 0x10, 0x12, 0x16, 0x18, 0x1A }),
            $"continuous codes were {string.Join(",", codes.Select(c => c.ToString("X2")))}");
        Check.True(harness.Vm.ControlPanelContinuousControls.Select(control => control.Code)
                .SequenceEqual(new byte[] { 0x10, 0x12 }),
            "panel projection must hide RGB gains 0x16/0x18/0x1A");
        Check.Equal(50.0, harness.Brightness.Value);
        Check.Equal(0x0Fu, harness.InputSource.SelectedOption?.Value ?? 999u);
        Check.True(harness.Vm.HasInputSource);
    }

    /// <summary>Slider drag is a draft; the debounced write adopts the confirmed value on readback.</summary>
    public static async Task SliderDebounceWritesAndAdoptsConfirmedValue()
    {
        using var harness = new Harness();
        await harness.InitializeAsync();

        harness.Brightness.Value = 80;
        await harness.WaitForAsync(() => harness.Backend.HasWritten(0x10, 80), "brightness 80 written");
        await harness.WaitForAsync(
            () => harness.Brightness.TryGetConfirmedValue(out var confirmed) && confirmed == 80,
            "brightness 80 adopted as confirmed");
        Check.Equal(80.0, harness.Brightness.Value);
    }

    /// <summary>A failed slider write rolls the display back to the last confirmed value.</summary>
    public static async Task SliderWriteFailureRollsBackToConfirmedValue()
    {
        using var harness = new Harness();
        await harness.InitializeAsync();
        harness.Backend.FailWriteCodes.Add(0x10);

        harness.Brightness.Value = 80;
        await harness.WaitForAsync(() => harness.Brightness.Value == 50.0, "slider rolled back to confirmed 50");
        Check.True(harness.Brightness.HasError, "failed write must surface an error on the control");
    }

    /// <summary>Discrete selection is a draft until Apply; cancelling the confirmation restores it.</summary>
    public static async Task DiscreteCancelRestoresConfirmedSelection()
    {
        using var harness = new Harness();
        await harness.InitializeAsync();
        harness.Vm.ConfirmInputSourceAsync = _ => Task.FromResult(false);

        var hdmi = harness.InputSource.Options.First(option => option.Value == 0x11);
        harness.InputSource.SelectedOption = hdmi;
        Check.False(harness.Backend.HasWritten(0x60, 0x11), "draft selection must not write hardware");

        harness.InputSource.ApplyCommand.Execute(null);
        await harness.WaitForAsync(
            () => harness.InputSource.SelectedOption?.Value == 0x0Fu,
            "cancelled discrete draft restored to confirmed DisplayPort");
        Check.False(harness.Backend.HasWritten(0x60, 0x11), "cancelled apply must not write hardware");
    }

    /// <summary>Confirming the input-source prompt writes the draft and adopts it.</summary>
    public static async Task DiscreteApplyWritesAndAdopts()
    {
        using var harness = new Harness();
        await harness.InitializeAsync();
        harness.Vm.ConfirmInputSourceAsync = _ => Task.FromResult(true);

        harness.InputSource.SelectedOption =
            harness.InputSource.Options.First(option => option.Value == 0x11);
        harness.InputSource.ApplyCommand.Execute(null);
        await harness.WaitForAsync(() => harness.Backend.HasWritten(0x60, 0x11), "input source written");
        await harness.WaitForAsync(
            () => harness.InputSource.TryGetConfirmedValue(out var confirmed) && confirmed == 0x11,
            "input source adopted as confirmed");
    }

    /// <summary>Initial mode selections follow the current mode; switching resolution repopulates rates.</summary>
    public static async Task ResolutionSelectionPopulatesRefreshRates()
    {
        using var harness = new Harness();
        await harness.InitializeAsync();

        Check.Equal("cur240", harness.Vm.SelectedResolutionMode?.ModeId);
        Check.Equal("cur240", harness.Vm.SelectedRefreshRateMode?.ModeId);

        var target = harness.Vm.ResolutionModes.First(mode => mode.Width == 1920);
        harness.Vm.SelectedResolutionMode = target;
        await harness.WaitForAsync(
            () => harness.Vm.RefreshRateModes.Count == 2 &&
                  harness.Vm.RefreshRateModes.All(mode => mode.Width == 1920),
            "refresh rates repopulated for 1920x1080");
        Check.True(harness.Vm.SelectedRefreshRateMode is not null, "a refresh rate stays selected");
    }

    /// <summary>HDR toggle adopts only the readback state; a mismatch keeps the old state.</summary>
    public static async Task HdrToggleAdoptsOnlyOnReadbackMatch()
    {
        using var harness = new Harness();
        await harness.InitializeAsync();
        Check.True(harness.Vm.IsHdrSupported);
        Check.False(harness.Vm.IsHdrEnabled);

        harness.Display.HdrSetStores = false;
        harness.Vm.ToggleHdrCommand.Execute(null);
        await harness.WaitForAsync(
            () => harness.Vm.HdrStatus.Contains("失败"),
            "HDR mismatch failure status shown");
        Check.False(harness.Vm.IsHdrEnabled, "mismatched HDR write must not adopt");

        harness.Display.HdrSetStores = true;
        harness.Vm.ToggleHdrCommand.Execute(null);
        await harness.WaitForAsync(() => harness.Vm.IsHdrEnabled, "HDR enabled adopted after matching readback");
    }

    // --- Refactor regressions ---------------------------------------------------

    /// <summary>Rebuilds must not overwrite dirty drafts (slider drag, discrete selection) or status text.</summary>
    public static async Task RefreshKeepsDirtyDraftsAndStatusText()
    {
        using var harness = new Harness();
        await harness.InitializeAsync();

        harness.Brightness.Value = 80; // draft; debounced write still pending
        harness.InputSource.SelectedOption =
            harness.InputSource.Options.First(option => option.Value == 0x11);
        var statusBefore = harness.Vm.RefreshRateStatusText;

        harness.Vm.RefreshControlPageState();

        Check.Equal(80.0, harness.Brightness.Value);
        Check.True(harness.Brightness.TryGetConfirmedValue(out var confirmed) && confirmed == 50,
            "refresh must not adopt the slider draft as confirmed");
        Check.Equal(0x11u, harness.InputSource.SelectedOption?.Value ?? 999u);
        Check.Equal(statusBefore, harness.Vm.RefreshRateStatusText);
    }

    /// <summary>Intent setters arriving under rebuild suppression are write-backs and are ignored.</summary>
    public static async Task SuppressedIntentSettersAreIgnored()
    {
        using var harness = new Harness();
        await harness.InitializeAsync();

        var flag = typeof(ControlViewModel).GetField(
            "_suppressControlPageWriteBack", BindingFlags.NonPublic | BindingFlags.Instance);
        Check.True(flag is not null, "control-page suppression field must exist");
        flag!.SetValue(harness.Vm, true);
        try
        {
            harness.Vm.SelectedResolutionMode =
                harness.Vm.ResolutionModes.First(mode => mode.Width == 1920);
            harness.Vm.SelectedRefreshRateMode =
                harness.Vm.RefreshRateModes.First(mode => mode.ModeId == "a144");
        }
        finally
        {
            flag.SetValue(harness.Vm, false);
        }

        Check.Equal("cur240", harness.Vm.SelectedResolutionMode?.ModeId);
        Check.Equal("cur240", harness.Vm.SelectedRefreshRateMode?.ModeId);
    }

    /// <summary>Null assignments are picker clear write-backs: ignored by all control-page intent setters.</summary>
    public static async Task NullWriteBacksAreIgnored()
    {
        using var harness = new Harness();
        await harness.InitializeAsync();

        harness.InputSource.SelectedOption =
            harness.InputSource.Options.First(option => option.Value == 0x11);

        harness.Vm.SelectedResolutionMode = null;
        harness.Vm.SelectedRefreshRateMode = null;
        harness.InputSource.SelectedOption = null;

        Check.Equal("cur240", harness.Vm.SelectedResolutionMode?.ModeId);
        Check.Equal("cur240", harness.Vm.SelectedRefreshRateMode?.ModeId);
        Check.Equal(0x11u, harness.InputSource.SelectedOption?.Value ?? 999u);
    }

    /// <summary>
    /// A write-back queued behind a rebuild (epoch moved, value carries the installed ModeId) is
    /// swallowed; a genuine same-ModeId pick with a stable epoch still applies afterwards.
    /// </summary>
    public static async Task QueuedWriteBackFromRebuildIsSwallowed()
    {
        using var harness = new Harness();
        await harness.InitializeAsync();
        var vm = harness.Vm;

        var gateField = typeof(ControlViewModel).GetField(
            "_controlPageRefreshGate", BindingFlags.NonPublic | BindingFlags.Instance);
        Check.True(gateField is not null, "control refresh gate field must exist");
        var gate = gateField!.GetValue(vm);

        var installed = vm.SelectedResolutionMode;
        Check.True(installed is not null);
        // Same ModeId, different instance: a genuine pick would replace the draft reference.
        var lookalike = FakeDisplaySettingsBackend.Mode(installed!.ModeId, 999, 999, 60);

        // Deterministic queueing: hold the gate on this thread, start the setter on a dedicated
        // thread, and spin until that thread is observed blocked acquiring the gate (its epoch
        // capture precedes the lock in the setter, so blocked == captured). Then run a REAL
        // rebuild (reentrant on this thread) to bump the epoch before releasing the gate.
        Monitor.Enter(gate!);
        var setterThread = new Thread(() => vm.SelectedResolutionMode = lookalike) { IsBackground = true };
        try
        {
            setterThread.Start();
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while ((setterThread.ThreadState & ThreadState.WaitSleepJoin) == 0)
            {
                if (DateTime.UtcNow > deadline)
                    throw new InvalidOperationException("setter thread never blocked on the refresh gate");
                Thread.Yield();
            }
            vm.RefreshControlPageState(); // the rebuild that ran while the write-back queued
        }
        finally
        {
            Monitor.Exit(gate!);
        }
        setterThread.Join();

        Check.True(ReferenceEquals(installed, vm.SelectedResolutionMode),
            "queued write-back carrying the installed ModeId must be swallowed");

        vm.SelectedResolutionMode = lookalike;
        Check.True(ReferenceEquals(lookalike, vm.SelectedResolutionMode),
            "genuine pick with a stable epoch must apply");
    }

    /// <summary>
    /// An external write adopting over a dirty draft advances only the confirmed value; the
    /// draft on screen survives and resolves through its own debounced write. (Before the
    /// guard, the curve/profile adoption silently overwrote the in-flight drag.)
    /// </summary>
    public static async Task ExternalAdoptionOverDirtyDraftKeepsDraft()
    {
        using var harness = new Harness();
        await harness.InitializeAsync();

        // Continuous: drag to 80 (debounce pending), then a background write confirms 60.
        harness.Brightness.Value = 80;
        harness.Brightness.SetReadValue(60);
        Check.Equal(80.0, harness.Brightness.Value);
        Check.True(harness.Brightness.TryGetConfirmedValue(out var confirmed) && confirmed == 60,
            "confirmed value must advance underneath the dirty draft");
        // The pending debounced drag still fires and wins.
        await harness.WaitForAsync(() => harness.Backend.HasWritten(0x10, 80), "drag written after adoption");
        await harness.WaitForAsync(
            () => harness.Brightness.TryGetConfirmedValue(out var settled) && settled == 80,
            "drag adopted as confirmed");

        // Discrete: draft HDMI while confirmed is DisplayPort; an external re-confirm of
        // DisplayPort must not revert the picker draft.
        harness.InputSource.SelectedOption =
            harness.InputSource.Options.First(option => option.Value == 0x11);
        harness.InputSource.SetReadValue(0x0F);
        Check.Equal(0x11u, harness.InputSource.SelectedOption?.Value ?? 999u);
        Check.True(harness.InputSource.TryGetConfirmedValue(out var confirmedInput) && confirmedInput == 0x0F);

        // A later external adoption of a different (unmapped) value still preserves the draft,
        // and cancelling the draft afterwards restores to the NEW confirmed value — not to the
        // stale pre-adoption mirror.
        harness.InputSource.SetReadValue(0x10);
        Check.Equal(0x11u, harness.InputSource.SelectedOption?.Value ?? 999u);
        Check.True(harness.InputSource.TryGetConfirmedValue(out var confirmedInput2) && confirmedInput2 == 0x10);
        harness.InputSource.RestoreSelectedValue();
        Check.Equal(0x10u, harness.InputSource.SelectedOption?.Value ?? 999u);
    }

    /// <summary>Unselecting the monitor clears controls and mode selections.</summary>
    public static async Task UnselectClearsControlsAndModeSelections()
    {
        using var harness = new Harness();
        await harness.InitializeAsync();

        harness.Vm.SelectedMonitor = null;
        await harness.WaitForAsync(() => harness.Vm.ContinuousControls.Count == 0, "continuous controls cleared");
        Check.Equal(0, harness.Vm.DiscreteControls.Count);
        Check.True(harness.Vm.SelectedResolutionMode is null);
        Check.True(harness.Vm.SelectedRefreshRateMode is null);
    }
}
