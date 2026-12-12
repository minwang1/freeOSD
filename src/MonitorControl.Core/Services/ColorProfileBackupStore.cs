using System.Text.Json;

namespace MonitorControl.Core.Services;

/// <summary>One monitor's pre-change color state, captured before freeOSD first modifies it.</summary>
public sealed record ColorProfileBackup(int Scope, string OriginalProfilePath, string[] OriginalAssociatedProfiles);

/// <summary>
/// The original-profile backup store (v2): a JSON dictionary keyed by the owning monitor's
/// stable identity (<c>MonitorId.Value</c>), never by GDI display name — a display name is
/// reused by a different panel on the same connector, which must not inherit its predecessor's
/// restore point. The pre-isolation store keyed by display name is intentionally not migrated
/// (development-stage format break, recorded in docs/color-monitor-isolation.md): the v2 file
/// lives beside it and the legacy file is ignored.
/// </summary>
public sealed class ColorProfileBackupStore(string backupPath)
{
    private readonly string _backupPath = backupPath;

    /// <summary>The store path used in production (per-user app data directory).</summary>
    public static ColorProfileBackupStore CreateDefault()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return new ColorProfileBackupStore(
            Path.Combine(localAppData, "MonitorControl", "color-profile-backups.v2.json"));
    }

    public string BackupPath => _backupPath;

    /// <summary>
    /// Loads the store. A missing file is an empty store; a damaged or locked file is an
    /// error (<see cref="InvalidDataException"/>) — callers must not treat it as empty and
    /// then save over it, which would overwrite every other monitor's backup with one entry.
    /// Null/blank entries in hand-damaged JSON are dropped rather than propagated.
    /// </summary>
    public async Task<Dictionary<string, ColorProfileBackup>> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_backupPath)) return new Dictionary<string, ColorProfileBackup>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, ColorProfileBackup>? loaded;
        try
        {
            await using var stream = File.OpenRead(_backupPath);
            loaded = await JsonSerializer.DeserializeAsync<Dictionary<string, ColorProfileBackup>>(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            throw new InvalidDataException($"The color profile backup store could not be read ({_backupPath}); refusing to overwrite it.", ex);
        }
        if (loaded is null) return new Dictionary<string, ColorProfileBackup>(StringComparer.OrdinalIgnoreCase);
        try
        {
            // Deserialization produces a case-sensitive dictionary; identities compare
            // case-insensitively everywhere else, so rebuild with the same comparer.
            // Case-duplicate keys in damaged JSON surface here as ArgumentException.
            var result = new Dictionary<string, ColorProfileBackup>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, value) in loaded)
            {
                if (value is null || string.IsNullOrWhiteSpace(value.OriginalProfilePath)) continue;
                if (!result.TryAdd(key, value))
                    throw new InvalidDataException($"The color profile backup store contains duplicate keys for '{key}' ({_backupPath}); refusing to overwrite it.");
            }
            return result;
        }
        catch (ArgumentException ex)
        {
            throw new InvalidDataException($"The color profile backup store is damaged ({_backupPath}); refusing to overwrite it.", ex);
        }
    }

    public async Task SaveAsync(IReadOnlyDictionary<string, ColorProfileBackup> backups, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_backupPath)!);
        var temporaryPath = _backupPath + ".tmp";
        await using (var stream = File.Create(temporaryPath))
            await JsonSerializer.SerializeAsync(stream, backups, cancellationToken: cancellationToken).ConfigureAwait(false);
        File.Move(temporaryPath, _backupPath, overwrite: true);
    }
}
