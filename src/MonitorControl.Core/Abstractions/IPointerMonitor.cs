using System.Threading;
using System.Threading.Tasks;
using MonitorControl.Core.Models;

namespace MonitorControl.Core.Abstractions;

/// <summary>
/// Narrow pointer capability used by the inactive-monitor dim policy. An implementation reads the
/// platform pointer position and maps it onto the current desktop layout, so the policy never sees
/// raw coordinates and never calls a platform API.
///
/// A <c>null</c> result means "no reliable answer for this poll": the layout is unavailable, the
/// position could not be read, or the platform has no global pointer capability. Callers must treat
/// it as "keep the previous state and write nothing", never as "every monitor became inactive".
/// </summary>
public interface IPointerMonitor
{
    ValueTask<MonitorId?> GetActiveMonitorIdAsync(CancellationToken cancellationToken = default);
}