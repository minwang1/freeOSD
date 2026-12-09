using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MonitorControl.Core.Abstractions;
using MonitorControl.Core.Models;

namespace MonitorControl.App.Services;

/// <summary>
/// Persists the inactive-monitor dim preferences as JSON under
/// <c>%LOCALAPPDATA%\MonitorControl\auto-dim-settings.json</c>, next to the window, curve, and
/// identified-control stores.
///
/// Only preferences are stored. Idle timers, per-monitor dim flags, and hardware brightness snapshots
/// are runtime state and are rebuilt on every launch, so a missing or damaged file always degrades to
/// <see cref="AutoDimSettings.Default"/> — a disabled feature, which is the safe answer. The file is
/// written to a temporary path and moved into place so a crash cannot leave a half-written file that
/// would disable the feature on the next start.
///
/// A save that cannot be completed is reported to the caller instead of being swallowed: the move is
/// the commit point, so until it succeeds the previously saved file is still the saved preferences.
/// The temporary file is removed on failure so a retry starts from a clean slate.
/// </summary>
public sealed class AutoDimSettingsStore : IAutoDimSettingsStore
{
    private const int CurrentSchema = 1;

    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public AutoDimSettingsStore(string? path = null)
    {
        _path = path ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MonitorControl",
            "auto-dim-settings.json");
    }

    /// <inheritdoc />
    public async ValueTask<AutoDimSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!File.Exists(_path)) return AutoDimSettings.Default;

                var json = await File.ReadAllTextAsync(_path, cancellationToken).ConfigureAwait(false);
                var stored = JsonSerializer.Deserialize<StoredSettings>(json);
                if (stored is null || stored.Schema != CurrentSchema) return AutoDimSettings.Default;

                var settings = new AutoDimSettings(
                    stored.Enabled,
                    stored.DimBrightnessPercent,
                    TimeSpan.FromSeconds(stored.IdleTimeoutSeconds));

                // A hand-edited file must not be able to drive an out-of-range hardware write.
                settings.Validate();
                return settings;
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // Unreadable, malformed, or partially written file: fall back to shipped defaults.
            return AutoDimSettings.Default;
        }
    }

    /// <inheritdoc />
    public async ValueTask<AutoDimSettingsSaveResult> SaveAsync(
        AutoDimSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Validate();

        var temp = _path + ".tmp";
        try
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var stored = new StoredSettings(
                    CurrentSchema,
                    settings.Enabled,
                    settings.DimBrightnessPercent,
                    settings.IdleTimeout.TotalSeconds);
                var json = JsonSerializer.Serialize(stored);

                var directory = Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

                await File.WriteAllTextAsync(temp, json, cancellationToken).ConfigureAwait(false);

                // The move is the commit point: until it succeeds the old file is still the saved state,
                // so a failure here leaves the previous preferences readable on the next launch.
                File.Move(temp, _path, overwrite: true);
                return AutoDimSettingsSaveResult.Success;
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            TryDeleteTemporaryFile(temp);
            throw;
        }
        catch (Exception exception)
        {
            // The previous file is untouched. Report the failure so the caller cannot claim the new
            // preferences were saved.
            TryDeleteTemporaryFile(temp);
            return AutoDimSettingsSaveResult.Failure(exception.Message);
        }
    }

    /// <summary>Best-effort cleanup of the write-ahead copy; never masks the original failure.</summary>
    private void TryDeleteTemporaryFile(string temp)
    {
        try
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
        catch (Exception)
        {
            // A leftover .tmp is overwritten by the next save and is never read back.
        }
    }

    // Schema stays 1: files written by builds that still had ActiveBrightnessPercent carry one
    // extra field, which System.Text.Json ignores (the feature never shipped enabled, so no
    // migration is needed); new files simply omit it.
    private sealed record StoredSettings(
        int Schema,
        bool Enabled,
        double DimBrightnessPercent,
        double IdleTimeoutSeconds);
}