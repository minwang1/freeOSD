using Avalonia.Media;

namespace MonitorControl.App.Controls;

/// <summary>
/// Path geometry for the small inline chart icons. The app deliberately ships no icon package,
/// so the anchor list reuses these two glyphs on a 16×16 grid.
/// </summary>
public static class CurveIcons
{
    /// <summary>Trash glyph used by the anchor list's delete button.</summary>
    public static Geometry Delete { get; } = Geometry.Parse(
        "M 3,4 L 13,4 L 13,5.4 L 11.6,5.4 L 11.1,14.4 L 4.9,14.4 L 4.4,5.4 L 3,5.4 Z " +
        "M 6,1.4 L 10,1.4 L 10,2.8 L 13.6,2.8 L 13.6,4 L 2.4,4 L 2.4,2.8 L 6,2.8 Z");
}