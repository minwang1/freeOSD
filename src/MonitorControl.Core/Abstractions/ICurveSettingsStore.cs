using System.Threading;
using System.Threading.Tasks;
using MonitorControl.Core.Models;

namespace MonitorControl.Core.Abstractions;

/// <summary>
/// Persistence boundary for per-monitor daily curves. Implementations store one versioned document
/// per monitor identity in the per-user data area.
///
/// The store must never throw for a missing, unreadable, or unsupported-schema file. It reports
/// three distinct outcomes instead of a single nullable value, because "no saved curve yet" and
/// "there is a saved curve but I cannot use it" demand opposite handling: the first lets the caller
/// create and save a default curve, the second forbids overwriting the file, since a default curve
/// would destroy the only copy of the user's anchors.
/// </summary>
public interface ICurveSettingsStore
{
    /// <summary>
    /// Reads the saved curve for a monitor. Returns <see cref="CurveLoadStatus.Missing"/> when no
    /// file exists, <see cref="CurveLoadStatus.Loaded"/> with the document, or
    /// <see cref="CurveLoadStatus.Failed"/> with a technical reason when a file exists but cannot
    /// be trusted (unreadable, empty, malformed, unknown schema, or another monitor's identity).
    /// </summary>
    ValueTask<CurveLoadResult> LoadAsync(MonitorId monitorId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically replaces the saved curve for a monitor. Returns
    /// <see cref="CurveSaveOutcome.BlockedByUnreadableDocument"/> without touching the file when an
    /// existing document could not be read; every other non-success is reported as
    /// <see cref="CurveSaveOutcome.Failed"/>.
    /// </summary>
    ValueTask<CurveSaveResult> SaveAsync(MonitorCurveSettings settings, CancellationToken cancellationToken = default);

    /// <summary>
    /// Recovery path for a document the store cannot use: copies the existing file to a sidecar
    /// first, then writes <paramref name="settings"/> in its place. The copy is required —
    /// when it cannot be written the original is left untouched and the result is
    /// <see cref="CurveSaveOutcome.Failed"/>, because deleting the user's only copy of its anchors is
    /// worse than staying stuck.
    ///
    /// Only a document the store reported with <see cref="CurveLoadResult.CanRebuild"/> may be
    /// replaced. A document written by a newer build, or one belonging to another monitor, is
    /// intact; replacing it would delete data that is not this app's to delete, so this method
    /// refuses it with <see cref="CurveSaveOutcome.BlockedByUnreadableDocument"/>.
    ///
    /// This is the only way out of <see cref="CurveSaveOutcome.BlockedByUnreadableDocument"/> from
    /// inside the app, so it is explicit rather than folded into <see cref="SaveAsync"/>.
    /// </summary>
    ValueTask<CurveSaveResult> ReplaceUnusableAsync(MonitorCurveSettings settings, CancellationToken cancellationToken = default);
}