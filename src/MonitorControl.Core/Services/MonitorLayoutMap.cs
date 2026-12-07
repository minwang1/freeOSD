using System;
using System.Collections.Generic;
using MonitorControl.Core.Models;

namespace MonitorControl.Core.Services;

/// <summary>
/// Maps a point in desktop coordinates onto the monitor whose rectangle contains it. Kept separate
/// from the platform pointer adapter so the geometry is testable without a cursor or a display.
/// </summary>
public static class MonitorLayoutMap
{
    /// <summary>
    /// Returns the monitor under (<paramref name="x"/>, <paramref name="y"/>), or <c>null</c> when the
    /// point falls in a gap between rectangles, when no rectangle has a usable size, or when the
    /// layout is empty. A <c>null</c> answer means "keep the last known active monitor".
    ///
    /// Rectangles are treated as half-open: the left/top edge belongs to the monitor, the
    /// right/bottom edge belongs to whatever sits next to it. Without that rule a shared edge would
    /// match two monitors and the answer would depend on enumeration order.
    /// </summary>
    public static MonitorId? TryGetMonitorId(
        IReadOnlyList<MonitorPlacement> placements,
        int x,
        int y)
    {
        ArgumentNullException.ThrowIfNull(placements);

        for (var index = 0; index < placements.Count; index++)
        {
            var placement = placements[index];
            if (placement.Width <= 0 || placement.Height <= 0) continue;

            if (x < placement.Left || x >= placement.Left + placement.Width) continue;
            if (y < placement.Top || y >= placement.Top + placement.Height) continue;

            return placement.Id;
        }

        return null;
    }
}