using System;

namespace MonitorControl.Core.Services;

/// <summary>
/// Decides whether a reported monitor name is a real model or one of the placeholders Windows
/// substitutes when it has no EDID name. The picker must never present a placeholder as a model,
/// so the check lives here and is shared by the Windows identity lookup and the UI label.
/// </summary>
public static class MonitorModelName
{
    private static readonly string[] Placeholders =
    [
        "generic pnp monitor",
        "generic non-pnp monitor",
        "generic non pnp monitor",
        "pnp monitor",
        "generic monitor",
        "default monitor",
        "unknown monitor",
        "unknown display",
        "none"
    ];

    /// <summary>True when the name is empty or a known Windows placeholder.</summary>
    public static bool IsPlaceholder(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return true;
        var trimmed = name.Trim();
        foreach (var placeholder in Placeholders)
        {
            if (string.Equals(trimmed, placeholder, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    /// <summary>Returns the trimmed name when it is a real model, otherwise null.</summary>
    public static string? Resolve(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var trimmed = name.Trim();
        return IsPlaceholder(trimmed) ? null : trimmed;
    }
}