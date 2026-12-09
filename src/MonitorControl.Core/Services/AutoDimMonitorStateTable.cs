using System;
using System.Collections.Generic;
using MonitorControl.Core.Models;

namespace MonitorControl.Core.Services;

/// <summary>
/// Per-monitor activity and idle bookkeeping for the inactive-monitor dim policy.
///
/// The table is pure: it takes the current layout, the pointer's monitor, and the current time, and
/// returns the transitions that happened. It performs no writes and keeps no timers of its own beyond
/// the <see cref="AutoDimMonitorState.LeftAt"/> stamp, so every rule in the plan is testable without
/// a cursor, a display, or a clock.
///
/// Two rules are easy to get wrong and are handled here rather than by the caller:
/// <list type="bullet">
/// <item>a pointer position in a gap between monitor rectangles changes nothing, so the last active
/// monitor keeps its state instead of every screen becoming inactive at once;</item>
/// <item>only a real switch between monitors restarts idle timing. Ordinary pointer movement inside
/// the active monitor produces no transitions at all.</item>
/// </list>
///
/// The instance is safe to use from several threads: the polling thread folds observations in while
/// the host reads <see cref="States"/> or <see cref="ActiveMonitorId"/>. Every member takes the same
/// short-lived lock, and that lock is never held while the caller awaits or writes to hardware —
/// <see cref="States"/> hands back a copy for exactly that reason. The returned transitions are
/// produced while the lock is held but are plain records, so applying them later cannot race with a
/// concurrent observation.
/// </summary>
public sealed class AutoDimMonitorStateTable
{
    private readonly object _gate = new();
    private readonly Dictionary<MonitorId, AutoDimMonitorState> _states = new();
    private MonitorId? _activeMonitorId;

    /// <summary>Monitor the pointer is believed to be on, or <c>null</c> before the first observation.</summary>
    public MonitorId? ActiveMonitorId
    {
        get
        {
            lock (_gate)
            {
                return _activeMonitorId;
            }
        }
    }

    /// <summary>
    /// Snapshot of the current per-monitor states, in no particular order. The list is a copy taken
    /// under the lock, so it stays valid while the table keeps changing.
    /// </summary>
    public IReadOnlyList<AutoDimMonitorState> States
    {
        get
        {
            lock (_gate)
            {
                var snapshot = new List<AutoDimMonitorState>(_states.Count);
                foreach (var state in _states.Values) snapshot.Add(state);
                return snapshot;
            }
        }
    }

    /// <summary>Drops every remembered monitor. Used when the policy stops or restarts.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _states.Clear();
            _activeMonitorId = null;
        }
    }

    /// <summary>
    /// Folds a fresh layout into the table: monitors that vanished are removed, monitors that appeared
    /// start their idle period now. The returned <see cref="AutoDimTransitionKind.Removed"/> entries
    /// tell the caller to drop state, not to write to a device that is no longer there.
    ///
    /// An empty layout is treated as "no reliable answer" and changes nothing: the caller skips the
    /// tick anyway, and inventing removals here would drop live state after a transient failure.
    /// </summary>
    public IReadOnlyList<AutoDimTransition> Reconcile(
        IReadOnlyList<MonitorPlacement> placements,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(placements);

        lock (_gate)
        {
            var transitions = new List<AutoDimTransition>();
            if (placements.Count == 0) return transitions;

            var present = new HashSet<MonitorId>();
            for (var index = 0; index < placements.Count; index++) present.Add(placements[index].Id);

            if (_states.Count > 0)
            {
                var departed = new List<MonitorId>();
                foreach (var id in _states.Keys)
                {
                    if (!present.Contains(id)) departed.Add(id);
                }

                for (var index = 0; index < departed.Count; index++)
                {
                    _states.Remove(departed[index]);
                    if (_activeMonitorId == departed[index]) _activeMonitorId = null;
                    transitions.Add(new AutoDimTransition(departed[index], AutoDimTransitionKind.Removed));
                }
            }

            for (var index = 0; index < placements.Count; index++)
            {
                var id = placements[index].Id;
                if (_states.ContainsKey(id)) continue;

                // A monitor discovered while the pointer position is unknown starts its idle period at
                // this launch. The observation that follows in the same tick corrects it when the pointer
                // turns out to be on this screen already.
                _states[id] = new AutoDimMonitorState(id, IsActive: false, LeftAt: now, IsDimmed: false);
            }

            // With a single connected monitor there is nothing to dim, so it is always the active screen.
            // Doing it here as well as in Observe clears a stale override when the layout collapses from
            // several screens to one, even if the pointer cannot be read.
            if (_states.Count == 1)
            {
                foreach (var state in _states.Values)
                {
                    if (state.IsActive && _activeMonitorId == state.MonitorId) break;

                    _states[state.MonitorId] = state with { IsActive = true, LeftAt = null, IsDimmed = false };
                    _activeMonitorId = state.MonitorId;
                    transitions.Add(new AutoDimTransition(state.MonitorId, AutoDimTransitionKind.BecameActive));
                    break;
                }
            }

            return transitions;
        }
    }

    /// <summary>
    /// Folds one pointer observation into the table. A <c>null</c> <paramref name="pointerMonitorId"/>
    /// means the platform could not answer this poll and changes nothing.
    ///
    /// The idle check runs over every inactive monitor on every call, so a screen that is already
    /// waiting keeps its own deadline instead of restarting when the pointer moves somewhere else.
    /// A monitor that is already dimmed is skipped, which makes the timeout edge-triggered: one write
    /// per dim, not one per 250 ms poll.
    /// </summary>
    public IReadOnlyList<AutoDimTransition> Observe(
        MonitorId? pointerMonitorId,
        DateTimeOffset now,
        TimeSpan idleTimeout)
    {
        lock (_gate)
        {
            var transitions = new List<AutoDimTransition>();
            if (pointerMonitorId is not { } current) return transitions;
            if (!_states.ContainsKey(current)) return transitions;

            if (_activeMonitorId != current)
            {
                if (_activeMonitorId is { } previous && _states.TryGetValue(previous, out var previousState))
                {
                    // Preserve IsDimmed: a still-dimmed screen whose pointer just left (e.g. its
                    // earlier clear failed and was rolled back) is legitimately dimmed while
                    // inactive; dropping the flag would lose track of the pending restore.
                    _states[previous] = previousState with { IsActive = false, LeftAt = now };
                    transitions.Add(new AutoDimTransition(previous, AutoDimTransitionKind.BecameInactive));
                }

                _states[current] = _states[current] with { IsActive = true, LeftAt = null, IsDimmed = false };
                _activeMonitorId = current;
                transitions.Add(new AutoDimTransition(current, AutoDimTransitionKind.BecameActive));
            }

            if (_states.Count <= 1) return transitions;

            var timedOut = new List<MonitorId>();
            foreach (var state in _states.Values)
            {
                if (state.IsActive || state.IsDimmed) continue;
                if (state.LeftAt is not { } leftAt) continue;
                if (now - leftAt < idleTimeout) continue;

                timedOut.Add(state.MonitorId);
            }

            for (var index = 0; index < timedOut.Count; index++)
            {
                var id = timedOut[index];
                _states[id] = _states[id] with { IsDimmed = true };
                transitions.Add(new AutoDimTransition(id, AutoDimTransitionKind.IdleTimeoutReached));
            }

            return transitions;
        }
    }
    /// <summary>
    /// Marks a monitor dimmed again after its clear write failed. The pointer is on this screen
    /// (active) while the hardware still shows the dim level, so the next tick's retry scan in the
    /// policy re-emits the clear; without the rollback the failure would be forgotten immediately.
    /// </summary>
    public void RestoreDimmed(MonitorId monitorId)
    {
        lock (_gate)
        {
            if (_states.TryGetValue(monitorId, out var state))
            {
                _states[monitorId] = state with { IsDimmed = true };
            }
        }
    }

    /// <summary>
    /// Marks a monitor not dimmed after a (possibly retried) clear write succeeded. Ordinary
    /// clears are already unmarked by <see cref="Observe"/> before the write, so this is a no-op
    /// there; after a rollback it is what ends the retry loop.
    /// </summary>
    public void MarkNotDimmed(MonitorId monitorId)
    {
        lock (_gate)
        {
            if (_states.TryGetValue(monitorId, out var state))
            {
                _states[monitorId] = state with { IsDimmed = false };
            }
        }
    }
}
