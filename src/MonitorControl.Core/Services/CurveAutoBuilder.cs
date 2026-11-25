using System;
using System.Collections.Generic;
using MonitorControl.Core.Models;

namespace MonitorControl.Core.Services;

/// <summary>
/// Turns a <see cref="CurveAutoSettings"/> recipe plus one <see cref="SolarDay"/> into ordinary
/// curve anchors, so the generated curve is persisted, evaluated, quantized and scheduled exactly
/// like a hand-drawn one.
///
/// Both curve kinds run through the same anchor schedule: the only difference is how a day value and
/// a night value are produced (<see cref="CurveControlKind.Brightness"/> maps percentages onto the
/// monitor's range, <see cref="CurveControlKind.ColorTemperature"/> resolves Kelvin to a supported
/// code). Neither kind repeats timezone conversion or solar math — the anchor times always come from
/// the one <see cref="SolarDay"/> that <see cref="SolarCalculator"/> produced, and that day's sunrise,
/// sunset and solar noon are themselves crossings of the same per-minute <see cref="SolarState"/>
/// samples the curves see.
///
/// Anchor times are minutes on the local wall clock of the day, i.e. the same domain
/// <see cref="CurveEvaluator"/> samples. Events outside [0, 1440) are *folded* onto that domain
/// rather than clamped: a sunrise on the previous local day lands just before midnight and a sunset on
/// the next local day lands just after it. Clamping would pin such a curve to the wrong end of the day
/// and dropping the anchor would flatten it.
/// </summary>
public static class CurveAutoBuilder
{
    /// <summary>Shortest allowed gap between two generated anchors, in minutes.</summary>
    public const int MinAnchorSpacingMinutes = 5;

    /// <summary>Shortest allowed dawn/dusk blend, in minutes; a zero blend would be an instant jump.</summary>
    public const int MinBlendMinutes = 5;

    /// <summary>Longest allowed dawn/dusk blend, in minutes.</summary>
    public const int MaxBlendMinutes = 240;

    /// <summary>Builds the anchors for one curve kind.</summary>
    /// <param name="recipe">Brightness percentages, color temperatures and blend widths.</param>
    /// <param name="kind">Which channel the anchors are for.</param>
    /// <param name="range">The monitor's reported range; decides the device units and whether the channel exists.</param>
    /// <param name="solar">Sunrise/sunset for the location and date.</param>
    /// <param name="kelvinResolver">
    /// Maps a color temperature in Kelvin to the code the monitor reports. Required for color
    /// temperature: without it there is no safe way to name a code, so nothing is generated.
    /// </param>
    public static CurveAutoBuildResult Build(
        CurveAutoSettings recipe,
        CurveControlKind kind,
        CurveDeviceRange range,
        SolarDay solar,
        Func<double, uint>? kelvinResolver = null)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        ArgumentNullException.ThrowIfNull(range);
        ArgumentNullException.ThrowIfNull(solar);

        if (!range.IsSupported)
        {
            return new CurveAutoBuildResult(
                Array.Empty<CurvePoint>(),
                kind == CurveControlKind.ColorTemperature
                    ? CurveAutoBuildWarning.ColorTemperatureUnavailable
                    : CurveAutoBuildWarning.Unsupported);
        }

        if (kind == CurveControlKind.ColorTemperature && kelvinResolver is null)
        {
            return new CurveAutoBuildResult(
                Array.Empty<CurvePoint>(),
                CurveAutoBuildWarning.ColorTemperatureUnavailable);
        }

        double dayValue;
        double nightValue;
        try
        {
            dayValue = kind == CurveControlKind.ColorTemperature
                ? ResolveKelvin(recipe.DayColorTemperatureKelvin, kelvinResolver)
                : BrightnessValue(recipe.DayBrightnessPercent, range);
            nightValue = kind == CurveControlKind.ColorTemperature
                ? ResolveKelvin(recipe.NightColorTemperatureKelvin, kelvinResolver)
                : BrightnessValue(recipe.NightBrightnessPercent, range);
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException or OverflowException)
        {
            // The two channels fail for unrelated reasons, and the UI shows this warning verbatim as a
            // diagnosis: reporting "color temperature unavailable" for a brightness recipe would send the
            // user to inspect color-temperature support instead of the value that actually failed. Only
            // the color-temperature path can fail because Kelvin cannot be named; anything that goes
            // wrong on the brightness path means this channel cannot produce anchors here, which is what
            // Unsupported already means for the unsupported-range case above.
            return new CurveAutoBuildResult(
                Array.Empty<CurvePoint>(),
                kind == CurveControlKind.ColorTemperature
                    ? CurveAutoBuildWarning.ColorTemperatureUnavailable
                    : CurveAutoBuildWarning.Unsupported);
        }

        var points = BuildAnchors(recipe, range, solar, dayValue, nightValue);
        return new CurveAutoBuildResult(points, CurveAutoBuildWarning.None);
    }

    private static double BrightnessValue(double percent, CurveDeviceRange range)
    {
        var constrained = Math.Clamp(double.IsFinite(percent) ? percent : 0, 0, 100);
        var minimum = Math.Max(0, range.Minimum);
        var maximum = Math.Max(minimum, range.Maximum);
        // The value is stored in device units; quantization and rounding happen on write, exactly
        // like a dragged anchor.
        return minimum + (constrained / 100.0) * (maximum - minimum);
    }

    private static uint ResolveKelvin(double kelvin, Func<double, uint>? resolver)
    {
        if (resolver is null) throw new InvalidOperationException("A Kelvin resolver is required for color temperature.");
        if (!double.IsFinite(kelvin) || kelvin <= 0)
            throw new ArgumentOutOfRangeException(nameof(kelvin), kelvin, "Color temperature must be a positive Kelvin value.");
        return resolver(kelvin);
    }

    private static List<CurvePoint> BuildAnchors(
        CurveAutoSettings recipe,
        CurveDeviceRange range,
        SolarDay solar,
        double dayValue,
        double nightValue)
    {
        var anchors = new List<CurvePoint>(4);

        // The state and the samples decide first; the event list only refines where the ramps sit.
        if (solar.State == SolarDayState.PolarDay)
        {
            // The sun never sets: keep the daytime value all day instead of inventing a sunrise.
            return ConstantProfile(dayValue);
        }

        if (solar.State == SolarDayState.PolarNight)
        {
            // The sun never rises on this date: stay at the night value rather than guessing.
            return ConstantProfile(nightValue);
        }

        if (solar.SunriseMinutes is not { } sunrise || solar.SunsetMinutes is not { } sunset)
        {
            // No sunrise/sunset on this date: stay at the night value rather than guessing.
            return ConstantProfile(nightValue);
        }

        // SolarState, not the event list, is authoritative about whether there is daylight at all: a
        // location whose sun never clears the horizon keeps the night value even if a horizon crossing
        // was reported for a neighbouring local day.
        if (!solar.SampleAt(solar.SolarNoonMinutes).IsAboveHorizon)
        {
            return ConstantProfile(nightValue);
        }

        // Fold the two horizon events onto the daily curve domain. The daylight interval runs from the
        // morning event to the *next* evening event, so a day whose events straddle local midnight
        // keeps its true length (which can be longer than the following night) instead of collapsing
        // to a negative span that used to degenerate into a constant curve.
        var morningEvent = CurveEvaluator.NormalizeTime(sunrise);
        var eveningEvent = CurveEvaluator.NormalizeTime(sunset);
        if (eveningEvent <= morningEvent)
        {
            eveningEvent += CurveEvaluator.MinutesPerDay;
        }

        var daylight = eveningEvent - morningEvent;
        if (daylight <= 0)
        {
            return ConstantProfile(nightValue);
        }

        var morningBlend = Math.Clamp(recipe.MorningBlendMinutes, MinBlendMinutes, MaxBlendMinutes);
        var eveningBlend = Math.Clamp(recipe.EveningBlendMinutes, MinBlendMinutes, MaxBlendMinutes);

        var morningStart = morningEvent - morningBlend;
        var morningEnd = morningEvent + morningBlend;
        var eveningStart = eveningEvent - eveningBlend;
        var eveningEnd = eveningEvent + eveningBlend;

        if (eveningStart <= morningEnd)
        {
            // The day is shorter than the two blends, so the ramps would overlap and the curve would
            // have no daylight plateau. Keep the bump centred on the sampled solar noon and let
            // AddAnchor fold the shoulders, so nothing is clamped and no anchor is dropped.
            var peak = solar.SolarNoonMinutes;
            var halfWidth = Math.Max(MinAnchorSpacingMinutes * 2.0, daylight / 2.0);

            AddAnchor(anchors, peak - halfWidth, nightValue);
            AddAnchor(anchors, peak, dayValue);
            AddAnchor(anchors, peak + halfWidth, nightValue);
            return anchors;
        }

        AddAnchor(anchors, morningStart, nightValue);
        AddAnchor(anchors, morningEnd, dayValue);
        AddAnchor(anchors, eveningStart, dayValue);
        AddAnchor(anchors, eveningEnd, nightValue);
        return anchors;
    }

    /// <summary>A flat profile: two equal anchors, so the curve still looks editable in the chart.</summary>
    private static List<CurvePoint> ConstantProfile(double value)
    {
        var points = new List<CurvePoint>(2)
        {
            new(0, value),
            new(CurveEvaluator.MinutesPerDay / 2.0, value)
        };
        return points;
    }

    /// <summary>
    /// Appends one anchor on the local wall-clock minute of the day.
    ///
    /// The minute is normalized into [0, 1440) instead of being clamped: the curve is periodic and
    /// the scheduler samples it against the local wall clock, so an event that belongs to the previous
    /// or the next local day keeps its position relative to midnight. The list stays sorted, and an
    /// anchor that folds onto a minute already in use replaces it — that is the merge policy for two
    /// events that coincide once both are expressed on the daily domain.
    /// </summary>
    private static void AddAnchor(List<CurvePoint> anchors, double timeMinutes, double value)
    {
        if (!double.IsFinite(timeMinutes) || !double.IsFinite(value)) return;

        var time = CurveEvaluator.NormalizeTime(timeMinutes);
        var existing = anchors.FindIndex(anchor => Math.Abs(anchor.TimeMinutes - time) <= CurveEvaluator.TimeEpsilon);
        if (existing >= 0)
        {
            anchors[existing] = new CurvePoint(time, value);
            return;
        }

        var insertAt = anchors.FindIndex(anchor => anchor.TimeMinutes > time);
        if (insertAt < 0)
        {
            anchors.Add(new CurvePoint(time, value));
            return;
        }

        anchors.Insert(insertAt, new CurvePoint(time, value));
    }
}