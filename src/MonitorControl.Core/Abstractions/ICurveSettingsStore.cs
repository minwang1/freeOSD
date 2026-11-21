using System.Threading;
using System.Threading.Tasks;
using MonitorControl.Core.Models;

namespace MonitorControl.Core.Abstractions;

/// <summary>
/// Persistence boundary for per-monitor daily curves. Implementations store one versioned
/// document per monitor identity in the per-user data area and must never throw for a missing,
/// unreadable, or unsupported-schema file: they return null so the caller can fall back to a
/// default curve derived from the monitor's current value.
/// </summary>
public interface ICurveSettingsStore
{
    /// <summary>Returns the saved curve for a monitor, or null when none is usable.</summary>
    ValueTask<MonitorCurveSettings?> LoadAsync(MonitorId monitorId, CancellationToken cancellationToken = default);

    /// <summary>Atomically replaces the saved curve for a monitor.</summary>
    ValueTask SaveAsync(MonitorCurveSettings settings, CancellationToken cancellationToken = default);
}