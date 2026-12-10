using System.Text.Json.Serialization;

namespace MonitorControl.Core.Models;

/// <summary>Presentation metadata for a validated mapping; it never stores an applied value.</summary>
public sealed record IdentifiedControlMetadata(
    string ControlId,
    string DisplayName,
    byte VcpCode,
    IReadOnlyDictionary<uint, string>? ValueLabels = null);

/// <summary>
/// Portable profile DTO. VcpValues is the only canonical source of values written to
/// VCP codes. IdentifiedControls contains labels and mappings only, never duplicate
/// effective values. Null optional platform values mean that the profile does not
/// request that setting; they are not equivalent to HDR off or an unspecified rate.
/// Legacy Python profile JSON (name-keyed records containing monitor, values with
/// hexadecimal code keys, and optional windows_settings) must be normalized by an
/// adapter/migration layer before constructing this model.
/// </summary>
public sealed record MonitorProfile(
    int SchemaVersion,
    string Name,
    DateTimeOffset CreatedAt,
    string? MonitorIdentity,
    IReadOnlyDictionary<byte, uint> VcpValues,
    IReadOnlyDictionary<string, IdentifiedControlMetadata> IdentifiedControls,
    int? RefreshRateHz = null,
    bool? HdrEnabled = null,
    RgbGainAdjustment? RgbGainAdjustment = null,
    string? ColorProfilePath = null,
    DisplayModePreference? DisplayMode = null,
    bool ApplyDisplayModeAutomatically = false,
    IReadOnlyList<byte>? DisabledVcpCodes = null,
    bool RgbEnabled = true,
    bool ColorProfileEnabled = true,
    bool HdrApplyEnabled = true)
{
    [JsonIgnore]
    public int SettingCount => VcpValues.Count + (HdrEnabled is null ? 0 : 1) + (RgbGainAdjustment is null ? 0 : 1) + (ColorProfilePath is null ? 0 : 1) + (DisplayMode is null ? 0 : 1);
}

/// <summary>
/// Portable display-mode preference captured from the active mode. Platform-specific
/// mode identifiers are resolved again from the target monitor's current capabilities.
/// </summary>
public sealed record DisplayModePreference(
    int Width,
    int Height,
    uint BitsPerPixel,
    uint RefreshRateNumerator,
    uint RefreshRateDenominator,
    int ScanLineOrdering,
    int Orientation);

/// <summary>Capture-time omissions are diagnostics and are not persisted as profile data.</summary>
public sealed record ProfileCaptureResult(
    MonitorProfile Profile,
    IReadOnlyList<OperationIssue> OmittedValues);

/// <summary>
/// A Windows foreground executable to portable monitor profile binding.
/// <paramref name="MonitorKey"/> scopes the rule to one monitor by its slot id
/// (<see cref="MonitorId.Value"/>); null means the rule resolves through the named
/// profile's owning monitor (the pre-scoping shape).
/// </summary>
public sealed record ApplicationProfileRule(string ExecutablePath, string ProfileName, bool IsEnabled = true, string? MonitorKey = null);

public sealed record InstalledApplication(string DisplayName, string ExecutablePath);

/// <summary>The fallback profile for one monitor, keyed by that monitor's slot id.</summary>
public sealed record MonitorProfileDefault(string MonitorKey, string ProfileName);

/// <summary>
/// Foreground automation settings. <paramref name="LegacyDefaultProfileName"/> is the migrated
/// pre-scoping global default: it resolves only on the monitor its profile belongs to.
/// </summary>
public sealed record ApplicationAutomationSettings(
    IReadOnlyList<ApplicationProfileRule> Rules,
    IReadOnlyList<MonitorProfileDefault> Defaults,
    bool IsEnabled = false,
    string? LegacyDefaultProfileName = null);
