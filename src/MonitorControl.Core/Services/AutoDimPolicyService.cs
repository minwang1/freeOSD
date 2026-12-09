using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MonitorControl.Core.Abstractions;
using MonitorControl.Core.Models;

namespace MonitorControl.Core.Services;

/// <summary>
/// Drives the inactive-monitor dim policy: polls the pointer, keeps one idle timer per monitor, and
/// turns state changes into brightness output overrides.
///
/// Every hardware write goes through <see cref="IBrightnessOutputOverrideGateway"/>, which the host
/// implements on top of the setting-source arbitration coordinator. The service therefore never
/// bypasses source arbitration and never keeps a second device lock. The restore value is decided
/// by the gateway (coordinator replay when a candidate exists, captured raw value only in its
/// no-candidate fallback): clearing an override is what makes the coordinator apply the candidate
/// that is winning at that moment.
///
/// The loop is deliberately forgiving. A monitor that cannot be written is reported once through
/// <see cref="Error"/> and left alone until its state changes again, so a screen without a
/// brightness VCP neither blocks the other monitors nor produces a write attempt every 250 ms.
///
/// Locking is split in two on purpose. <see cref="AutoDimMonitorStateTable"/> owns a short-lived lock
/// that covers only its own dictionary and is never held across an <c>await</c> or a hardware write;
/// callers take a snapshot and release it before doing either. <see cref="_applyGate"/> is a semaphore
/// held across the writes themselves so that two apply passes cannot interleave, which is what keeps a
/// stale dim from landing after a newer clear.
///
/// <see cref="_settingsGate"/> serializes the whole <see cref="SetSettingsAsync"/> flow — persistence
/// and the apply steps that follow it — so two overlapping calls can never commit their in-memory
/// preferences in a different order than the store committed them to disk. The order is always
/// <c>_settingsGate</c> then <c>_applyGate</c>; nothing takes them the other way round, so the two
/// semaphores cannot deadlock. Both are semaphores rather than monitors precisely because they are held
/// across <c>await</c>.
/// </summary>
public sealed class AutoDimPolicyService : IAsyncDisposable
{
    /// <summary>How often the pointer and the layout are sampled.</summary>
    public static TimeSpan DefaultPollInterval { get; } = TimeSpan.FromMilliseconds(250);

    private readonly IBrightnessOutputOverrideGateway _gateway;
    private readonly IPointerMonitor _pointerMonitor;
    private readonly IMonitorLayoutProvider _layoutProvider;
    private readonly IAutoDimSettingsStore _settingsStore;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _pollInterval;
    private readonly AutoDimMonitorStateTable _states = new();

    /// <summary>Monitors whose latest clear already raised an Error; later retries stay silent.</summary>
    private readonly HashSet<MonitorId> _pendingClearReported = new();

    /// <summary>Minimum spacing between clear retries for one monitor; a permanently failing
    /// device must not consume every poll (each attempt holds the apply gate for ~1s of retries).</summary>
    private static readonly TimeSpan ClearRetryBackoff = TimeSpan.FromSeconds(5);

    // Only the polling loop touches this dictionary (tick scan + apply), and it is cleared in
    // StopCoreAsync only after the loop task has exited, so no synchronization is needed.
    private readonly Dictionary<MonitorId, DateTimeOffset> _lastClearAttemptUtc = new();

    /// <summary>Serializes one whole settings update; always taken before <see cref="_applyGate"/>.</summary>
    private readonly SemaphoreSlim _settingsGate = new(1, 1);

    /// <summary>Serializes the hardware writes of one apply pass.</summary>
    private readonly SemaphoreSlim _applyGate = new(1, 1);
    private readonly object _loopSync = new();

    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
    private AutoDimSettings _settings = AutoDimSettings.Default;
    private bool _disposed;

    public AutoDimPolicyService(
        IBrightnessOutputOverrideGateway gateway,
        IPointerMonitor pointerMonitor,
        IMonitorLayoutProvider layoutProvider,
        IAutoDimSettingsStore settingsStore,
        TimeProvider? timeProvider = null,
        TimeSpan? pollInterval = null)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentNullException.ThrowIfNull(pointerMonitor);
        ArgumentNullException.ThrowIfNull(layoutProvider);
        ArgumentNullException.ThrowIfNull(settingsStore);

        _gateway = gateway;
        _pointerMonitor = pointerMonitor;
        _layoutProvider = layoutProvider;
        _settingsStore = settingsStore;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _pollInterval = pollInterval ?? DefaultPollInterval;
    }

    /// <summary>Raised when a write could not be applied; the monitor stays in its current state.</summary>
    public event EventHandler<AutoDimPolicyErrorEventArgs>? Error;

    /// <summary>Preferences currently in effect.</summary>
    public AutoDimSettings Settings => _settings;

    /// <summary>Whether the polling loop is running.</summary>
    public bool IsRunning
    {
        get
        {
            lock (_loopSync)
            {
                return _loopTask is not null && !_loopTask.IsCompleted;
            }
        }
    }

    /// <summary>
    /// Snapshot of the per-monitor runtime states, taken under the state table's lock. The list is a
    /// copy, so a caller may enumerate it while the polling thread keeps updating the table.
    /// </summary>
    public IReadOnlyList<AutoDimMonitorState> States => _states.States;

    /// <summary>Monitor the pointer is believed to be on, or <c>null</c> before the first observation.</summary>
    public MonitorId? ActiveMonitorId => _states.ActiveMonitorId;

    /// <summary>
    /// Loads the saved preferences and, when the feature is enabled, rebuilds the runtime state from
    /// the current layout and pointer position: the pointer's screen starts active and every other
    /// connected screen starts its idle period at this launch.
    /// </summary>
    public async ValueTask StartAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) throw new ObjectDisposedException(GetType().FullName);

        // Restarting from a clean table also drops overrides left over from a previous run.
        await StopCoreAsync(cancellationToken).ConfigureAwait(false);

        var loaded = await _settingsStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        loaded.Validate();
        _settings = loaded;
        _states.Reset();

        if (loaded.Enabled) EnsureLoopStarted();
    }

    /// <summary>
    /// Stops polling, clears every dim override, and forgets the runtime state. Clearing is what
    /// restores the arbitration target that is current at this moment — never the hardware value from
    /// before the feature was enabled, which would undo curve and automation updates made meanwhile.
    /// </summary>
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) throw new ObjectDisposedException(GetType().FullName);
        await StopCoreAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Replaces the preferences. Disabling clears overrides and stops the loop; enabling starts it.
    /// A dim level change is re-applied to screens that are already dimmed so the new value takes
    /// effect without waiting for the next state change.
    ///
    /// The preferences are persisted before they are adopted: if the store reports a failure, the
    /// previous preferences stay in effect and an <see cref="AutoDimSettingsSaveException"/> is thrown,
    /// so a caller can never report settings as saved that would be lost on the next launch.
    ///
    /// The whole update is serialized, not just the file write. The store serializes its own writes, but
    /// without this gate two overlapping calls could commit to disk in one order and then resume in the
    /// opposite order, leaving the preferences in memory disagreeing with the file on disk. The gate is
    /// held across the persistence and every step that follows it, and it is released before the method
    /// returns — including on failure and cancellation.
    /// </summary>
    public async ValueTask SetSettingsAsync(
        AutoDimSettings settings,
        CancellationToken cancellationToken = default)
    {
        if (_disposed) throw new ObjectDisposedException(GetType().FullName);
        ArgumentNullException.ThrowIfNull(settings);
        settings.Validate();

        // A semaphore, not a lock: it is held across awaits. Nothing in this method takes _applyGate
        // before _settingsGate, and no other code path takes _settingsGate at all, so there is no cycle.
        await _settingsGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var saved = await _settingsStore.SaveAsync(settings, cancellationToken).ConfigureAwait(false);
            if (!saved.Succeeded)
            {
                throw new AutoDimSettingsSaveException(
                    $"The inactive-monitor dim preferences were not saved, so the previous preferences are still in effect. {saved.ErrorMessage}");
            }

            _settings = settings;

            if (!settings.Enabled)
            {
                try
                {
                    await StopCoreAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    // The disable itself is already persisted and adopted; a failed override
                    // clear is reported, not turned into a false "not saved" for the caller.
                    Error?.Invoke(this, new AutoDimPolicyErrorEventArgs(null, exception.Message));
                }
                return;
            }

            EnsureLoopStarted();

            await _applyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // Snapshot under the table's own lock; the writes below run outside it.
                foreach (var state in _states.States)
                {
                    if (!state.IsDimmed) continue;
                    await WriteAsync(
                        state.MonitorId,
                        () => _gateway.SetBrightnessOverrideAsync(
                            state.MonitorId,
                            settings.DimBrightnessPercent,
                            CancellationToken.None)).ConfigureAwait(false);
                }
            }
            finally
            {
                _applyGate.Release();
            }
        }
        finally
        {
            _settingsGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            await StopCoreAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Best effort: disposal must not surface a hardware failure.
        }
        finally
        {
            // _settingsGate is deliberately not disposed: an in-flight SetSettingsAsync may still hold
            // it, and disposing it would turn that call's release into an ObjectDisposedException that
            // hides its real result. It holds no unmanaged handle unless AvailableWaitHandle is read.
            _applyGate.Dispose();
        }
    }

    private void EnsureLoopStarted()
    {
        lock (_loopSync)
        {
            if (_loopTask is not null && !_loopTask.IsCompleted) return;

            var cts = new CancellationTokenSource();
            _loopCts = cts;
            _loopTask = Task.Run(() => RunAsync(cts.Token), CancellationToken.None);
        }
    }

    private async Task StopCoreAsync(CancellationToken cancellationToken)
    {
        Task? loopTask;
        CancellationTokenSource? loopCts;
        lock (_loopSync)
        {
            loopTask = _loopTask;
            loopCts = _loopCts;
            _loopTask = null;
            _loopCts = null;
        }

        if (loopCts is not null)
        {
            try
            {
                loopCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already torn down by a concurrent stop.
            }
        }

        if (loopTask is not null)
        {
            try
            {
                await loopTask.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The loop reports its own failures; a faulted loop must not block shutdown.
            }
        }

        loopCts?.Dispose();

        await _applyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var failures = new List<string>();
        try
        {
            foreach (var state in _states.States)
            {
                // Clear every tracked screen. Never-dimmed ones are a no-op in the gateway
                // (no snapshot, coordinator untouched, so no winner replay at exit), while a
                // screen caught in the stop race — state already marked not-dimmed but its
                // clear not yet applied — still carries its snapshot and gets restored here.
                try
                {
                    await _gateway.ClearBrightnessOverrideAsync(state.MonitorId, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    // Keep trying the remaining monitors; the failure is reported once, aggregated.
                    failures.Add($"{state.MonitorId.Value}: {exception.Message}");
                }
            }
        }
        finally
        {
            _applyGate.Release();
        }

        if (failures.Count > 0)
        {
            // Do not reset: the dimmed states stay visible so the caller (e.g. the shutdown path)
            // can retry instead of exiting on a false success with screens left dimmed.
            throw new InvalidOperationException(
                $"Failed to clear auto-dim overrides for: {string.Join(", ", failures)}");
        }

        _pendingClearReported.Clear();
        _lastClearAttemptUtc.Clear();
        _states.Reset();
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await TickAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                // An unexpected fault must not end the policy for the rest of the session; the next
                // tick re-reads the layout and the pointer from scratch.
                Error?.Invoke(this, new AutoDimPolicyErrorEventArgs(null, exception.Message));
            }

            try
            {
                await Task.Delay(_pollInterval, _timeProvider, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task TickAsync(CancellationToken cancellationToken)
    {
        // One read of the preferences per tick: a settings change landing halfway through the tick must
        // not produce a state table updated with one idle timeout and dimmed with another.
        var settings = _settings;
        if (!settings.Enabled) return;

        var placements = await _layoutProvider.GetPlacementsAsync(cancellationToken).ConfigureAwait(false);
        if (placements.Count == 0) return;

        var pointerMonitorId = await _pointerMonitor
            .GetActiveMonitorIdAsync(cancellationToken)
            .ConfigureAwait(false);
        var now = _timeProvider.GetUtcNow();

        var transitions = new List<AutoDimTransition>();
        transitions.AddRange(_states.Reconcile(placements, now));
        transitions.AddRange(_states.Observe(pointerMonitorId, now, settings.IdleTimeout));

        // Retry clears whose write failed on an earlier tick: the table rolled the monitor back
        // to dimmed while the pointer is on it, which is exactly this inconsistent state.
        foreach (var state in _states.States)
        {
            if (!state.IsActive || !state.IsDimmed) continue;
            if (_lastClearAttemptUtc.TryGetValue(state.MonitorId, out var lastAttempt)
                && now - lastAttempt < ClearRetryBackoff)
            {
                continue;
            }
            transitions.Add(new AutoDimTransition(state.MonitorId, AutoDimTransitionKind.BecameActive));
        }

        if (transitions.Count == 0) return;
        await ApplyAsync(transitions, cancellationToken).ConfigureAwait(false);
    }

    private async Task ApplyAsync(
        IReadOnlyList<AutoDimTransition> transitions,
        CancellationToken cancellationToken)
    {
        await _applyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Removed monitors are forgotten unconditionally, before the enabled check: a
            // disable landing between tick and apply must not strand gateway snapshot/override
            // state for a screen that no longer exists.
            foreach (var transition in transitions)
            {
                if (transition.Kind != AutoDimTransitionKind.Removed) continue;
                _pendingClearReported.Remove(transition.MonitorId);
                _lastClearAttemptUtc.Remove(transition.MonitorId);
                await WriteAsync(
                    transition.MonitorId,
                    () => _gateway.ForgetMonitorAsync(transition.MonitorId, cancellationToken))
                    .ConfigureAwait(false);
            }

            // Read the preferences once the gate is held, so a settings change that is waiting for the
            // same gate is applied by its own pass instead of being half-applied here.
            var settings = _settings;
            if (!settings.Enabled) return;

            for (var index = 0; index < transitions.Count; index++)
            {
                var transition = transitions[index];
                switch (transition.Kind)
                {
                    case AutoDimTransitionKind.BecameActive:
                    {
                        var reportError = !_pendingClearReported.Contains(transition.MonitorId);
                        _lastClearAttemptUtc[transition.MonitorId] = _timeProvider.GetUtcNow();
                        var cleared = await WriteAsync(
                            transition.MonitorId,
                            () => _gateway.ClearBrightnessOverrideAsync(
                                transition.MonitorId,
                                cancellationToken),
                            reportError).ConfigureAwait(false);
                        if (cleared)
                        {
                            _pendingClearReported.Remove(transition.MonitorId);
                            _lastClearAttemptUtc.Remove(transition.MonitorId);
                            _states.MarkNotDimmed(transition.MonitorId);
                        }
                        else
                        {
                            _pendingClearReported.Add(transition.MonitorId);
                            _states.RestoreDimmed(transition.MonitorId);
                        }
                        break;
                    }

                    case AutoDimTransitionKind.Removed:
                        // Handled in the pre-pass above, before the enabled check.
                        break;

                    case AutoDimTransitionKind.IdleTimeoutReached:
                        await WriteAsync(
                            transition.MonitorId,
                            () => _gateway.SetBrightnessOverrideAsync(
                                transition.MonitorId,
                                settings.DimBrightnessPercent,
                                cancellationToken)).ConfigureAwait(false);
                        break;
                }
            }
        }
        finally
        {
            _applyGate.Release();
        }
    }

    /// <summary>
    /// Runs one write, converting a failure into an <see cref="Error"/> notification, and reports
    /// success so the caller can roll a failed clear back (the tick retry then re-attempts it,
    /// with <paramref name="reportError"/> keeping repeat attempts from spamming the event).
    /// Dim writes stay edge-triggered: a failed dim is not retried until the next state change.
    /// </summary>
    private async Task<bool> WriteAsync(MonitorId monitorId, Func<Task> write, bool reportError = true)
    {
        try
        {
            await write().ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            // The loop token fired: shutdown is already clearing overrides.
            return false;
        }
        catch (Exception exception)
        {
            if (reportError)
            {
                Error?.Invoke(this, new AutoDimPolicyErrorEventArgs(monitorId, exception.Message));
            }
            return false;
        }
    }
}
