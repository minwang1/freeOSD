using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using MonitorControl.App.Services;
using MonitorControl.Core.Models;

namespace MonitorControl.Core.Tests;

/// <summary>
/// Hardware-independent checks for the profile store (schema 1). Fixtures are profiles saved
/// through a real store in a temporary directory; the round-trip must preserve the slot
/// identity and values, and newer/unknown schema versions must be rejected loudly.
/// </summary>
internal static class ProfileStoreTests
{
    private static string NewTempDir()
    {
        var directory = Path.Combine(Path.GetTempPath(), "freeosd-profile-store-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static MonitorProfile Sample() =>
        new(ProfileStore.CurrentSchemaVersion, "FPS", DateTimeOffset.UnixEpoch, @"\\.\DISPLAY1|0|DELL U2415",
            new Dictionary<byte, uint> { [0x10] = 80 },
            new Dictionary<string, IdentifiedControlMetadata>());

    /// <summary>Saving and reloading preserves the identity and the values, at schema 1.</summary>
    public static async Task RoundTripPreservesIdentityAndValuesAsync()
    {
        var directory = NewTempDir();
        try
        {
            var store = new ProfileStore(directory);
            await store.SaveAsync(Sample());

            var loaded = await store.LoadAllAsync();
            Check.Equal(1, loaded.Count);
            Check.Equal(Sample().MonitorIdentity, loaded[0].MonitorIdentity);
            Check.Equal(80u, loaded[0].VcpValues[0x10]);

            var file = Directory.GetFiles(directory, "*.json", SearchOption.AllDirectories)[0];
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(file));
            Check.Equal(1, document.RootElement.GetProperty("SchemaVersion").GetInt32());
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    /// <summary>Same-named profiles for different monitors coexist in separate files.</summary>
    public static async Task SameNameProfilesCoexistPerMonitorAsync()
    {
        var directory = NewTempDir();
        try
        {
            var store = new ProfileStore(directory);
            var onA = Sample() with { MonitorIdentity = "key-a" };
            var onB = Sample() with { MonitorIdentity = "key-b" };
            await store.SaveAsync(onA);
            await store.SaveAsync(onB);

            var loaded = await store.LoadAllAsync();
            Check.Equal(2, loaded.Count);
            Check.True(loaded.Any(profile => profile.MonitorIdentity == "key-a"));
            Check.True(loaded.Any(profile => profile.MonitorIdentity == "key-b"));

            Check.True(await store.DeleteAsync("FPS", "key-a"));
            var remaining = await store.LoadAllAsync();
            Check.Equal(1, remaining.Count);
            Check.Equal("key-b", remaining[0].MonitorIdentity);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    /// <summary>A legacy flat file for the same identity is folded into the subdir on save.</summary>
    public static async Task LegacyFlatFileIsFoldedOnSaveAsync()
    {
        var directory = NewTempDir();
        try
        {
            var store = new ProfileStore(directory);
            await store.SaveAsync(Sample());
            var saved = Directory.GetFiles(directory, "*.json", SearchOption.AllDirectories)[0];
            var flatPath = Path.Combine(directory, Path.GetFileName(saved));
            File.Move(saved, flatPath);
            Check.Equal(1, (await store.LoadAllAsync()).Count);

            await store.SaveAsync(Sample());
            Check.False(File.Exists(flatPath), "legacy flat copy should be removed after fold-in save");
            Check.Equal(1, (await store.LoadAllAsync()).Count);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    /// <summary>A schema 2 file (from an unreleased dev build) is rejected, locking the revert.</summary>
    public static async Task Schema2IsRejectedAsync()
    {
        var directory = NewTempDir();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "Future.json"), """
                {"SchemaVersion":2,"Profile":{"SchemaVersion":2,"Name":"Future","CreatedAt":"2026-01-01T00:00:00Z","MonitorIdentity":"slotA","VcpValues":{},"IdentifiedControls":{}}}
                """);
            var store = new ProfileStore(directory);

            await Check.ThrowsAsync<InvalidDataException>(() => store.LoadAllAsync());
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    /// <summary>An unknown schema version is rejected instead of being silently misread.</summary>
    public static async Task UnsupportedSchemaIsRejectedAsync()
    {
        var directory = NewTempDir();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "Future.json"), """
                {"SchemaVersion":99,"Profile":{"SchemaVersion":99,"Name":"Future","CreatedAt":"2026-01-01T00:00:00Z","MonitorIdentity":"slotA","VcpValues":{},"IdentifiedControls":{}}}
                """);
            var store = new ProfileStore(directory);

            await Check.ThrowsAsync<InvalidDataException>(() => store.LoadAllAsync());
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
