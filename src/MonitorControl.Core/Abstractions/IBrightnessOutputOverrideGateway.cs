using System.Threading;
using System.Threading.Tasks;
using MonitorControl.Core.Models;

namespace MonitorControl.Core.Abstractions;

/// <summary>
/// The only write path the inactive-monitor dim policy is allowed to use.
///
/// The implementation is a thin adapter over the setting-source arbitration coordinator described in
/// <c>docs/setting-source-priority.md</c> §5:
/// <see cref="SetBrightnessOverrideAsync"/> maps to
/// <c>SetOutputOverrideAsync(new SettingKey(monitorId, SettingId.Vcp(0x10)), OutputOverride.BrightnessPercent(percent))</c>
/// and <see cref="ClearBrightnessOverrideAsync"/> maps to
/// <c>ClearOutputOverrideAsync(new SettingKey(monitorId, SettingId.Vcp(0x10)))</c>.
/// When the coordinator has no base candidate it reports NoCandidate and writes nothing; the App-layer
/// adapter owns the no-candidate fallback (snapshot the current raw brightness at the dim edge and
/// restore it with a one-shot manual write on clear), so the coordinator contract itself stays frozen.
///
/// The policy must never reach a backend directly: the coordinator owns source arbitration, the
/// per-monitor write gate, and the "latest target wins" rule. Clearing an override is what makes the
/// coordinator re-apply the currently winning candidate, which is why a dimmed screen recovers the
/// newest curve/preset target instead of a value captured before dimming.
///
/// Failures surface as exceptions from the gateway call (the App implementation throws
/// <see cref="InvalidOperationException"/> with the underlying reason). The policy converts them
/// into its Error notification; a failed dim is not retried until the next state change, while a
/// failed clear is retried on later ticks and again during shutdown.
/// </summary>
public interface IBrightnessOutputOverrideGateway
{
    /// <summary>Submits the dim level for one monitor's brightness output override.</summary>
    Task SetBrightnessOverrideAsync(MonitorId monitorId, double percent, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes one monitor's brightness output override so the coordinator applies the current
    /// arbitration winner. Safe to call for a monitor that has no override.
    /// </summary>
    Task ClearBrightnessOverrideAsync(MonitorId monitorId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Forgets a monitor that no longer exists: drops any captured restore snapshot and any
    /// coordinator output override for it, without writing a restore value to the device.
    /// Best-effort and idempotent; the device is gone, so failures are swallowed by the
    /// implementation. Without this, a reconnected monitor would inherit the stale override
    /// and snapshot from its previous session.
    /// </summary>
    Task ForgetMonitorAsync(MonitorId monitorId, CancellationToken cancellationToken = default);
}
