using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MonitorControl.Core.Models;

namespace MonitorControl.Core.Abstractions;

/// <summary>
/// Optional platform capability that reports where each discovered monitor currently sits on the
/// desktop. Implementations must not throw for a missing or ambiguous answer: they return an empty
/// list so monitor discovery still succeeds and only the numbering/identify features are lost.
/// </summary>
public interface IMonitorLayoutProvider
{
    ValueTask<IReadOnlyList<MonitorPlacement>> GetPlacementsAsync(CancellationToken cancellationToken = default);
}