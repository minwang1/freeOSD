using System;
using System.Collections.Generic;
using System.Linq;
using MonitorControl.Core.Services;

namespace MonitorControl.Platform.Windows;

/// <summary>Key-generation inputs captured for one physical DisplayConfig target.</summary>
internal sealed record TargetKeyInputs(
    string GdiName,
    string? FriendlyName,
    string? EdidName,
    string? Manufacturer,
    string? Product,
    string? DescriptorSerial,
    uint? NumericSerial,
    string? DevicePath,
    string AdapterLuidText,
    uint TargetId,
    uint ConnectorInstance,
    string? Model = null);

/// <summary>Everything discovery learned about one physical monitor, keyed by its stable key.</summary>
internal sealed record MonitorInfoEntry(
    string StableKey,
    string GdiName,
    string? Description,
    int? Index,
    string? Manufacturer,
    string? Product,
    char? SerialTier,
    string? Serial,
    string? DevicePath,
    uint ConnectorInstance,
    string AdapterLuidText);

/// <summary>
/// In-process registry of discovered monitors keyed by stable key. Discovery replaces the
/// whole snapshot atomically; consumers (notably the display-settings backend, which receives
/// only a <c>MonitorId</c>) query the current GDI name instead of parsing it out of the id.
/// A miss triggers one synchronous re-enumeration from DisplayConfig (the same cost profile
/// the display-settings backend already pays per operation).
/// </summary>
internal static class WindowsMonitorInfoRegistry
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, MonitorInfoEntry> Entries = new(StringComparer.OrdinalIgnoreCase);
    // Stable keys that a targeted refresh already failed to resolve in this discovery
    // generation (e.g. legacy slot-fallback monitors, which are never registered). Caching
    // the miss bounds registry sweeps to once per key per generation instead of one full
    // DisplayConfig+EDID enumeration per HDR/mode call.
    private static readonly HashSet<string> Misses = new(StringComparer.OrdinalIgnoreCase);

    internal static int MissRefreshCount { get; private set; }

    public static void ReplaceAll(IEnumerable<MonitorInfoEntry> entries)
    {
        lock (Gate)
        {
            Entries.Clear();
            Misses.Clear();
            foreach (var entry in entries)
                Entries[entry.StableKey] = entry;
        }
    }

    public static MonitorInfoEntry? Find(string stableKey)
    {
        lock (Gate)
        {
            return Entries.TryGetValue(stableKey, out var entry) ? entry : null;
        }
    }

    public static IReadOnlyList<MonitorInfoEntry> Snapshot()
    {
        lock (Gate)
        {
            return Entries.Values.ToArray();
        }
    }

    public static bool TryGetGdiName(string stableKey, out string gdiName)
    {
        if (Find(stableKey) is { } entry)
        {
            gdiName = entry.GdiName;
            return true;
        }

        lock (Gate)
        {
            if (Misses.Contains(stableKey))
            {
                gdiName = string.Empty;
                return false;
            }
        }

        lock (Gate) MissRefreshCount++;
        RefreshFromTargets();
        if (Find(stableKey) is { } refreshed)
        {
            gdiName = refreshed.GdiName;
            return true;
        }

        lock (Gate) Misses.Add(stableKey);
        gdiName = string.Empty;
        return false;
    }

    /// <summary>
    /// Recomputes keys for every active target and merges in only entries whose key is not
    /// already registered — a refresh never rewrites an existing key's GDI mapping (discovery
    /// ReplaceAll remains the authoritative full update).
    /// </summary>
    public static void RefreshFromTargets()
    {
        var targets = WindowsMonitorBackend.ReadActiveTargetInfos();
        var keyed = ComputeKeys(targets);
        lock (Gate)
        {
            foreach (var pair in keyed)
            {
                var entry = ToEntry(pair.Inputs, pair.StableKey, null, null);
                if (!Entries.ContainsKey(entry.StableKey))
                    Entries[entry.StableKey] = entry;
            }
        }
    }

    internal static MonitorInfoEntry ToEntry(TargetKeyInputs inputs, string stableKey, string? description, int? index)
    {
        var selected = MonitorStableKey.SelectSerial(inputs.DescriptorSerial, inputs.NumericSerial);
        return new MonitorInfoEntry(
            stableKey,
            inputs.GdiName,
            description,
            index,
            inputs.Manufacturer,
            inputs.Product,
            selected?.Tier,
            selected?.Serial,
            inputs.DevicePath,
            inputs.ConnectorInstance,
            inputs.AdapterLuidText);
    }

    /// <summary>
    /// Assigns a stable key per target, then disambiguates collisions (identical valid
    /// serials on two units) with a connector suffix assigned in topology-invariant sort
    /// order — never by GDI name or enumeration order.
    /// </summary>
    internal static IReadOnlyList<(TargetKeyInputs Inputs, string StableKey)> ComputeKeys(
        IReadOnlyList<TargetKeyInputs> targets)
    {
        var baseKeys = targets
            .Select(target => MonitorStableKey.Compute(
                target.Manufacturer, target.Product, target.DescriptorSerial, target.NumericSerial))
            .ToArray();
        var result = new string[targets.Count];
        for (var i = 0; i < targets.Count; i++) result[i] = baseKeys[i];

        var groups = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < targets.Count; i++)
        {
            if (!groups.TryGetValue(baseKeys[i], out var members))
                groups[baseKeys[i]] = members = [];
            members.Add(i);
        }

        foreach (var members in groups.Values)
        {
            if (members.Count < 2) continue;
            var ordered = members
                .OrderBy(index => targets[index].AdapterLuidText, StringComparer.Ordinal)
                .ThenBy(index => targets[index].ConnectorInstance)
                .ThenBy(index => targets[index].DevicePath, StringComparer.Ordinal)
                .ToArray();
            for (var rank = 0; rank < ordered.Length; rank++)
                result[ordered[rank]] = $"{baseKeys[ordered[rank]]}+c{rank + 1}";
        }

        return targets.Zip(result, (inputs, key) => (inputs, key)).ToArray();
    }
}
