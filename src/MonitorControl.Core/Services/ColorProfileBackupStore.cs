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

    public async Task<Dictionary<string, ColorProfileBackup>> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_backupPath)) return new Dictionary<string, ColorProfileBackup>(StringComparer.OrdinalIgnoreCase);
        try
        {
            await using var stream = File.OpenRead(_backupPath);
            var loaded = await JsonSerializer.DeserializeAsync<Dictionary<string, ColorProfileBackup>>(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            // Deserialization produces a case-sensitive dictionary; identities compare
            // case-insensitively everywhere else, so rebuild with the same comparer.
            return loaded is null
                ? new Dictionary<string, ColorProfileBackup>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, ColorProfileBackup>(loaded, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            // A damaged backup file must never block the page; worst case there is no restore point.
            return new Dictionary<string, ColorProfileBackup>(StringComparer.OrdinalIgnoreCase);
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
