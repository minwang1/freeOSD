using System;
using System.Collections.Generic;
using System.Linq;
using MonitorControl.Core.Services;
using MonitorControl.Platform.Windows;

namespace MonitorControl.Core.Tests;

/// <summary>
/// Hardware-independent checks for the stable monitor key derivation. The key is a
/// deterministic name-based UUID over the EDID invariants only (manufacturer, product,
/// serial tier) — never GDI names, indexes, descriptions, device paths or connector data,
/// so topology changes, power cycles and replugs cannot change it. Expected UUIDs below are
/// the v5-style derivation (SHA-256 of the canonical string, first 16 bytes with version /
/// variant bits set) computed independently of the implementation under test.
/// </summary>
internal static class MonitorStableKeyTests
{
    /// <summary>Descriptor serial tier: canonical `v1|DEL|A0F2|d:CN0X91K47`.</summary>
    public static void DescriptorSerialKeyMatchesExpectedUuid()
    {
        var key = MonitorStableKey.Compute("DEL", "A0F2", "CN0X91K47", null);
        Check.Equal("eaebfa67-ad10-5240-91a2-803b9b4015ea", key);
    }

    /// <summary>Descriptor serial wins over a placeholder numeric serial (HP/ASUS pattern).</summary>
    public static void DescriptorSerialBeatsPlaceholderNumericSerial()
    {
        var key = MonitorStableKey.Compute("HPN", "3345", "CNF55109XY", 0x01010101);
        Check.Equal("a32a19fc-cdd3-57a0-be0d-c7e27416a19f", key);
    }

    /// <summary>Numeric tier when no valid descriptor serial exists.</summary>
    public static void NumericSerialKeyMatchesExpectedUuid()
    {
        var key = MonitorStableKey.Compute("DEL", "A0F2", null, 0x0A3F9C21);
        Check.Equal("d7fe870a-4aab-5189-9e6b-9b00f258fdf8", key);
    }

    /// <summary>No valid serial at all: manufacturer+product only (same for every unit of the model).</summary>
    public static void NoSerialKeyMatchesExpectedUuid()
    {
        var key = MonitorStableKey.Compute("SAM", "0F0F", null, null);
        Check.Equal("fd99a37c-5111-5db5-86a7-21707034d82b", key);
    }

    /// <summary>Placeholder descriptor serials are rejected and fall through to the numeric tier.</summary>
    public static void PlaceholderDescriptorSerialsFallThroughToNumeric()
    {
        foreach (var placeholder in new[] { "000000", "0", "NONE", "unknown", "AB", "   " })
        {
            var key = MonitorStableKey.Compute("DEL", "A0F2", placeholder, 0x0A3F9C21);
            Check.Equal("d7fe870a-4aab-5189-9e6b-9b00f258fdf8", key);
        }
    }

    /// <summary>Placeholder numeric serials are rejected and fall through to the no-serial tier.</summary>
    public static void PlaceholderNumericSerialsFallThroughToNone()
    {
        foreach (var placeholder in new uint[] { 0u, 0x01010101u, 0xFFFFFFFFu, 0xABABABABU, 0x30303030u })
        {
            var key = MonitorStableKey.Compute("SAM", "0F0F", null, placeholder);
            Check.Equal("fd99a37c-5111-5db5-86a7-21707034d82b", key);
        }
    }

    /// <summary>Trimming and case normalization: padded/lowercase inputs yield the canonical key.</summary>
    public static void InputsAreTrimmedAndCaseNormalized()
    {
        var key = MonitorStableKey.Compute(" del ", "a0f2", " cn0x91k47 ", null);
        Check.Equal("eaebfa67-ad10-5240-91a2-803b9b4015ea", key);
    }

    /// <summary>Missing vendor/product degrade to sentinels instead of throwing or going empty.</summary>
    public static void MissingVendorProductUseSentinels()
    {
        var key = MonitorStableKey.Compute(null, null, "CN0X91K47", null);
        Check.True(Guid.TryParse(key, out _), "key must be a UUID");
        Check.Equal(key, MonitorStableKey.Compute("UNK", "0000", "CN0X91K47", null));
    }

    /// <summary>
    /// Two units reporting the same valid serial are disambiguated by connector rank, and
    /// the assignment does not depend on enumeration order.
    /// </summary>
    public static void DuplicateSerialsAreDisambiguatedByConnectorOrder()
    {
        TargetKeyInputs Target(uint connector, string luid) => new(
            @"\\.\DISPLAY1", null, null, "DEL", "A0F2", "DUPLICATE1", null, null, luid, 0, connector);
        var first = Target(2, "00000000:00000001");
        var second = Target(1, "00000000:00000001");

        var forward = WindowsMonitorInfoRegistry.ComputeKeys([first, second]);
        var reversed = WindowsMonitorInfoRegistry.ComputeKeys([second, first]);

        Check.True(forward[0].StableKey.EndsWith("+c2", StringComparison.Ordinal));
        Check.True(forward[1].StableKey.EndsWith("+c1", StringComparison.Ordinal));
        Check.Equal(forward[0].StableKey, reversed[1].StableKey);
        Check.Equal(forward[1].StableKey, reversed[0].StableKey);
        Check.True(forward.Select(pair => pair.StableKey).Distinct().Count() == 2);
    }

    /// <summary>A registry miss is refreshed once per discovery generation, then negatively cached.</summary>
    public static void RegistryMissIsCachedWithinGeneration()
    {
        WindowsMonitorInfoRegistry.ReplaceAll([]);
        var before = WindowsMonitorInfoRegistry.MissRefreshCount;

        Check.False(WindowsMonitorInfoRegistry.TryGetGdiName("missing-stable-key", out _));
        Check.False(WindowsMonitorInfoRegistry.TryGetGdiName("missing-stable-key", out _));
        Check.Equal(before + 1, WindowsMonitorInfoRegistry.MissRefreshCount);

        WindowsMonitorInfoRegistry.ReplaceAll([]);
        Check.False(WindowsMonitorInfoRegistry.TryGetGdiName("missing-stable-key", out _));
        Check.Equal(before + 2, WindowsMonitorInfoRegistry.MissRefreshCount);
    }

    /// <summary>Concurrent misses for one key refresh exactly once per generation (DCL).</summary>
    public static void RegistryConcurrentMissesRefreshOnce()
    {
        WindowsMonitorInfoRegistry.ReplaceAll([]);
        var before = WindowsMonitorInfoRegistry.MissRefreshCount;

        System.Threading.Tasks.Parallel.For(0, 8, i =>
        {
            WindowsMonitorInfoRegistry.TryGetGdiName("missing-concurrent-key", out var _gdi);
        });

        Check.Equal(before + 1, WindowsMonitorInfoRegistry.MissRefreshCount);
    }

    /// <summary>The same inputs always derive the same key; different serials never collide here.</summary>
    public static void DerivationIsDeterministic()
    {
        var first = MonitorStableKey.Compute("DEL", "A0F2", "CN0X91K47", null);
        var second = MonitorStableKey.Compute("DEL", "A0F2", "CN0X91K47", null);
        Check.Equal(first, second);
        Check.True(first != MonitorStableKey.Compute("DEL", "A0F2", "CN0X91K48", null));
        Check.Equal(36, first.Length);
    }
}
