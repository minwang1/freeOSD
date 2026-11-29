using System;
using MonitorControl.Core.Models;
using MonitorControl.Core.Services;

namespace MonitorControl.Core.Tests;

/// <summary>
/// Hardware-independent checks for the transient display numbering. The numbers are the only thing
/// the picker and the identify overlay share, so the ordering and the tie breakers are checked here
/// rather than on a physical multi-monitor setup: an ambiguous order would make the picker and the
/// overlay disagree about which display is "2".
/// </summary>
internal static class MonitorNumberingTests
{
    private static MonitorPlacement Placement(string name, int index, int left, int top, int width = 1920, int height = 1080)
        => new(new MonitorId($"{name}|{index}|Generic PnP Monitor"), name, index, left, top, width, height);

    /// <summary>
    /// Ordering is left-to-right first, then top-to-bottom: the leftmost display is 1, a display
    /// further right is numbered after it, and a display below one with the same left edge follows
    /// the one above it.
    /// </summary>
    public static void NumbersRunLeftToRightThenTopToBottom()
    {
        var numbering = MonitorNumbering.Create(
        [
            Placement(@"\\.\\DISPLAY3", 0, 1920, 1080),
            Placement(@"\\.\\DISPLAY1", 0, 0, 0),
            Placement(@"\\.\\DISPLAY4", 0, 1920, 0),
            Placement(@"\\.\\DISPLAY2", 0, 0, 1080)
        ]);

        Check.Equal(4, numbering.Count);
        Check.Equal(@"\\.\\DISPLAY1", numbering[0].DisplayName);
        Check.Equal(@"\\.\\DISPLAY2", numbering[1].DisplayName);
        Check.Equal(@"\\.\\DISPLAY4", numbering[2].DisplayName);
        Check.Equal(@"\\.\\DISPLAY3", numbering[3].DisplayName);
        for (var index = 0; index < numbering.Count; index++)
            Check.Equal(index + 1, numbering[index].Number);
    }

    /// <summary>
    /// Equal positions (mirrored outputs, stacked displays) fall back to the display name and then
    /// the physical index, so the same set of monitors always produces the same numbers.
    /// </summary>
    public static void TiesBreakOnDisplayNameThenPhysicalIndex()
    {
        var numbering = MonitorNumbering.Create(
        [
            Placement(@"\\.\\DISPLAY2", 1, 0, 0),
            Placement(@"\\.\\DISPLAY2", 0, 0, 0),
            Placement(@"\\.\\DISPLAY1", 0, 0, 0)
        ]);

        Check.Equal(@"\\.\\DISPLAY1", numbering[0].DisplayName);
        Check.Equal(0, numbering[1].PhysicalIndex);
        Check.Equal(1, numbering[2].PhysicalIndex);
    }

    /// <summary>
    /// Input order must not matter: the numbering is derived from the positions alone.
    /// </summary>
    public static void NumberingIsIndependentOfInputOrder()
    {
        var forward = MonitorNumbering.Create(
        [
            Placement(@"\\.\\DISPLAY1", 0, 0, 0),
            Placement(@"\\.\\DISPLAY2", 0, 1920, 0)
        ]);
        var reversed = MonitorNumbering.Create(
        [
            Placement(@"\\.\\DISPLAY2", 0, 1920, 0),
            Placement(@"\\.\\DISPLAY1", 0, 0, 0)
        ]);

        Check.Equal(forward[0].Id, reversed[0].Id);
        Check.Equal(forward[1].Id, reversed[1].Id);
        Check.Equal(forward[0].Number, reversed[0].Number);
        Check.Equal(forward[1].Number, reversed[1].Number);
    }

    /// <summary>
    /// A mirrored group reports the same desktop rectangle for every physical monitor. The numbers
    /// stay distinct (the picker must separate them) while the bounds stay identical, which is what
    /// lets the identify overlay collapse the group into one window.
    /// </summary>
    public static void MirroredOutputsShareOneDesktopArea()
    {
        var numbering = MonitorNumbering.Create(
        [
            Placement(@"\\.\\DISPLAY1", 0, 0, 0),
            Placement(@"\\.\\DISPLAY1", 1, 0, 0)
        ]);

        Check.Equal(2, numbering.Count);
        Check.False(numbering[0].Number == numbering[1].Number);
        Check.Equal(numbering[0].Left, numbering[1].Left);
        Check.Equal(numbering[0].Top, numbering[1].Top);
        Check.Equal(numbering[0].Width, numbering[1].Width);
        Check.Equal(numbering[0].Height, numbering[1].Height);
    }

    /// <summary>No placements (platform without layout support) means no numbers at all.</summary>
    public static void EmptyPlacementsProduceNoNumbers()
    {
        var numbering = MonitorNumbering.Create(Array.Empty<MonitorPlacement>());
        Check.Equal(0, numbering.Count);
    }

    /// <summary>The lookup used by the picker reports unknown monitors instead of guessing a number.</summary>
    public static void TryGetNumberFindsOnlyNumberedMonitors()
    {
        var numbering = MonitorNumbering.Create([Placement(@"\\.\\DISPLAY1", 0, 0, 0)]);
        Check.True(MonitorNumbering.TryGetNumber(numbering, numbering[0].Id, out var number));
        Check.Equal(1, number);
        Check.False(MonitorNumbering.TryGetNumber(numbering, new MonitorId(@"\\.\\DISPLAY9|0|Generic PnP Monitor"), out var missing));
        Check.Equal(0, missing);
    }
}