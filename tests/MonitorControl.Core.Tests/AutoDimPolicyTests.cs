using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MonitorControl.Core.Abstractions;
using MonitorControl.Core.Models;
using MonitorControl.Core.Services;

namespace MonitorControl.Core.Tests;

/// <summary>
/// Hardware-independent checks for the inactive-monitor dim feature: the layout geometry, the per-monitor
/// idle state machine, and the policy service's override writes.
///
/// The policy service is driven with a mutable logical clock and a poll interval far shorter than the
/// production 250 ms, so the checks stay fast while still exercising the real loop, the real state table,
/// and the real write path. No check touches a cursor, a display, or a DDC/CI device.
/// </summary>
internal static class AutoDimPolicyTests
{
    private static readonly MonitorId ScreenA = new("A");
    private static readonly MonitorId ScreenB = new("B");
    private static readonly MonitorId ScreenC = new("C");

    private static readonly MonitorPlacement Left = new(
        ScreenA, "Left", 0, Left: 0, Top: 0, Width: 1920, Height: 1080);

    private static readonly MonitorPlacement Right = new(
        ScreenB, "Right", 1, Left: 1920, Top: 0, Width: 1920, Height: 1080);

    private static readonly MonitorPlacement Third = new(
        ScreenC, "Third", 2, Left: 3840, Top: 0, Width: 1920, Height: 1080);

    private static readonly DateTimeOffset Start = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    public static void DefaultsAndValidation()
    {
        var defaults = AutoDimSettings.Default;
        Check.Equal(false, defaults.Enabled);
        Check.Equal(25.0, defaults.DimBrightnessPercent, 0.0001);
        Check.Equal(TimeSpan.FromSeconds(30), defaults.IdleTimeout);

        defaults.Validate();

        Check.Throws<ArgumentOutOfRangeException>(
            () => new AutoDimSettings(true, 101, TimeSpan.FromSeconds(30)).Validate());
        Check.Throws<ArgumentOutOfRangeException>(
            () => new AutoDimSettings(true, -1, TimeSpan.FromSeconds(30)).Validate());
        Check.Throws<ArgumentOutOfRangeException>(
            () => new AutoDimSettings(true, 25, TimeSpan.FromSeconds(-1)).Validate());
        Check.Throws<ArgumentOutOfRangeException>(
            () => new AutoDimSettings(true, 25, AutoDimSettings.MaximumIdleTimeout + TimeSpan.FromSeconds(1))
                .Validate());

        // NaN compares false against every bound, so a range check alone would let it through and hand a
        // non-numeric value to a hardware write.
        Check.Throws<ArgumentOutOfRangeException>(
            () => new AutoDimSettings(true, double.NaN, TimeSpan.FromSeconds(30)).Validate());

        // Infinities are not percentages either.
        Check.Throws<ArgumentOutOfRangeException>(
            () => new AutoDimSettings(true, double.NegativeInfinity, TimeSpan.FromSeconds(30)).Validate());

        // The accepted edges must stay accepted: a user asking for a fully dark screen is legitimate.
        new AutoDimSettings(true, 100, TimeSpan.Zero).Validate();
    }

    public static void LayoutMapUsesHalfOpenRectangles()
    {
        var placements = new[] { Left, Right };

        Check.Equal(ScreenA, MonitorLayoutMap.TryGetMonitorId(placements, 0, 0));
        Check.Equal(ScreenA, MonitorLayoutMap.TryGetMonitorId(placements, 1919, 1079));
        Check.Equal(ScreenB, MonitorLayoutMap.TryGetMonitorId(placements, 1920, 0));

        // A gap between rectangles must answer "no reliable answer", never "the first monitor".
        var gapped = new[]
        {
            new MonitorPlacement(ScreenA, "Left", 0, Left: 0, Top: 0, Width: 100, Height: 100),
            new MonitorPlacement(ScreenB, "Right", 1, Left: 200, Top: 0, Width: 100, Height: 100),
        };
        Check.Equal(null, MonitorLayoutMap.TryGetMonitorId(gapped, 150, 50));

        // A rectangle without a usable size cannot contain anything.
        var degenerate = new[] { new MonitorPlacement(ScreenA, "Zero", 0, 0, 0, 0, 0) };
        Check.Equal(null, MonitorLayoutMap.TryGetMonitorId(degenerate, 0, 0));

        Check.Equal(null, MonitorLayoutMap.TryGetMonitorId(Array.Empty<MonitorPlacement>(), 10, 10));
    }

    public static void SingleMonitorIsAlwaysActiveAndNeverDims()
    {
        var table = new AutoDimMonitorStateTable();
        var transitions = table.Reconcile(new[] { Left }, Start);

        Check.Equal(1, transitions.Count);
        Check.Equal(ScreenA, transitions[0].MonitorId);
        Check.Equal(AutoDimTransitionKind.BecameActive, transitions[0].Kind);
        Check.Equal(ScreenA, table.ActiveMonitorId);

        // Even a very long idle period must not dim the only screen.
        Check.Equal(0, table.Observe(ScreenA, Start + TimeSpan.FromHours(6), TimeSpan.FromSeconds(1)).Count);
        Check.Equal(1, table.States.Count);
        Check.Equal(false, table.States[0].IsDimmed);
    }

    public static void PointerGapKeepsTheLastActiveMonitor()
    {
        var table = new AutoDimMonitorStateTable();
        table.Reconcile(new[] { Left, Right }, Start);
        table.Observe(ScreenA, Start, TimeSpan.FromSeconds(30));

        // The cursor is between the two rectangles: nothing may change, and the idle timers keep running.
        Check.Equal(0, table.Observe(null, Start + TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(30)).Count);
        Check.Equal(ScreenA, table.ActiveMonitorId);
        Check.Equal(false, table.States[1].IsDimmed);
    }

    public static void IdleTimeoutDimsOnceAndOnlyOnce()
    {
        var table = new AutoDimMonitorStateTable();
        table.Reconcile(new[] { Left, Right }, Start);

        var entered = table.Observe(ScreenA, Start, TimeSpan.FromSeconds(30));
        Check.Equal(1, entered.Count);
        Check.Equal(AutoDimTransitionKind.BecameActive, entered[0].Kind);

        // Ordinary pointer movement inside the active monitor produces no transitions at all.
        Check.Equal(0, table.Observe(ScreenA, Start + TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)).Count);

        var dimmed = table.Observe(ScreenA, Start + TimeSpan.FromSeconds(31), TimeSpan.FromSeconds(30));
        Check.Equal(1, dimmed.Count);
        Check.Equal(ScreenB, dimmed[0].MonitorId);
        Check.Equal(AutoDimTransitionKind.IdleTimeoutReached, dimmed[0].Kind);

        // Edge-triggered: further polls must not dim the same monitor again.
        Check.Equal(0, table.Observe(ScreenA, Start + TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(30)).Count);
        Check.Equal(true, StateOf(table, ScreenB).IsDimmed);
        Check.Equal(false, StateOf(table, ScreenA).IsDimmed);
    }

    public static void LeavingAMonitorRestartsItsIdlePeriod()
    {
        var table = new AutoDimMonitorStateTable();
        table.Reconcile(new[] { Left, Right }, Start);
        table.Observe(ScreenA, Start, TimeSpan.FromSeconds(30));

        var switched = table.Observe(ScreenB, Start + TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30));
        Check.Equal(2, switched.Count);
        Check.Equal(ScreenA, switched[0].MonitorId);
        Check.Equal(AutoDimTransitionKind.BecameInactive, switched[0].Kind);
        Check.Equal(ScreenB, switched[1].MonitorId);
        Check.Equal(AutoDimTransitionKind.BecameActive, switched[1].Kind);

        // A had already been idle for ten seconds, but leaving it restarted the clock: not dimmed yet.
        Check.Equal(0, table.Observe(ScreenB, Start + TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(30)).Count);
        Check.Equal(false, table.States[0].IsDimmed);
    }

    public static void VanishedMonitorIsDroppedWithoutAWrite()
    {
        var table = new AutoDimMonitorStateTable();
        table.Reconcile(new[] { Left, Right }, Start);
        table.Observe(ScreenA, Start, TimeSpan.FromSeconds(30));

        var transitions = table.Reconcile(new[] { Left }, Start + TimeSpan.FromSeconds(5));
        Check.Equal(1, transitions.Count);
        Check.Equal(ScreenB, transitions[0].MonitorId);
        Check.Equal(AutoDimTransitionKind.Removed, transitions[0].Kind);
        Check.Equal(1, table.States.Count);

        // An empty layout is "no answer", so live state survives a transient failure.
        Check.Equal(0, table.Reconcile(Array.Empty<MonitorPlacement>(), Start + TimeSpan.FromSeconds(6)).Count);
        Check.Equal(1, table.States.Count);
    }

    public static async Task PolicyDimsTheIdleScreenThroughTheGateway()
    {
        var clock = new MutableTimeProvider(Start);
        var gateway = new RecordingGateway();
        var pointer = new MutablePointerMonitor { Current = ScreenA };
        var store = new MutableSettingsStore
        {
            Settings = new AutoDimSettings(true, 25, TimeSpan.FromSeconds(30)),
        };

        await using var policy = new AutoDimPolicyService(
            gateway,
            pointer,
            new StaticLayoutProvider(Left, Right),
            store,
            clock,
            TimeSpan.FromMilliseconds(20));

        await policy.StartAsync();
        Check.Equal(true, policy.IsRunning);
        // The first tick runs on the loop thread: wait for it to observe the pointer instead of
        // racing it (the immediate assertion was flaky — ActiveMonitorId is still unset until then).
        await WaitUntilAsync(() => policy.ActiveMonitorId == ScreenA, TimeSpan.FromSeconds(5));
        Check.Equal(ScreenA, policy.ActiveMonitorId);

        await WaitUntilAsync(() => gateway.Clears.Count == 1, TimeSpan.FromSeconds(5));
        Check.Equal(ScreenA, gateway.Clears[0]);

        clock.Advance(TimeSpan.FromSeconds(31));
        await WaitUntilAsync(() => gateway.Sets.Count == 1, TimeSpan.FromSeconds(5));
        Check.Equal(ScreenB, gateway.Sets[0].Id);
        Check.Equal(25.0, gateway.Sets[0].Percent, 0.0001);

        // One write per dim, not one per poll.
        await Task.Delay(200).ConfigureAwait(false);
        Check.Equal(1, gateway.Sets.Count);

        // The pointer moving to the dimmed screen clears its override instead of writing a value.
        pointer.Current = ScreenB;
        await WaitUntilAsync(() => gateway.Clears.Count == 2, TimeSpan.FromSeconds(5));
        Check.Equal(ScreenB, gateway.Clears[1]);
    }

    public static async Task PolicyDoesNotWriteWhenThePointerIsUnknown()
    {
        var gateway = new RecordingGateway();
        var store = new MutableSettingsStore
        {
            Settings = new AutoDimSettings(true, 25, TimeSpan.FromSeconds(30)),
        };

        await using var policy = new AutoDimPolicyService(
            gateway,
            new MutablePointerMonitor { Current = null },
            new StaticLayoutProvider(Left, Right),
            store,
            new MutableTimeProvider(Start),
            TimeSpan.FromMilliseconds(20));

        await policy.StartAsync();
        await Task.Delay(200).ConfigureAwait(false);

        Check.Equal(0, gateway.Sets.Count);
        Check.Equal(0, gateway.Clears.Count);
        Check.Equal(null, policy.ActiveMonitorId);
    }

    public static async Task DisabledPolicyStaysIdleAndStopClearsOverrides()
    {
        var gateway = new RecordingGateway();
        var pointer = new MutablePointerMonitor { Current = ScreenA };
        var store = new MutableSettingsStore();
        Check.Equal(false, store.Settings.Enabled);

        await using var policy = new AutoDimPolicyService(
            gateway,
            pointer,
            new StaticLayoutProvider(Left, Right),
            store,
            new MutableTimeProvider(Start),
            TimeSpan.FromMilliseconds(20));

        await policy.StartAsync();
        Check.Equal(false, policy.IsRunning);
        await Task.Delay(150).ConfigureAwait(false);
        Check.Equal(0, gateway.Sets.Count);

        // Enabling through the settings path starts the loop and persists the preferences.
        await policy.SetSettingsAsync(new AutoDimSettings(true, 20, TimeSpan.FromSeconds(30)));
        Check.Equal(true, policy.IsRunning);
        Check.Equal(true, store.Settings.Enabled);
        Check.Equal(20.0, store.Settings.DimBrightnessPercent, 0.0001);

        await WaitUntilAsync(() => gateway.Clears.Count == 1, TimeSpan.FromSeconds(5));

        // Stopping attempts a clear for every tracked screen and forgets the runtime state.
        // (The real gateway no-ops screens that were never dimmed; this fake records the
        // policy-level attempt, hence at least the initial BecameActive clear plus the stops.)
        await policy.StopAsync();
        Check.Equal(false, policy.IsRunning);
        Check.Equal(0, policy.States.Count);
        Check.True(gateway.Clears.Count >= 2, "Stopping must attempt to clear every tracked screen.");
    }

    public static async Task WriteFailureIsReportedOnceAndDoesNotBlockOtherMonitors()
    {
        var clock = new MutableTimeProvider(Start);
        var gateway = new RecordingGateway
        {
            // Only the middle screen refuses the write, for example because it has no brightness VCP.
            SetHandler = (id, _) => id == ScreenB
                ? Task.FromException(new InvalidOperationException("no brightness VCP"))
                : Task.CompletedTask,
        };
        var store = new MutableSettingsStore
        {
            Settings = new AutoDimSettings(true, 25, TimeSpan.FromSeconds(30)),
        };

        var errors = new List<AutoDimPolicyErrorEventArgs>();
        await using var policy = new AutoDimPolicyService(
            gateway,
            new MutablePointerMonitor { Current = ScreenA },
            new StaticLayoutProvider(Left, Right, Third),
            store,
            clock,
            TimeSpan.FromMilliseconds(20));
        policy.Error += (_, args) => errors.Add(args);

        await policy.StartAsync();
        // Wait for the first tick to seed the idle timers (pointer observed), then advance the
        // fake clock past the idle timeout. Without the advance the frozen clock never reaches
        // 30 s and nothing dims — this check timed out deterministically on the original branch.
        await WaitUntilAsync(() => policy.ActiveMonitorId == ScreenA, TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(31));
        await WaitUntilAsync(() => errors.Count > 0 && gateway.Applied.Count > 0, TimeSpan.FromSeconds(5));

        // The failure names its monitor, and the healthy neighbour was still dimmed in the same pass.
        Check.Equal(ScreenB, errors[0].MonitorId);
        Check.Equal(1, gateway.Applied.Count);
        Check.Equal(ScreenC, gateway.Applied[0].Id);
        Check.Equal(25.0, gateway.Applied[0].Percent, 0.0001);

        // The failed monitor is not retried on every tick, and the loop keeps running.
        await Task.Delay(300).ConfigureAwait(false);
        Check.Equal(2, gateway.Sets.Count);
        Check.Equal(1, errors.Count);
        Check.Equal(true, policy.IsRunning);
    }

    public static async Task SettingsAreValidatedBeforeTheyAreSaved()
    {
        var gateway = new RecordingGateway();
        var store = new MutableSettingsStore();

        await using var policy = new AutoDimPolicyService(
            gateway,
            new MutablePointerMonitor { Current = ScreenA },
            new StaticLayoutProvider(Left, Right),
            store,
            new MutableTimeProvider(Start),
            TimeSpan.FromMilliseconds(20));

        await Check.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await policy.SetSettingsAsync(new AutoDimSettings(true, 150, TimeSpan.FromSeconds(30))));
        Check.Equal(false, store.Settings.Enabled);
    }

    public static async Task SaveFailureIsReportedAndThePreviousSettingsStayInEffect()
    {
        var gateway = new RecordingGateway();
        var store = new MutableSettingsStore
        {
            // For example a full volume or a file locked by another process.
            SaveFailure = new InvalidOperationException("the settings file could not be written"),
        };

        await using var policy = new AutoDimPolicyService(
            gateway,
            new MutablePointerMonitor { Current = ScreenA },
            new StaticLayoutProvider(Left, Right),
            store,
            new MutableTimeProvider(Start),
            TimeSpan.FromMilliseconds(20));

        await policy.StartAsync();
        Check.Equal(false, policy.Settings.Enabled);

        await Check.ThrowsAsync<AutoDimSettingsSaveException>(async () =>
            await policy.SetSettingsAsync(new AutoDimSettings(true, 20, TimeSpan.FromSeconds(30))));

        // A failed save must not look like success: the preferences in effect are still the old ones,
        // so the caller cannot report values that would be lost on the next launch.
        Check.Equal(false, policy.Settings.Enabled);
        Check.Equal(25.0, policy.Settings.DimBrightnessPercent, 0.0001);
        Check.Equal(false, store.Settings.Enabled);
        Check.Equal(false, policy.IsRunning);
        Check.Equal(0, gateway.Sets.Count);
    }

    public static async Task ConcurrentSetSettingsCallsCommitInCallOrder()
    {
        var gateway = new RecordingGateway();
        var store = new MutableSettingsStore();
        var firstSaveStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var saves = 0;
        store.BeforeSave = () =>
        {
            // Only the first save is held open; the second one must not even reach the store yet.
            if (Interlocked.Increment(ref saves) != 1) return Task.CompletedTask;

            firstSaveStarted.TrySetResult();
            return releaseFirstSave.Task;
        };

        await using var policy = new AutoDimPolicyService(
            gateway,
            new MutablePointerMonitor { Current = ScreenA },
            new StaticLayoutProvider(Left, Right),
            store,
            new MutableTimeProvider(Start),
            TimeSpan.FromMilliseconds(20));

        // Two overlapping updates. The first is parked inside the store, so the second call is genuinely
        // concurrent rather than sequential.
        var first = policy.SetSettingsAsync(new AutoDimSettings(true, 20, TimeSpan.FromSeconds(30)));
        await firstSaveStarted.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

        var second = policy.SetSettingsAsync(new AutoDimSettings(true, 30, TimeSpan.FromSeconds(30)));
        await Task.Delay(100).ConfigureAwait(false);

        // Without serialization the second call would already have written and returned. SaveOrder is
        // still empty because the first save is parked before its commit, so the entry counter is what
        // proves that only the first call has reached the store at all.
        Check.False(second.IsCompleted, "The second update must wait for the first one to finish.");
        Check.Equal(1, Interlocked.CompareExchange(ref saves, 0, 0));
        Check.Equal(0, store.SaveOrder.Count);

        releaseFirstSave.TrySetResult();
        await first.ConfigureAwait(false);
        await second.ConfigureAwait(false);

        // Disk order and in-memory order agree: the last call wins in both, so a restart restores
        // exactly what the caller was told was saved.
        Check.Equal(2, store.SaveOrder.Count);
        Check.Equal(20.0, store.SaveOrder[0], 0.0001);
        Check.Equal(30.0, store.SaveOrder[1], 0.0001);
        Check.Equal(30.0, store.Settings.DimBrightnessPercent, 0.0001);
        Check.Equal(30.0, policy.Settings.DimBrightnessPercent, 0.0001);
        Check.Equal(true, policy.Settings.Enabled);
        Check.Equal(true, policy.IsRunning);
    }

    public static async Task StateSnapshotsStayUsableWhileTheLoopUpdatesThem()
    {
        var clock = new MutableTimeProvider(Start);
        var gateway = new RecordingGateway();
        var store = new MutableSettingsStore
        {
            Settings = new AutoDimSettings(true, 25, TimeSpan.FromSeconds(30)),
        };

        await using var policy = new AutoDimPolicyService(
            gateway,
            new MutablePointerMonitor { Current = ScreenA },
            new StaticLayoutProvider(Left, Right),
            store,
            clock,
            TimeSpan.FromMilliseconds(5));

        await policy.StartAsync();

        var failures = new List<Exception>();

        // The reader stops through a token: a plain bool shared across threads has no synchronization.
        using var readerCts = new CancellationTokenSource();

        // The host reads States and ActiveMonitorId while the polling thread folds in observations.
        var reader = Task.Run(() =>
        {
            while (!readerCts.IsCancellationRequested)
            {
                try
                {
                    foreach (var state in policy.States)
                    {
                        if (state.MonitorId.Value is null)
                        {
                            failures.Add(new InvalidOperationException("A snapshot entry has no monitor id."));
                        }
                    }

                    _ = policy.ActiveMonitorId;
                }
                catch (Exception exception)
                {
                    failures.Add(exception);
                    return;
                }
            }
        });

        var writer = Task.Run(async () =>
        {
            for (var index = 0; index < 20; index++)
            {
                await policy.SetSettingsAsync(
                    new AutoDimSettings(true, index % 2 == 0 ? 20 : 30, TimeSpan.FromSeconds(30)))
                    .ConfigureAwait(false);
                await Task.Delay(2).ConfigureAwait(false);
            }
        });

        await writer.ConfigureAwait(false);
        clock.Advance(TimeSpan.FromSeconds(31));
        await Task.Delay(150).ConfigureAwait(false);

        readerCts.Cancel();
        await reader.ConfigureAwait(false);

        Check.Equal(0, failures.Count);
        Check.Equal(2, policy.States.Count);
        Check.True(gateway.Sets.Count > 0, "The idle screen must still be dimmed while settings change.");
    }

    private static AutoDimMonitorState StateOf(AutoDimMonitorStateTable table, MonitorId monitorId)
    {
        foreach (var state in table.States)
        {
            if (state.MonitorId == monitorId) return state;
        }

        throw new InvalidOperationException($"No runtime state for monitor {monitorId.Value}.");
    }

    public static async Task FailedClearIsRetriedOnLaterTicks()
    {
        var clock = new MutableTimeProvider(Start);
        var gateway = new RecordingGateway();
        var pointer = new MutablePointerMonitor { Current = ScreenA };
        var store = new MutableSettingsStore
        {
            Settings = new AutoDimSettings(true, 25, TimeSpan.FromSeconds(30)),
        };

        await using var policy = new AutoDimPolicyService(
            gateway,
            pointer,
            new StaticLayoutProvider(Left, Right),
            store,
            clock,
            TimeSpan.FromMilliseconds(20));

        await policy.StartAsync();
        await WaitUntilAsync(() => policy.ActiveMonitorId == ScreenA, TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(31));
        await WaitUntilAsync(() => gateway.Sets.Count == 1, TimeSpan.FromSeconds(5));
        Check.Equal(ScreenB, gateway.Sets[0].Id);

        // The first clear of the dimmed screen fails transiently; the policy must roll the state
        // back to dimmed and retry on a later tick instead of forgetting the failure.
        var clearAttempts = 0;
        gateway.ClearHandler = id =>
        {
            if (id != ScreenB) return Task.CompletedTask;
            clearAttempts++;
            return clearAttempts == 1
                ? Task.FromException(new InvalidOperationException("device busy"))
                : Task.CompletedTask;
        };

        pointer.Current = ScreenB;
        await WaitUntilAsync(() => clearAttempts >= 1, TimeSpan.FromSeconds(5));

        // Retries are backed off (5s of policy time), so nothing happens until the clock moves.
        await Task.Delay(300).ConfigureAwait(false);
        Check.Equal(1, clearAttempts);
        clock.Advance(TimeSpan.FromSeconds(6));
        await WaitUntilAsync(() => clearAttempts >= 2, TimeSpan.FromSeconds(5));
        await WaitUntilAsync(
            () => policy.States.All(s => s.MonitorId != ScreenB || !s.IsDimmed),
            TimeSpan.FromSeconds(5));
    }

    public static async Task StopThrowsWhenClearFailsAndRetryThenSucceeds()
    {
        var clock = new MutableTimeProvider(Start);
        var gateway = new RecordingGateway();
        var pointer = new MutablePointerMonitor { Current = ScreenA };
        var store = new MutableSettingsStore
        {
            Settings = new AutoDimSettings(true, 25, TimeSpan.FromSeconds(30)),
        };

        await using var policy = new AutoDimPolicyService(
            gateway,
            pointer,
            new StaticLayoutProvider(Left, Right),
            store,
            clock,
            TimeSpan.FromMilliseconds(20));

        await policy.StartAsync();
        await WaitUntilAsync(() => policy.ActiveMonitorId == ScreenA, TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(31));
        await WaitUntilAsync(() => gateway.Sets.Count == 1, TimeSpan.FromSeconds(5));

        // A clear that keeps failing must surface from StopAsync (not a false success), the
        // dimmed state stays visible for the shutdown retry, and the other monitor is still cleared.
        gateway.ClearHandler = id => id == ScreenB
            ? Task.FromException(new InvalidOperationException("no brightness VCP"))
            : Task.CompletedTask;

        await Check.ThrowsAsync<InvalidOperationException>(() => policy.StopAsync());
        Check.Equal(false, policy.IsRunning);
        Check.True(policy.States.Any(s => s.MonitorId == ScreenB && s.IsDimmed),
            "Failed stop must retain the dimmed state for retry.");

        gateway.ClearHandler = null;
        await policy.StopAsync();
        Check.Equal(0, policy.States.Count);
    }

    public static async Task RemovedMonitorIsForgottenByGateway()
    {
        var clock = new MutableTimeProvider(Start);
        var gateway = new RecordingGateway();
        var pointer = new MutablePointerMonitor { Current = ScreenA };
        var layout = new StaticLayoutProvider(Left, Right);
        var store = new MutableSettingsStore
        {
            Settings = new AutoDimSettings(true, 25, TimeSpan.FromSeconds(30)),
        };

        await using var policy = new AutoDimPolicyService(
            gateway,
            pointer,
            layout,
            store,
            clock,
            TimeSpan.FromMilliseconds(20));

        await policy.StartAsync();
        await WaitUntilAsync(() => policy.ActiveMonitorId == ScreenA, TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(31));
        await WaitUntilAsync(() => gateway.Sets.Count == 1, TimeSpan.FromSeconds(5));

        // Unplugging the dimmed screen must drop its gateway snapshot/override state (without a
        // restore write to the gone device), otherwise a reconnect inherits the stale dim.
        layout.SetPlacements(Left);
        await WaitUntilAsync(() => gateway.Forgotten.Contains(ScreenB), TimeSpan.FromSeconds(5));
        Check.True(policy.States.All(s => s.MonitorId != ScreenB),
            "Removed monitor must leave the runtime state table.");
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(10).ConfigureAwait(false);
        }

        if (!condition())
        {
            throw new InvalidOperationException("Timed out waiting for the expected policy behaviour.");
        }
    }

    /// <summary>Logical clock the checks advance by hand; the loop's delays still use real time.</summary>
    private sealed class MutableTimeProvider : TimeProvider
    {
        private DateTimeOffset _now;

        public MutableTimeProvider(DateTimeOffset now) => _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public override long GetTimestamp() => DateTimeOffset.UtcNow.Ticks;

        public void Advance(TimeSpan amount) => _now = _now.Add(amount);
    }

    private sealed class RecordingGateway : IBrightnessOutputOverrideGateway
    {
        /// <summary>Every write attempt, successful or not.</summary>
        public List<(MonitorId Id, double Percent)> Sets { get; } = new();

        /// <summary>Only the writes the (optional) handler accepted.</summary>
        public List<(MonitorId Id, double Percent)> Applied { get; } = new();

        public List<MonitorId> Clears { get; } = new();

        public Func<MonitorId, double, Task>? SetHandler { get; set; }

        /// <summary>Optional clear behaviour; recorded in <see cref="Clears"/> before it runs.</summary>
        public Func<MonitorId, Task>? ClearHandler { get; set; }

        public List<MonitorId> Forgotten { get; } = new();

        public async Task SetBrightnessOverrideAsync(
            MonitorId monitorId,
            double percent,
            CancellationToken cancellationToken = default)
        {
            Sets.Add((monitorId, percent));
            if (SetHandler is not null)
            {
                await SetHandler(monitorId, percent).ConfigureAwait(false);
            }

            Applied.Add((monitorId, percent));
        }

        public Task ClearBrightnessOverrideAsync(
            MonitorId monitorId,
            CancellationToken cancellationToken = default)
        {
            Clears.Add(monitorId);
            return ClearHandler?.Invoke(monitorId) ?? Task.CompletedTask;
        }

        public Task ForgetMonitorAsync(
            MonitorId monitorId,
            CancellationToken cancellationToken = default)
        {
            Forgotten.Add(monitorId);
            return Task.CompletedTask;
        }
    }

    private sealed class MutablePointerMonitor : IPointerMonitor
    {
        public MonitorId? Current { get; set; }

        public ValueTask<MonitorId?> GetActiveMonitorIdAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Current);
    }

    private sealed class StaticLayoutProvider : IMonitorLayoutProvider
    {
        private IReadOnlyList<MonitorPlacement> _placements;

        public StaticLayoutProvider(params MonitorPlacement[] placements) => _placements = placements;

        public void SetPlacements(params MonitorPlacement[] placements) => _placements = placements;

        public ValueTask<IReadOnlyList<MonitorPlacement>> GetPlacementsAsync(
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(_placements);
    }

    private sealed class MutableSettingsStore : IAutoDimSettingsStore
    {
        public AutoDimSettings Settings { get; set; } = AutoDimSettings.Default;

        /// <summary>When set, every save fails with this exception instead of storing the settings.</summary>
        public Exception? SaveFailure { get; set; }

        /// <summary>
        /// When set, runs inside <see cref="SaveAsync"/> before the settings are stored. A check uses it
        /// to hold one save open so that a second, genuinely concurrent call can be observed.
        /// </summary>
        public Func<Task>? BeforeSave { get; set; }

        /// <summary>Dim levels of the successful saves, in the order the store committed them.</summary>
        public List<double> SaveOrder { get; } = new();

        public ValueTask<AutoDimSettings> LoadAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Settings);

        public async ValueTask<AutoDimSettingsSaveResult> SaveAsync(
            AutoDimSettings settings,
            CancellationToken cancellationToken = default)
        {
            if (SaveFailure is not null)
            {
                return AutoDimSettingsSaveResult.Failure(SaveFailure.Message);
            }

            if (BeforeSave is not null) await BeforeSave().ConfigureAwait(false);

            Settings = settings;
            SaveOrder.Add(settings.DimBrightnessPercent);
            return AutoDimSettingsSaveResult.Success;
        }
    }
}