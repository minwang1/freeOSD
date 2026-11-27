using System;
using System.Collections.Generic;
using System.Linq;
using MonitorControl.Core.Models;

namespace MonitorControl.Core.Services;

/// <summary>
/// Maps monitor-reported VCP capabilities to the writable range a curve may use. Only values
/// the monitor actually reports are used: brightness is bounded by the reported maximum (DDC/CI
/// has no minimum, so the protocol floor 0 applies) and color temperature is restricted to the
/// discrete options in the capability string. A feature that is absent, unreadable, or reported
/// as unsupported yields <see cref="CurveDeviceRange.IsSupported"/> = false instead of a guessed range.
///
/// When the capability query itself failed (for example a transient DDC/CI error that returns no
/// feature list at all), the result is marked <see cref="CurveDeviceRange.HasCapabilityData"/> =
/// false. That is "unknown", not "unsupported": the UI must keep showing any persisted anchors
/// and must not present the channel as permanently unavailable.
/// </summary>
public static class CurveCapabilityMapper
{
    public const byte BrightnessVcpCode = 0x10;
    public const byte ContrastVcpCode = 0x12;
    public const byte ColorTemperatureVcpCode = 0x14;

    private const string CapabilityUnreadableReason =
        "The display's DDC/CI capability list could not be read, so this curve has no known writable range.";

    public static CurveDeviceRange Brightness(MonitorCapabilities capabilities, uint? currentValue, uint? reportedMaximum)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        var hasCapabilityData = HasReadableFeatureList(capabilities);
        var feature = FindWritableFeature(capabilities, BrightnessVcpCode);
        if (feature is null)
        {
            return new CurveDeviceRange(CurveControlKind.Brightness, false, 0, 0, currentValue ?? 0,
                Array.Empty<uint>(),
                hasCapabilityData
                    ? "The display does not advertise a writable brightness feature (VCP 0x10)."
                    : CapabilityUnreadableReason,
                hasCapabilityData);
        }

        var maximum = reportedMaximum ?? feature.MaximumValue ?? 0;
        if (maximum == 0)
        {
            return new CurveDeviceRange(CurveControlKind.Brightness, false, 0, 0, currentValue ?? 0,
                Array.Empty<uint>(),
                "The display did not report a brightness maximum.",
                hasCapabilityData);
        }

        // DDC/CI brightness has no reported minimum: the protocol defines 0 as the floor.
        return new CurveDeviceRange(CurveControlKind.Brightness, true, 0, maximum, currentValue ?? 0,
            Array.Empty<uint>(), null, true);
    }

    public static CurveDeviceRange Contrast(MonitorCapabilities capabilities, uint? currentValue, uint? reportedMaximum)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        var hasCapabilityData = HasReadableFeatureList(capabilities);
        var feature = FindWritableFeature(capabilities, ContrastVcpCode);
        if (feature is null)
        {
            return new CurveDeviceRange(CurveControlKind.Contrast, false, 0, 0, currentValue ?? 0,
                Array.Empty<uint>(),
                hasCapabilityData
                    ? "The display does not advertise a writable contrast feature (VCP 0x12)."
                    : CapabilityUnreadableReason,
                hasCapabilityData);
        }

        var maximum = reportedMaximum ?? feature.MaximumValue ?? 0;
        if (maximum == 0)
        {
            return new CurveDeviceRange(CurveControlKind.Contrast, false, 0, 0, currentValue ?? 0,
                Array.Empty<uint>(),
                "The display did not report a contrast maximum.",
                hasCapabilityData);
        }

        // DDC/CI contrast has no reported minimum: the protocol defines 0 as the floor.
        return new CurveDeviceRange(CurveControlKind.Contrast, true, 0, maximum, currentValue ?? 0,
            Array.Empty<uint>(), null, true);
    }

    public static CurveDeviceRange ColorTemperature(MonitorCapabilities capabilities, uint? currentValue)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        var hasCapabilityData = HasReadableFeatureList(capabilities);
        var feature = FindWritableFeature(capabilities, ColorTemperatureVcpCode);
        if (feature is null)
        {
            return new CurveDeviceRange(CurveControlKind.ColorTemperature, false, 0, 0, currentValue ?? 0,
                Array.Empty<uint>(),
                hasCapabilityData
                    ? "The display does not advertise a writable color preset feature (VCP 0x14)."
                    : CapabilityUnreadableReason,
                hasCapabilityData);
        }

        var options = (feature.EnumeratedValues ?? new Dictionary<uint, string>())
            .Keys
            .Distinct()
            .OrderBy(static value => value)
            .ToArray();

        if (options.Length == 0)
        {
            return new CurveDeviceRange(CurveControlKind.ColorTemperature, false, 0, 0, currentValue ?? 0,
                Array.Empty<uint>(),
                "The display's color preset feature reports no writable option values.",
                true);
        }

        // Only reported options are legal writes; a current value outside the option list snaps
        // to the closest reported option so the curve starts on a writable position.
        var current = currentValue is { } observed && options.Contains(observed)
            ? observed
            : (uint)CurveEvaluator.NearestOption(options, currentValue ?? options[0]);

        return new CurveDeviceRange(CurveControlKind.ColorTemperature, true,
            options[0], options[^1], current, options, null, true);
    }

    /// <summary>
    /// True when the monitor actually returned a parseable VCP feature list. An empty list means
    /// the capability query failed (or the monitor returned nothing), which callers must treat as
    /// "unknown" rather than as evidence that a channel is unsupported.
    /// </summary>
    private static bool HasReadableFeatureList(MonitorCapabilities capabilities) =>
        capabilities.VcpFeatures.Count > 0;

    private static VcpFeature? FindWritableFeature(MonitorCapabilities capabilities, byte code) =>
        capabilities.VcpFeatures
            .Where(feature => feature.Code == code)
            .Where(feature => feature.Availability != CapabilityAvailability.Unsupported)
            .Where(feature => feature.Discovery == VcpCapabilityDiscovery.Advertised)
            .OrderByDescending(feature => feature.Availability == CapabilityAvailability.Supported)
            .FirstOrDefault();
}