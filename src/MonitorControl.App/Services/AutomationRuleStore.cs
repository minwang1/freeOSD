using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MonitorControl.Core.Models;

namespace MonitorControl.App.Services;

/// <summary>
/// Stores the foreground-automation rules and defaults in one per-user JSON document.
/// Schema ladder: v1 rules only; v2 adds the global default; v3 adds the enabled flag;
/// v4 is the pre-scoping shape; v5 scopes rules and defaults per monitor by slot id
/// (<c>MonitorId.Value</c>). The v4 global
/// default migrates to the legacy wildcard slot — it used to apply to whichever monitor was
/// selected, so no single owning monitor can be reconstructed for it.
/// </summary>
public sealed class AutomationRuleStore
{
    private const int CurrentSchemaVersion = 5;
    private const string LegacyBackupFileName = "automation-rules.v4-backup.json";
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public AutomationRuleStore(string? path = null) => _path = path ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MonitorControl", "automation-rules.json");

    public async Task<ApplicationAutomationSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_path)) return new ApplicationAutomationSettings([], [], false);
            await using var stream = File.OpenRead(_path);
            var document = await JsonSerializer.DeserializeAsync<RuleDocument>(stream, cancellationToken: cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidDataException("Automation rule file is empty.");
            return document.SchemaVersion switch
            {
                1 => new ApplicationAutomationSettings(document.Rules ?? [], [], false),
                2 => new ApplicationAutomationSettings(document.Rules ?? [], [], false, document.DefaultProfileName),
                3 => new ApplicationAutomationSettings(document.Rules ?? [], [], document.IsEnabled, document.DefaultProfileName),
                4 => new ApplicationAutomationSettings(document.Rules ?? [], [], document.IsEnabled, document.DefaultProfileName),
                CurrentSchemaVersion => new ApplicationAutomationSettings(
                    document.Rules ?? [],
                    document.Defaults ?? [],
                    document.IsEnabled,
                    document.LegacyDefaultProfileName ?? document.DefaultProfileName),
                _ => throw new InvalidDataException($"Unsupported automation rule schema version {document.SchemaVersion}.")
            };
        }
        finally { _gate.Release(); }
    }

    public async Task SaveAsync(ApplicationAutomationSettings settings, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            PreserveLegacyFileBeforeFirstUpgrade();
            var temporaryPath = _path + ".tmp";
            await using (var stream = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, true))
            {
                await JsonSerializer.SerializeAsync(stream,
                    new RuleDocument(CurrentSchemaVersion, settings.Rules, settings.Defaults, settings.LegacyDefaultProfileName, settings.IsEnabled),
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            File.Move(temporaryPath, _path, overwrite: true);
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Schema 5 is a one-way door for older builds (they reject the unknown version), so the
    /// first save that replaces a pre-5 file keeps a sidecar copy of the legacy content next
    /// to it. An existing backup is never overwritten.
    /// </summary>
    private void PreserveLegacyFileBeforeFirstUpgrade()
    {
        if (!File.Exists(_path)) return;
        var backupPath = Path.Combine(Path.GetDirectoryName(_path)!, LegacyBackupFileName);
        if (File.Exists(backupPath)) return;

        try
        {
            using var stream = File.OpenRead(_path);
            using var document = JsonDocument.Parse(stream);
            if (document.RootElement.TryGetProperty("SchemaVersion", out var version) &&
                version.TryGetInt32(out var schemaVersion) &&
                schemaVersion < CurrentSchemaVersion)
            {
                File.Copy(_path, backupPath);
            }
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            // The backup is best-effort: a locked or corrupt legacy file must not block saving.
        }
    }

    private sealed record RuleDocument(
        int SchemaVersion,
        IReadOnlyList<ApplicationProfileRule>? Rules,
        IReadOnlyList<MonitorProfileDefault>? Defaults = null,
        string? LegacyDefaultProfileName = null,
        bool IsEnabled = false,
        string? DefaultProfileName = null);
}
