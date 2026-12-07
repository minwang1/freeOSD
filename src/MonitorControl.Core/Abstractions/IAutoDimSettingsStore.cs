using System.Threading;
using System.Threading.Tasks;
using MonitorControl.Core.Models;

namespace MonitorControl.Core.Abstractions;

/// <summary>
/// Persistence boundary for the inactive-monitor dim preferences. Only preferences are stored: never
/// monitor handles, runtime idle timers, or hardware snapshots. A missing, unreadable, or
/// unsupported-schema file therefore means "use the defaults", which is always a safe answer.
///
/// Implementations must not throw for I/O problems. A failed save leaves the previous file untouched
/// and is reported through <see cref="AutoDimSettingsSaveResult"/>: the caller decides what to show,
/// and a caller that ignores the result would wrongly claim the new preferences were saved. Neither a
/// failed load nor a failed save may disable the feature or stop the policy loop.
/// </summary>
public interface IAutoDimSettingsStore
{
    /// <summary>Reads the saved preferences, returning <see cref="AutoDimSettings.Default"/> when none can be used.</summary>
    ValueTask<AutoDimSettings> LoadAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically replaces the saved preferences and reports whether the new file is in place. The
    /// returned result is never a silent success: <see cref="AutoDimSettingsSaveResult.Succeeded"/> is
    /// false whenever the write did not complete, and the previously saved file is left intact.
    /// </summary>
    ValueTask<AutoDimSettingsSaveResult> SaveAsync(
        AutoDimSettings settings,
        CancellationToken cancellationToken = default);
}