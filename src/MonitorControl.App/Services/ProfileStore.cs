using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using MonitorControl.Core.Models;

namespace MonitorControl.App.Services;

/// <summary>Stores versioned monitor profiles in the per-user application data directory.</summary>
public sealed class ProfileStore
{
    public const int CurrentSchemaVersion = 1;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };
    private readonly string _directory;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public ProfileStore(string? directory = null)
    {
        _directory = directory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MonitorControl", "Profiles");
    }

    public async Task<IReadOnlyList<MonitorProfile>> LoadAllAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(_directory);
            var profiles = new List<MonitorProfile>();
            // Root holds legacy flat files; each immediate subdirectory is one monitor
            // identity bucket. Deeper nesting is not profile storage.
            var candidateFiles = Directory.EnumerateFiles(_directory, "*.json", SearchOption.TopDirectoryOnly)
                .Concat(Directory.EnumerateDirectories(_directory)
                    .SelectMany(subdirectory => Directory.EnumerateFiles(subdirectory, "*.json", SearchOption.TopDirectoryOnly)));
            foreach (var path in candidateFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, true);
                var document = await JsonSerializer.DeserializeAsync<ProfileDocument>(stream, JsonOptions, cancellationToken)
                    .ConfigureAwait(false) ?? throw new InvalidDataException($"Profile file '{Path.GetFileName(path)}' is empty.");
                if (document.SchemaVersion != CurrentSchemaVersion)
                    throw new InvalidDataException($"Profile file '{Path.GetFileName(path)}' uses unsupported schema version {document.SchemaVersion}.");
                if (string.IsNullOrWhiteSpace(document.Profile.Name))
                    throw new InvalidDataException($"Profile file '{Path.GetFileName(path)}' has no name.");
                profiles.Add(document.Profile);
            }
            return profiles
                .OrderBy(profile => profile.Name, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(profile => profile.MonitorIdentity, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        finally { _gate.Release(); }
    }

    public async Task SaveAsync(MonitorProfile profile, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (string.IsNullOrWhiteSpace(profile.Name)) throw new ArgumentException("A profile name is required.", nameof(profile));
        var normalized = profile with { SchemaVersion = CurrentSchemaVersion, Name = profile.Name.Trim() };
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var destination = GetProfilePath(normalized);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            var temp = destination + ".tmp";
            await using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, true))
            {
                await JsonSerializer.SerializeAsync(stream,
                    new ProfileDocument(CurrentSchemaVersion, normalized), JsonOptions, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            File.Move(temp, destination, overwrite: true);
            DeleteLegacyFlatCopy(normalized);
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Deletes the profile file for one monitor identity. Same-named profiles on different
    /// monitors live in different subdirectories and are deleted independently; the legacy
    /// flat file is removed only when its stored identity matches.
    /// </summary>
    public async Task<bool> DeleteAsync(string profileName, string? monitorIdentity, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileName);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var normalizedName = profileName.Trim();
            var candidate = new MonitorProfile(CurrentSchemaVersion, normalizedName, default, monitorIdentity,
                new Dictionary<byte, uint>(), new Dictionary<string, IdentifiedControlMetadata>());
            var path = GetProfilePath(candidate);
            if (!File.Exists(path))
            {
                var flatPath = GetLegacyFlatPath(normalizedName);
                path = File.Exists(flatPath) && string.Equals(ReadProfileIdentity(flatPath), monitorIdentity, StringComparison.OrdinalIgnoreCase)
                    ? flatPath
                    : null;
            }
            if (path is null || !File.Exists(path)) return false;
            File.Delete(path);
            return true;
        }
        finally { _gate.Release(); }
    }

    private static string? ReadProfileName(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return JsonSerializer.Deserialize<ProfileDocument>(stream, JsonOptions)?.Profile.Name;
        }
        catch (JsonException) { return null; }
    }

    private static string MakeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        var safe = new string(name.Select(character => invalid.Contains(character) ? '_' : character).ToArray()).Trim('.', ' ');
        return string.IsNullOrWhiteSpace(safe) ? "profile" : safe;
    }

    /// <summary>
    /// Per-monitor storage layout: <c>Profiles/&lt;identity-dir&gt;/&lt;name&gt;.json</c> so the same
    /// profile name can be saved independently on different monitors. Identity-less profiles
    /// (hand-edited files) live in the <c>_unassigned</c> bucket.
    /// </summary>
    private string GetProfilePath(MonitorProfile profile) =>
        Path.Combine(_directory, MakeIdentityDirectory(profile.MonitorIdentity), MakeFileName(profile.Name) + ".json");

    private string GetLegacyFlatPath(string name) => Path.Combine(_directory, MakeFileName(name) + ".json");

    private static string MakeIdentityDirectory(string? monitorIdentity)
    {
        if (string.IsNullOrWhiteSpace(monitorIdentity)) return "_unassigned";
        var safe = new string(monitorIdentity.Select(character =>
            char.IsAsciiLetterOrDigit(character) || character == '-' ? character : '_').ToArray()).Trim('_', '.');
        if (safe.Length == 0) return "_unassigned";
        return safe.Length <= 80 ? safe : safe[..80];
    }

    private static string? ReadProfileIdentity(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return JsonSerializer.Deserialize<ProfileDocument>(stream, JsonOptions)?.Profile.MonitorIdentity;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// After a save into the identity subdirectory, removes the same-name legacy flat file
    /// only when it stored this profile's identity (a flat file belonging to another
    /// monitor's same-named profile must survive).
    /// </summary>
    private void DeleteLegacyFlatCopy(MonitorProfile profile)
    {
        var flatPath = GetLegacyFlatPath(profile.Name);
        if (string.Equals(Path.GetDirectoryName(GetProfilePath(profile)), _directory, StringComparison.OrdinalIgnoreCase)) return;
        if (File.Exists(flatPath) &&
            string.Equals(ReadProfileIdentity(flatPath), profile.MonitorIdentity, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(flatPath);
        }
    }

    /// <summary>
    /// True when two distinct profile names sanitize to the same file (e.g. differ only in
    /// filename-invalid characters). Callers renaming profiles must not delete the old file
    /// in that case — it IS the newly saved file.
    /// </summary>
    internal static bool ShareProfileFile(string firstName, string secondName) =>
        string.Equals(MakeFileName(firstName), MakeFileName(secondName), StringComparison.OrdinalIgnoreCase);

    private sealed record ProfileDocument(int SchemaVersion, MonitorProfile Profile);
}
