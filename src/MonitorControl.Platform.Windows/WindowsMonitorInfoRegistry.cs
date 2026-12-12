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
    string? Model = null,
    uint SourceId = 0,
    string? SourceAdapterLuidText = null);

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
    // Double-checked locking over an immutable snapshot:
    //  - reads hit the volatile snapshot with no lock (fast path);
    //  - a miss takes RefreshGate, re-checks the snapshot (second check), then re-checks
    //    the per-generation miss cache before paying one full enumeration;
    //  - ReplaceAll (discovery) also takes RefreshGate and bumps the generation, so a
    //    refresh that started in the previous generation can never poison the new one.
    private static readonly object RefreshGate = new();
    private static volatile IReadOnlyDictionary<string, MonitorInfoEntry> _snapshot =
        new Dictionary<string, MonitorInfoEntry>(StringComparer.OrdinalIgnoreCase);
    // Only mutated under RefreshGate; reads there are lock-protected (no volatile long in C#).
    private static long _generation;
    private static readonly Dictionary<string, long> MissesByKey = new(StringComparer.OrdinalIgnoreCase);

    internal static int MissRefreshCount { get; private set; }

    public static void ReplaceAll(IEnumerable<MonitorInfoEntry> entries)
    {
        lock (RefreshGate)
        {
            var fresh = new Dictionary<string, MonitorInfoEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in entries)
                fresh[entry.StableKey] = entry;
            _snapshot = fresh;
            _generation++;
            MissesByKey.Clear();
        }
    }

    public static MonitorInfoEntry? Find(string stableKey) =>
        _snapshot.TryGetValue(stableKey, out var entry) ? entry : null;

    public static IReadOnlyList<MonitorInfoEntry> Snapshot() => _snapshot.Values.ToArray();

    public static bool TryGetGdiName(string stableKey, out string gdiName)
    {
        if (Find(stableKey) is { } entry)
        {
            gdiName = entry.GdiName;
            return true;
        }

        lock (RefreshGate)
        {
            if (Find(stableKey) is { } rechecked)
            {
                gdiName = rechecked.GdiName;
                return true;
            }

            if (MissesByKey.TryGetValue(stableKey, out var missGeneration) && missGeneration == _generation)
            {
                gdiName = string.Empty;
                return false;
            }

            MissRefreshCount++;
            var targets = WindowsMonitorBackend.ReadActiveTargetInfos();
            var fresh = new Dictionary<string, MonitorInfoEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in ComputeKeys(targets))
            {
                var refreshed = ToEntry(pair.Inputs, pair.StableKey, null, null);
                fresh[refreshed.StableKey] = refreshed;
            }

            _snapshot = fresh;
            _generation++;
            MissesByKey.Clear();
            if (fresh.TryGetValue(stableKey, out var refreshedEntry))
            {
                gdiName = refreshedEntry.GdiName;
                return true;
            }

            MissesByKey[stableKey] = _generation;
            gdiName = string.Empty;
            return false;
        }
    }

    /// <summary>
    /// Recomputes keys for every active target and replaces the snapshot wholesale
    /// (the enumeration is the current topology truth, so GDI mappings are corrected
    /// and vanished entries pruned).
    /// </summary>
    public static void RefreshFromTargets()
    {
        lock (RefreshGate)
        {
            var targets = WindowsMonitorBackend.ReadActiveTargetInfos();
            var fresh = new Dictionary<string, MonitorInfoEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in ComputeKeys(targets))
            {
                var entry = ToEntry(pair.Inputs, pair.StableKey, null, null);
                fresh[entry.StableKey] = entry;
            }

            _snapshot = fresh;
            _generation++;
            MissesByKey.Clear();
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
