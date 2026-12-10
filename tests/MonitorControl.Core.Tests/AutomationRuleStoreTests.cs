using System;
using System.IO;
using System.Threading.Tasks;
using MonitorControl.App.Services;
using MonitorControl.Core.Models;

namespace MonitorControl.Core.Tests;

/// <summary>
/// Hardware-independent checks for the automation rule store migration ladder. Fixtures are
/// hand-written JSON documents (schema 1 through 4) in a temporary directory; schema 5 is
/// exercised by round-trip. The one-way-door guarantee under test: the first schema 5 save
/// over a legacy file leaves a sidecar backup of the legacy content.
/// </summary>
internal static class AutomationRuleStoreTests
{
    private const string Schema4Json = """
        {"SchemaVersion":4,"Rules":[{"ExecutablePath":"C:\\games\\game.exe","ProfileName":"PA","IsEnabled":true}],"DefaultProfileName":"PA","IsEnabled":true}
        """;

    private static string NewTempFilePath(out string directory)
    {
        directory = Path.Combine(Path.GetTempPath(), "freeosd-rule-store-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, "automation-rules.json");
    }

    /// <summary>Schema 4's global default migrates to the legacy wildcard slot, rules keyless.</summary>
    public static async Task Schema4MigratesDefaultToLegacyAsync()
    {
        var path = NewTempFilePath(out var directory);
        try
        {
            await File.WriteAllTextAsync(path, Schema4Json);
            var settings = await new AutomationRuleStore(path).LoadAsync();

            Check.True(settings.IsEnabled);
            Check.Equal("PA", settings.LegacyDefaultProfileName);
            Check.Equal(0, settings.Defaults.Count);
            Check.Equal(1, settings.Rules.Count);
            Check.Equal(null, settings.Rules[0].MonitorKey);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    /// <summary>Schema 5 round-trips per-monitor rules, per-monitor defaults and the legacy slot.</summary>
    public static async Task Schema5RoundTripAsync()
    {
        var path = NewTempFilePath(out var directory);
        try
        {
            var store = new AutomationRuleStore(path);
            var settings = new ApplicationAutomationSettings(
                [new ApplicationProfileRule("game.exe", "PA", MonitorKey: @"\\.\DISPLAY1|0|DELL U2415")],
                [new MonitorProfileDefault(@"\\.\DISPLAY2|0|Mi Monitor", "PB")],
                IsEnabled: true,
                LegacyDefaultProfileName: "PA");
            await store.SaveAsync(settings);

            var loaded = await store.LoadAsync();
            Check.True(loaded.IsEnabled);
            Check.Equal("PA", loaded.LegacyDefaultProfileName);
            Check.Equal(@"\\.\DISPLAY1|0|DELL U2415", loaded.Rules[0].MonitorKey);
            Check.Equal(1, loaded.Defaults.Count);
            Check.Equal(@"\\.\DISPLAY2|0|Mi Monitor", loaded.Defaults[0].MonitorKey);
            Check.Equal("PB", loaded.Defaults[0].ProfileName);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    /// <summary>Saving schema 5 over a legacy file preserves the legacy content beside it.</summary>
    public static async Task SavingOverLegacyFileCreatesBackupAsync()
    {
        var path = NewTempFilePath(out var directory);
        try
        {
            await File.WriteAllTextAsync(path, Schema4Json);
            var store = new AutomationRuleStore(path);
            var migrated = await store.LoadAsync();
            await store.SaveAsync(migrated);

            var backup = Path.Combine(directory, "automation-rules.v4-backup.json");
            Check.True(File.Exists(backup), "expected a sidecar backup of the legacy rules file");
            Check.Equal(Schema4Json, await File.ReadAllTextAsync(backup));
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
