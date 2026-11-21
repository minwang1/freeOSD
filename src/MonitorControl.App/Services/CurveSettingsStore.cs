using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MonitorControl.App.Diagnostics;
using MonitorControl.Core.Abstractions;
using MonitorControl.Core.Models;

namespace MonitorControl.App.Services;

/// <summary>
/// Stores one versioned curve document per monitor in the per-user application data area
/// (<c>%LOCALAPPDATA%\MonitorControl\Curves</c>). Writes are atomic (temp file + move). A
/// missing, unreadable, empty, or unknown-schema file is reported as "no saved curve" instead
/// of throwing, so a damaged file can never block monitor control; the invalid file is left in
/// place and replaced the next time the curve is saved.
/// </summary>
/// <remarks>
/// The persisted file name is derived from the monitor's <see cref="MonitorId.Value"/> (the
/// display identity reported by the platform backend, e.g. "DisplayName|Index|Description"),
/// hashed for a stable file name; it does not rely on a bare enumeration index alone. Note that
/// <see cref="MonitorId"/> is documented as stable only within the current discovery session and
/// does not guarantee physical-device uniqueness across ports or between same-model displays, so
/// curve persistence is scoped to the current monitor identity and is not a cross-port,
/// cross-device guarantee. No broad change to the existing profiles schema is introduced by this
/// store.
/// </remarks>
public sealed class CurveSettingsStore : ICurveSettingsStore
{
    public const int CurrentSchemaVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _directory;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public CurveSettingsStore(string? directory = null)
    {
        _directory = directory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MonitorControl", "Curves");
    }

    public async ValueTask<MonitorCurveSettings?> LoadAsync(MonitorId monitorId, CancellationToken cancellationToken = default)
    {
        var path = GetCurvePath(monitorId.Value);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(path)) return null;

            CurveDocument? document;
            try
            {
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, true);
                document = await JsonSerializer
                    .DeserializeAsync<CurveDocument>(stream, JsonOptions, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is JsonException or InvalidDataException or IOException or UnauthorizedAccessException)
            {
                DiagnosticLog.Write("WARN", "curve.settings.load.failed",
                    $"monitor={monitorId.Value}; file={Path.GetFileName(path)}; errorType={exception.GetType().Name}; message={exception.Message}");
                return null;
            }

            if (document is null)
            {
                DiagnosticLog.Write("WARN", "curve.settings.load.failed",
                    $"monitor={monitorId.Value}; file={Path.GetFileName(path)}; reason=empty-document");
                return null;
            }

            if (document.SchemaVersion != CurrentSchemaVersion)
            {
                DiagnosticLog.Write("WARN", "curve.settings.load.unsupported-version",
                    $"monitor={monitorId.Value}; file={Path.GetFileName(path)}; schemaVersion={document.SchemaVersion}; supported={CurrentSchemaVersion}");
                return null;
            }

            if (!string.Equals(document.MonitorIdentity, monitorId.Value, StringComparison.Ordinal))
            {
                DiagnosticLog.Write("WARN", "curve.settings.load.identity-mismatch",
                    $"monitor={monitorId.Value}; file={Path.GetFileName(path)}; storedIdentity={document.MonitorIdentity}");
                return null;
            }

            return new MonitorCurveSettings(document.MonitorIdentity, document.Brightness, document.ColorTemperature);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask SaveAsync(MonitorCurveSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var document = new CurveDocument(CurrentSchemaVersion, settings.MonitorIdentity, settings.Brightness, settings.ColorTemperature);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(_directory);
            var destination = GetCurvePath(settings.MonitorIdentity);
            var temporaryPath = destination + ".tmp";
            await using (var stream = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, true))
            {
                await JsonSerializer
                    .SerializeAsync(stream, document, JsonOptions, cancellationToken)
                    .ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            File.Move(temporaryPath, destination, overwrite: true);
        }
        finally
        {
            _gate.Release();
        }
    }

    private string GetCurvePath(string monitorIdentity) => Path.Combine(_directory, MakeFileName(monitorIdentity));

    private static string MakeFileName(string monitorIdentity)
    {
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        var safe = new string((monitorIdentity ?? string.Empty)
            .Select(character => invalid.Contains(character) ? '_' : character)
            .ToArray()).Trim('.', ' ');
        if (safe.Length > 60) safe = safe[..60];
        if (string.IsNullOrWhiteSpace(safe)) safe = "monitor";
        return $"curve-{safe}-{StableHash(monitorIdentity ?? string.Empty):X8}.json";
    }

    /// <summary>FNV-1a, stable across processes so a monitor keeps one file between launches.</summary>
    private static uint StableHash(string value)
    {
        unchecked
        {
            const uint offsetBasis = 2166136261;
            const uint prime = 16777619;
            var hash = offsetBasis;
            foreach (var character in value)
            {
                hash ^= character;
                hash *= prime;
            }

            return hash;
        }
    }

    private sealed record CurveDocument(
        int SchemaVersion,
        string MonitorIdentity,
        CurveSettings Brightness,
        CurveSettings ColorTemperature);
}