using System;
using System.Collections.Generic;

namespace MonitorControl.Core.Models;

/// <summary>Device control that a daily curve can drive.</summary>
public enum CurveControlKind
{
    Brightness,
    ColorTemperature
}

/// <summary>
/// One draggable anchor of a daily curve. <see cref="TimeMinutes"/> is a position on the
/// local daily clock measured in minutes from local midnight (0–1440, exclusive of 1440).
/// <see cref="Value"/> is expressed in the device's own writable units (the raw VCP value),
/// never in normalized percentages, so a saved curve stays valid across sessions.
/// </summary>
public readonly record struct CurvePoint(double TimeMinutes, double Value)
{
    public override string ToString() => $"{TimeMinutes:0.#}min={Value:0.#}";
}

/// <summary>
/// Persisted state of one curve. <see cref="BaseValue"/> is the flat value the curve
/// evaluates to while <see cref="Points"/> is empty; it is captured from the device so an
/// unedited curve is a horizontal line at the monitor's current value instead of drifting
/// with whatever value the scheduler last applied.
/// </summary>
public sealed record CurveSettings(bool IsEnabled, double BaseValue, IReadOnlyList<CurvePoint> Points)
{
    public static CurveSettings Create(bool isEnabled, double baseValue) => new(isEnabled, baseValue, Array.Empty<CurvePoint>());
}

/// <summary>
/// Writable capability of one curve control as reported by the monitor. For brightness,
/// <see cref="Minimum"/> is the DDC/CI protocol floor (0) and <see cref="Maximum"/> is the
/// value the monitor reports; for color temperature the control is discrete and only
/// <see cref="DiscreteValues"/> may ever be written.
///
/// <see cref="HasCapabilityData"/> separates "the monitor was asked and does not offer this
/// control" from "the capability query itself failed, so nothing is known". A transient DDC/CI
/// capability read failure must never be reported as a permanently unsupported channel: callers
/// keep the persisted curve visible and editable locally, while writes stay gated by
/// <see cref="IsSupported"/>.
/// </summary>
public sealed record CurveDeviceRange(
    CurveControlKind Kind,
    bool IsSupported,
    double Minimum,
    double Maximum,
    double CurrentValue,
    IReadOnlyList<uint> DiscreteValues,
    string? UnsupportedReason = null,
    bool HasCapabilityData = true)
{
    public bool HasDiscreteValues => DiscreteValues.Count > 0;

    /// <summary>
    /// True when the channel is unavailable and the monitor's capability data could not be read,
    /// so "unsupported" is an unknown rather than a proven fact.
    /// </summary>
    public bool IsCapabilityUnknown => !IsSupported && !HasCapabilityData;
}

/// <summary>Per-monitor persisted curve document. Curves are never shared between monitors.</summary>
public sealed record MonitorCurveSettings(
    string MonitorIdentity,
    CurveSettings Brightness,
    CurveSettings ColorTemperature);

/// <summary>Evaluated output of one curve at one local time.</summary>
public sealed record CurveTarget(
    CurveControlKind Kind,
    bool IsSupported,
    double TimeMinutes,
    double SampledValue,
    uint? WritableValue,
    string? UnsupportedReason = null)
{
    public bool CanWrite => IsSupported && WritableValue.HasValue;
}

/// <summary>Outcome of one scheduled curve write, reported back to the UI.</summary>
public enum CurveScheduleDiagnosticKind
{
    Applied,
    Unchanged,
    Disabled,
    Unsupported,
    Paused,
    Failed
}

/// <summary>Diagnostic reported by the curve scheduler for UI display.</summary>
public sealed record CurveScheduleDiagnostic(
    CurveControlKind Kind,
    CurveScheduleDiagnosticKind Result,
    double TimeMinutes,
    double? Value,
    string? Detail = null);

/// <summary>Result of writing one sampled curve value to a display.</summary>
public sealed record CurveWriteResult
{
    public bool IsApplied { get; }
    public string? Message { get; }

    private CurveWriteResult(bool isApplied, string? message)
    {
        IsApplied = isApplied;
        Message = message;
    }

    public static CurveWriteResult Applied() => new(true, null);
    public static CurveWriteResult Failed(string message) => new(false, message);
}

/// <summary>Snapshot of curve state and device ranges for the background scheduler.</summary>
public sealed record CurveScheduleSnapshot(
    MonitorId MonitorId,
    MonitorCurveSettings Settings,
    CurveDeviceRange BrightnessRange,
    CurveDeviceRange ColorTemperatureRange,
    uint? BrightnessConfirmedValue,
    uint? ColorTemperatureConfirmedValue);