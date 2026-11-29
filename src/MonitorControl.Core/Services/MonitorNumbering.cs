using System;
using System.Collections.Generic;
using System.Linq;
using MonitorControl.Core.Models;

namespace MonitorControl.Core.Services;

/// <summary>
/// Single source of truth for the identification numbers shown in the monitor picker and in the
/// identify overlay. Numbers come from the current desktop layout only, so they are transient:
/// a rescan, a different arrangement or a restart may renumber the displays, and nothing here is
/// persisted.
/// </summary>
public static class MonitorNumbering
{
    /// <summary>
    /// Orders placements left-to-right, then top-to-bottom, and numbers them from 1. Ties (mirrored
    /// outputs that share one desktop area, or stacked displays with the same origin) fall back to
    /// the Windows display name and then the physical monitor index, so the result is deterministic
    /// for the same set of displays.
    /// </summary>
    public static IReadOnlyList<NumberedMonitor> Create(IEnumerable<MonitorPlacement> placements)
    {
        ArgumentNullException.ThrowIfNull(placements);

        var ordered = placements
            .OrderBy(placement => placement.Left)
            .ThenBy(placement => placement.Top)
            .ThenBy(placement => placement.DisplayName, StringComparer.Ordinal)
            .ThenBy(placement => placement.PhysicalIndex)
            .ToArray();

        var numbered = new NumberedMonitor[ordered.Length];
        for (var index = 0; index < ordered.Length; index++)
        {
            var placement = ordered[index];
            numbered[index] = new NumberedMonitor(
                placement.Id,
                index + 1,
                placement.DisplayName,
                placement.PhysicalIndex,
                placement.Left,
                placement.Top,
                placement.Width,
                placement.Height);
        }

        return numbered;
    }

    /// <summary>Looks up the transient number of one monitor; false when the monitor is not numbered.</summary>
    public static bool TryGetNumber(IReadOnlyList<NumberedMonitor> numbering, MonitorId id, out int number)
    {
        ArgumentNullException.ThrowIfNull(numbering);

        for (var index = 0; index < numbering.Count; index++)
        {
            if (numbering[index].Id != id) continue;
            number = numbering[index].Number;
            return true;
        }

        number = 0;
        return false;
    }
}