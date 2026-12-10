using System;
using MonitorControl.Core.Models;

namespace MonitorControl.Core.Services;

/// <summary>
/// The single ownership predicate between a saved profile and a discovered monitor, plus the
/// scoping-key helper the automation rules/defaults are built on. Kept in Core (not in the App
/// layer) so every profile consumer — manual apply, foreground automation, the editor, the
/// visible-list filter — applies exactly the same rule, and so the rule is testable without
/// hardware.
///
/// Identity is the session slot id only (<see cref="MonitorId.Value"/>, e.g.
/// <c>\\.\DISPLAY1|0|DELL U2415</c>). This matches how curves, arbitration and auto-dim already
/// key monitors, at the accepted cost that a panel moved to another slot keeps none of its
/// saved profiles there, while a different panel in the same slot inherits them.
/// </summary>
public static class ProfileMonitorMatching
{
    /// <summary>The scoping key addressing this monitor: its session slot id, or null if blank.</summary>
    public static string? KeyOf(MonitorDescriptor monitor)
    {
        ArgumentNullException.ThrowIfNull(monitor);
        return string.IsNullOrWhiteSpace(monitor.Id.Value) ? null : monitor.Id.Value;
    }

    /// <summary>
    /// True when <paramref name="profile"/> belongs to <paramref name="monitor"/>: the profile
    /// carries a non-blank identity equal (ignoring case) to the monitor's slot id. A profile
    /// without an identity belongs to no monitor and never applies.
    /// </summary>
    public static bool Matches(MonitorProfile profile, MonitorDescriptor monitor)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(monitor);
        return !string.IsNullOrWhiteSpace(profile.MonitorIdentity) &&
               string.Equals(profile.MonitorIdentity, monitor.Id.Value, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when the profile's stamped identity equals <paramref name="key"/>.</summary>
    public static bool MatchesKey(MonitorProfile profile, string? key) =>
        !string.IsNullOrWhiteSpace(key) &&
        !string.IsNullOrWhiteSpace(profile.MonitorIdentity) &&
        string.Equals(profile.MonitorIdentity, key, StringComparison.OrdinalIgnoreCase);
}
