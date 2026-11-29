namespace MonitorControl.Core.Models;

/// <summary>A stable identifier for a monitor during the current discovery session.</summary>
public readonly record struct MonitorId(string Value)
{
    public override string ToString() => Value;
}

/// <summary>Display identity and connection metadata. It contains no OS handles.</summary>
public sealed record MonitorDescriptor(
    MonitorId Id,
    string Name,
    string? Manufacturer = null,
    string? Model = null,
    string? SerialNumber = null,
    string? ConnectionDescription = null)
{
    public override string ToString() => Name;
}

/// <summary>
/// Where one active display currently sits on the desktop, in physical pixels. The platform layer
/// reports it so the shared numbering and the identify overlay never have to call OS APIs.
/// </summary>
/// <param name="Id">Identity of the discovered monitor; matches <see cref="MonitorDescriptor.Id"/>.</param>
/// <param name="DisplayName">GDI display name, for example <c>\\.\DISPLAY1</c>.</param>
/// <param name="PhysicalIndex">DXVA2 physical monitor index inside that GDI display.</param>
/// <param name="Left">Desktop origin of the display area.</param>
/// <param name="Top">Desktop origin of the display area.</param>
/// <param name="Width">Display area width; 0 when the platform could not report a desktop area.</param>
/// <param name="Height">Display area height; 0 when the platform could not report a desktop area.</param>
public readonly record struct MonitorPlacement(
    MonitorId Id,
    string DisplayName,
    int PhysicalIndex,
    int Left,
    int Top,
    int Width,
    int Height);

/// <summary>
/// A discovered monitor together with its transient identification number. Numbers are derived from
/// the current desktop layout only and are never persisted.
/// </summary>
public readonly record struct NumberedMonitor(
    MonitorId Id,
    int Number,
    string DisplayName,
    int PhysicalIndex,
    int Left,
    int Top,
    int Width,
    int Height);

public enum VcpFeatureKind
{
    Continuous,
    NonContinuous,
    ReadOnly,
    Unknown
}

/// <summary>Whether the monitor declared a VCP code or it was found by an explicit probe.</summary>
public enum VcpCapabilityDiscovery
{
    Advertised,
    ProbeOnly
}

/// <summary>
/// One VCP feature advertised or discovered on a monitor. Availability distinguishes
/// known unsupported from temporarily unavailable or not yet determined; Discovery
/// independently distinguishes advertised from probed.
/// </summary>
public sealed record VcpFeature(
    byte Code,
    string? Name,
    VcpFeatureKind Kind,
    uint? MaximumValue = null,
    IReadOnlyDictionary<uint, string>? EnumeratedValues = null,
    VcpCapabilityDiscovery Discovery = VcpCapabilityDiscovery.Advertised,
    CapabilityAvailability Availability = CapabilityAvailability.Unknown);

/// <summary>Current and maximum values returned by a VCP read.</summary>
public readonly record struct VcpValue(byte Code, uint Current, uint? Maximum = null);

/// <summary>Capabilities discovered for a specific monitor.</summary>
public sealed record MonitorCapabilities(
    IReadOnlyList<VcpFeature> VcpFeatures,
    string? RawCapabilities = null,
    string? VcpVersion = null,
    IReadOnlyList<string>? Limitations = null);
