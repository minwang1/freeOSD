using System;
using System.Collections.Generic;
using System.Linq;
using MonitorControl.Core.Models;

namespace MonitorControl.Core.Services;

/// <summary>
/// Resolves one foreground-application event to the concrete (monitor, profile) targets to
/// apply. Pure and hardware-free: the foreground event carries only the executable path, so
/// the target monitor is derived from the profile's owning monitor instead of from whichever
/// monitor the UI happens to show — the automation outcome no longer depends on UI selection.
///
/// Precedence per monitor: an enabled rule for this executable scoped to the monitor, then
/// that monitor's default, then the migrated legacy global default — the last two only when
/// the named profile actually belongs to the monitor being considered. A rule scoped to a
/// monitor that is not currently discovered, or pairing a monitor key with another monitor's
/// profile, resolves nowhere. Keyless (pre-scoping) rules resolve through their profile.
/// </summary>
public static class AutomationTargetResolver
{
    public static IReadOnlyList<(MonitorDescriptor Monitor, MonitorProfile Profile)> Resolve(
        string executablePath,
        ApplicationAutomationSettings settings,
        IReadOnlyList<MonitorProfile> profiles,
        IReadOnlyList<MonitorDescriptor> monitors)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(profiles);
        ArgumentNullException.ThrowIfNull(monitors);

        var targets = new List<(MonitorDescriptor, MonitorProfile)>();
        foreach (var monitor in monitors)
        {
            var profile = ResolveForMonitor(executablePath, settings, profiles, monitor);
            if (profile is not null) targets.Add((monitor, profile));
        }

        return targets;
    }

    private static MonitorProfile? ResolveForMonitor(
        string executablePath,
        ApplicationAutomationSettings settings,
        IReadOnlyList<MonitorProfile> profiles,
        MonitorDescriptor monitor)
    {
        var monitorKey = ProfileMonitorMatching.KeyOf(monitor);

        // Exact-case first: on case-sensitive filesystems two profiles can differ only by
        // name casing, and the ignore-case fallback must not steal the other monitor's.
        MonitorProfile? ByName(string? name) => name is null
            ? null
            : profiles.FirstOrDefault(profile => string.Equals(profile.Name, name, StringComparison.Ordinal)) ??
              profiles.FirstOrDefault(profile => string.Equals(profile.Name, name, StringComparison.OrdinalIgnoreCase));

        // 1. An enabled rule for this executable that addresses this monitor: either scoped
        //    to the monitor's key, or keyless and naming a profile this monitor owns.
        foreach (var rule in settings.Rules)
        {
            if (!rule.IsEnabled || !string.Equals(rule.ExecutablePath, executablePath, StringComparison.OrdinalIgnoreCase))
                continue;

            var profile = ByName(rule.ProfileName);
            if (profile is null || !ProfileMonitorMatching.Matches(profile, monitor)) continue;
            if (!string.IsNullOrWhiteSpace(rule.MonitorKey) && !KeyAddressesMonitor(rule.MonitorKey, monitorKey))
                continue;

            return profile;
        }

        // 2. This monitor's own default profile.
        if (monitorKey is not null)
        {
            var defaultEntry = settings.Defaults.FirstOrDefault(entry =>
                KeyAddressesMonitor(entry.MonitorKey, monitorKey));
            if (defaultEntry is not null)
            {
                var profile = ByName(defaultEntry.ProfileName);
                if (profile is not null && ProfileMonitorMatching.Matches(profile, monitor))
                    return profile;
            }
        }

        // 3. The migrated legacy global default, only on the monitor its profile belongs to.
        var legacy = ByName(settings.LegacyDefaultProfileName);
        return legacy is not null && ProfileMonitorMatching.Matches(legacy, monitor) ? legacy : null;
    }

    /// <summary>
    /// A scoping key addresses a monitor when it equals the monitor's slot id
    /// (<see cref="ProfileMonitorMatching.KeyOf"/>). One identity, one comparison.
    /// </summary>
    private static bool KeyAddressesMonitor(string? key, string? monitorKey) =>
        !string.IsNullOrWhiteSpace(key) && monitorKey is not null &&
        string.Equals(key, monitorKey, StringComparison.OrdinalIgnoreCase);
}
