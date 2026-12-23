using MonitorControl.Core.Models;

namespace MonitorControl.Core.Abstractions;

/// <summary>
/// Per-display ICC/profile operations. Every method takes the full
/// <see cref="DisplayColorTarget"/> (stable monitor identity + GDI display name): the
/// identity scopes backups, generated files and provenance checks, so a file saved for one
/// monitor is never read back as another monitor's. Implementations must refuse identity
/// mismatches instead of silently routing by display name alone.
/// </summary>
public interface IDisplayColorProfileService
{
    bool IsSupported { get; }
    Task<IReadOnlyList<DisplayColorProfile>> GetProfilesAsync(DisplayColorTarget target, CancellationToken cancellationToken = default);
    Task<string?> GetActiveProfilePathAsync(DisplayColorTarget target, CancellationToken cancellationToken = default);
    Task<DisplayColorPipelineCapabilities> GetPipelineCapabilitiesAsync(DisplayColorTarget target, CancellationToken cancellationToken = default);
    Task<string> ImportProfileAsync(DisplayColorTarget target, string sourcePath, CancellationToken cancellationToken = default);
    /// <summary>Every installed/local profile that could serve as an RGB-derivation base for this
    /// display (writer-acceptable and not another monitor's generated file), for the manual
    /// base picker. Unlike <see cref="GetProfilesAsync"/> this also enumerates the system
    /// color directory, because a stock profile there is a legitimate derivation base.</summary>
    Task<IReadOnlyList<DisplayColorProfile>> GetBaseProfileCandidatesAsync(DisplayColorTarget target, CancellationToken cancellationToken = default);
    /// <summary><paramref name="baseProfilePath"/> is the user-picked derivation base (base
    /// picker); there is no automatic base selection, so a blank path is refused.</summary>
    Task<string> GetDefaultRgbProfileFileNameAsync(DisplayColorTarget target, RgbGainAdjustment gains, string baseProfilePath, CancellationToken cancellationToken = default);
    Task PreviewRgbAdjustmentAsync(DisplayColorTarget target, RgbGainAdjustment gains, CancellationToken cancellationToken = default);
    Task RestoreRgbPreviewAsync(DisplayColorTarget target, CancellationToken cancellationToken = default);
    /// <summary><paramref name="baseProfilePath"/> is the user-picked derivation base (base
    /// picker); there is no automatic base selection, so a blank path is refused.</summary>
    Task<string> ApplyRgbAdjustmentAsync(DisplayColorTarget target, RgbGainAdjustment gains, string? profileFileName, string baseProfilePath, CancellationToken cancellationToken = default);
    Task DeleteGeneratedRgbProfileAsync(DisplayColorTarget target, string profilePath, CancellationToken cancellationToken = default);
    Task ApplyProfileAsync(DisplayColorTarget target, string profilePath, CancellationToken cancellationToken = default);
}
