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
    Task<string> GetDefaultRgbProfileFileNameAsync(DisplayColorTarget target, RgbGainAdjustment gains, CancellationToken cancellationToken = default);
    Task PreviewRgbAdjustmentAsync(DisplayColorTarget target, RgbGainAdjustment gains, CancellationToken cancellationToken = default);
    Task RestoreRgbPreviewAsync(DisplayColorTarget target, CancellationToken cancellationToken = default);
    Task<string> ApplyRgbAdjustmentAsync(DisplayColorTarget target, RgbGainAdjustment gains, string? profileFileName = null, CancellationToken cancellationToken = default);
    Task DeleteGeneratedRgbProfileAsync(DisplayColorTarget target, string profilePath, CancellationToken cancellationToken = default);
    Task ApplyProfileAsync(DisplayColorTarget target, string profilePath, CancellationToken cancellationToken = default);
    Task RestoreOriginalProfileAsync(DisplayColorTarget target, CancellationToken cancellationToken = default);
    Task<bool> HasOriginalProfileAsync(DisplayColorTarget target, CancellationToken cancellationToken = default);
}
