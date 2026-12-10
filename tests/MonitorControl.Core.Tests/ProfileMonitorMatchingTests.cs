using System;
using System.Collections.Generic;
using System.Linq;
using MonitorControl.Core.Models;
using MonitorControl.Core.Services;

namespace MonitorControl.Core.Tests;

/// <summary>
/// Hardware-independent checks for profile-to-monitor ownership and for the foreground
/// automation target resolver. Identity is the session slot id only
/// (<c>\\.\DISPLAYn|index|description</c>), so the "hardware" here is a factory of synthetic
/// descriptors with realistic slot strings; no physical monitor is involved.
/// </summary>
internal static class ProfileMonitorMatchingTests
{
    // --- Mock underlying data -------------------------------------------------

    private const string SlotA = "eaebfa67-ad10-5240-91a2-803b9b4015ea";
    private const string SlotB = "fd99a37c-5111-5db5-86a7-21707034d82b";

    private static MonitorDescriptor Monitor(string slotId) =>
        new(new MonitorId(slotId), $"Mock {slotId}");

    private static MonitorProfile Profile(string name, string? identity) =>
        new(1, name, DateTimeOffset.UnixEpoch, identity,
            new Dictionary<byte, uint>(), new Dictionary<string, IdentifiedControlMetadata>());

    private static readonly MonitorDescriptor MonitorA = Monitor(SlotA);
    private static readonly MonitorDescriptor MonitorB = Monitor(SlotB);
    private static readonly MonitorProfile ProfileA = Profile("PA", SlotA);
    private static readonly MonitorProfile ProfileB = Profile("PB", SlotB);
    private static readonly MonitorProfile[] AllProfiles = [ProfileA, ProfileB];
    private static readonly MonitorDescriptor[] AllMonitors = [MonitorA, MonitorB];

    private static ApplicationAutomationSettings Settings(
        IReadOnlyList<ApplicationProfileRule>? rules = null,
        IReadOnlyList<MonitorProfileDefault>? defaults = null,
        string? legacyDefault = null) =>
        new(rules ?? [], defaults ?? [], true, legacyDefault);

    private static string[] ResolveNames(ApplicationAutomationSettings settings, string exe = "game.exe") =>
        AutomationTargetResolver.Resolve(exe, settings, AllProfiles, AllMonitors)
            .Select(target => $"{target.Monitor.Id.Value}/{target.Profile.Name}")
            .ToArray();

    // --- Ownership predicate --------------------------------------------------

    /// <summary>Same slot: the profile belongs to the monitor currently in that slot.</summary>
    public static void SameSlotMatches()
    {
        Check.True(ProfileMonitorMatching.Matches(ProfileA, MonitorA));
        Check.True(ProfileMonitorMatching.Matches(ProfileB, MonitorB));
    }

    /// <summary>
    /// Different slot: no match — a panel moved to another slot keeps none of its profiles
    /// there. This codifies the accepted slot-identity semantics (same as curves).
    /// </summary>
    public static void DifferentSlotDoesNotMatch()
    {
        Check.False(ProfileMonitorMatching.Matches(ProfileA, MonitorB));
        Check.False(ProfileMonitorMatching.Matches(ProfileB, MonitorA));
    }

    /// <summary>The slot comparison ignores case, like every other identity comparison.</summary>
    public static void SlotMatchIsCaseInsensitive()
    {
        var profile = Profile("legacy", SlotA.ToLowerInvariant());
        Check.True(ProfileMonitorMatching.Matches(profile, MonitorA));
    }

    /// <summary>A profile without an identity is owned by no monitor and never auto-applies.</summary>
    public static void NullIdentityMatchesNoMonitor()
    {
        var orphan = Profile("orphan", null);
        Check.False(ProfileMonitorMatching.Matches(orphan, MonitorA));
        Check.False(ProfileMonitorMatching.Matches(Profile("blank", "  "), MonitorA));
    }

    // --- Automation target resolver ------------------------------------------

    /// <summary>The same executable may bind different profiles on different monitors.</summary>
    public static void PerMonitorRulesResolveToBothTargets()
    {
        var settings = Settings(rules:
        [
            new("game.exe", "PA", MonitorKey: SlotA),
            new("game.exe", "PB", MonitorKey: SlotB)
        ]);
        Check.Equal($"{SlotA}/PA,{SlotB}/PB", string.Join(",", ResolveNames(settings)));
    }

    /// <summary>An executable rule outranks that monitor's default profile.</summary>
    public static void RuleBeatsMonitorDefault()
    {
        var settings = Settings(
            rules: [new("game.exe", "PA", MonitorKey: SlotA)],
            defaults: [new MonitorProfileDefault(SlotA, "PB")]);
        // PB does not belong to A, so the stale default resolves nowhere and the rule wins.
        Check.Equal($"{SlotA}/PA", string.Join(",", ResolveNames(settings)));
    }

    /// <summary>The migrated legacy global default applies only on its profile's own monitor.</summary>
    public static void LegacyDefaultAppliesOnlyToOwningMonitor()
    {
        var settings = Settings(legacyDefault: "PB");
        Check.Equal($"{SlotB}/PB", string.Join(",", ResolveNames(settings)));
    }

    /// <summary>A per-monitor default applies to foreground apps with no matching rule.</summary>
    public static void PerMonitorDefaultAppliesWithoutRule()
    {
        var settings = Settings(defaults: [new(SlotA, "PA")]);
        Check.Equal($"{SlotA}/PA", string.Join(",", ResolveNames(settings)));
    }

    /// <summary>A rule whose monitor is currently absent resolves to no target, silently.</summary>
    public static void RuleForAbsentMonitorResolvesNowhere()
    {
        var settings = Settings(rules: [new("game.exe", "PA", MonitorKey: "00000000-0000-5000-8000-000000000009")]);
        Check.Equal("", string.Join(",", ResolveNames(settings)));
    }

    /// <summary>A rule pairing a monitor key with another monitor's profile is stale and skipped.</summary>
    public static void StaleRuleProfilePairingIsSkipped()
    {
        var settings = Settings(rules: [new("game.exe", "PB", MonitorKey: SlotA)]);
        Check.Equal("", string.Join(",", ResolveNames(settings)));
    }

    /// <summary>Pre-scoping rules (null key) resolve through the profile they name.</summary>
    public static void KeylessRuleResolvesThroughItsProfile()
    {
        var settings = Settings(rules: [new ApplicationProfileRule("game.exe", "PA")]);
        Check.Equal($"{SlotA}/PA", string.Join(",", ResolveNames(settings)));
    }

    /// <summary>Disabled rules never resolve, even with a matching profile.</summary>
    public static void DisabledRuleResolvesNowhere()
    {
        var settings = Settings(rules: [new ApplicationProfileRule("game.exe", "PA", IsEnabled: false)]);
        Check.Equal("", string.Join(",", ResolveNames(settings)));
    }
}
