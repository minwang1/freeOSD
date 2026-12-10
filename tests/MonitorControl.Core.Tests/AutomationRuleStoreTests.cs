using System;
using System.IO;
using System.Threading.Tasks;
using MonitorControl.App.Services;
using MonitorControl.Core.Models;

namespace MonitorControl.Core.Tests;

/// <summary>
/// Hardware-independent checks for the automation rule store (schema 5 only). Fixtures are
/// written through a real store in a temporary directory; older schemas are rejected outright
/// (development-stage format, no migration ladder).
/// </summary>
internal static class AutomationRuleStoreTests
{
    private const string KeyA = "eaebfa67-ad10-5240-91a2-803b9b4015ea";
    private const string KeyB = "fd99a37c-5111-5db5-86a7-21707034d82b";

    private static string NewTempFilePath(out string directory)
    {
        directory = Path.Combine(Path.GetTempPath(), "freeosd-rule-store-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, "automation-rules.json");
    }

    /// <summary>Schema 5 round-trips per-monitor rules, per-monitor defaults and the legacy slot.</summary>
    public static async Task Schema5RoundTripAsync()
    {
        var path = NewTempFilePath(out var directory);
        try
        {
            var store = new AutomationRuleStore(path);
            var settings = new ApplicationAutomationSettings(
                [new ApplicationProfileRule("game.exe", "PA", MonitorKey: KeyA)],
                [new MonitorProfileDefault(KeyB, "PB")],
                IsEnabled: true,
                LegacyDefaultProfileName: "PA");
            await store.SaveAsync(settings);

            var loaded = await store.LoadAsync();
            Check.True(loaded.IsEnabled);
            Check.Equal("PA", loaded.LegacyDefaultProfileName);
            Check.Equal(KeyA, loaded.Rules[0].MonitorKey);
            Check.Equal(1, loaded.Defaults.Count);
            Check.Equal(KeyB, loaded.Defaults[0].MonitorKey);
            Check.Equal("PB", loaded.Defaults[0].ProfileName);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    /// <summary>A schema 4 document (pre-scoping shape) is rejected, locking the simplification.</summary>
    public static async Task Schema4IsRejectedAsync()
    {
        var path = NewTempFilePath(out var directory);
        try
        {
            await File.WriteAllTextAsync(path, """
                {"SchemaVersion":4,"Rules":[{"ExecutablePath":"C:\\games\\game.exe","ProfileName":"PA","IsEnabled":true}],"DefaultProfileName":"PA","IsEnabled":true}
                """);
            var store = new AutomationRuleStore(path);

            await Check.ThrowsAsync<InvalidDataException>(() => store.LoadAsync());
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    /// <summary>An unknown schema version is rejected instead of being silently misread.</summary>
    public static async Task UnsupportedVersionThrowsAsync()
    {
        var path = NewTempFilePath(out var directory);
        try
        {
            await File.WriteAllTextAsync(path, """{"SchemaVersion":99,"Rules":[]}""");
            var store = new AutomationRuleStore(path);

            await Check.ThrowsAsync<InvalidDataException>(() => store.LoadAsync());
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
