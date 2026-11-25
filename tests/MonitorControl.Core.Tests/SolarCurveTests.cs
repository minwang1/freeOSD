using System;
using System.Collections.Generic;
using System.Globalization;
using MonitorControl.Core.Models;
using MonitorControl.Core.Services;

namespace MonitorControl.Core.Tests;

/// <summary>
/// Hardware-independent checks for the solar day model and the automatic curve builder.
///
/// Two kinds of assertion live here on purpose. Where a number comes from an ephemeris (solar noon,
/// sunrise, sunset) the check pins a band a NOAA solar position calculation lands in, because the
/// curve domain is the local wall clock to the minute and a to-the-minute expectation would test
/// rounding instead of behaviour. Everywhere else the check is structural - in range, strictly
/// increasing, not collapsed, zone sensitive - which is what the chart and the scheduler rely on.
/// </summary>
internal static class SolarCurveTests
{
    private const double Tolerance = 1e-6;

    private static readonly DateOnly Date = new(2026, 3, 20);

    // ---------------------------------------------------------------- helpers

    private static TimeZoneInfo Zone(string id) => TimeZoneInfo.FindSystemTimeZoneById(id);

    private static SolarDay Compute(DateOnly date, double latitude, double longitude, string zoneId)
        => SolarCalculator.Compute(date, latitude, longitude, Zone(zoneId));

    private static IReadOnlyList<CurvePoint> BuildBrightness(CurveAutoSettings recipe, SolarDay solar, CurveDeviceRange? range = null)
        => CurveAutoBuilder.Build(recipe, CurveControlKind.Brightness, range ?? BrightnessRange(), solar).Points;

    /// <summary>A trivial 1:1 kelvin-to-device-code resolver; the builder only needs it to be deterministic.</summary>
    private static uint KelvinCode(double kelvin) => (uint)Math.Round(kelvin / 100.0) * 100u;

    private static CurveDeviceRange BrightnessRange()
        => new(CurveControlKind.Brightness, true, 0.0, 100.0, 100.0, Array.Empty<uint>());

    private static CurveDeviceRange TemperatureRange()
        => new(
            CurveControlKind.ColorTemperature,
            true,
            5000.0,
            6500.0,
            6500.0,
            new uint[] { 5000u, 5500u, 6000u, 6500u });

    private static IReadOnlyList<CurvePoint> BuildTemperature(CurveAutoSettings recipe, SolarDay solar)
        => CurveAutoBuilder.Build(
            recipe,
            CurveControlKind.ColorTemperature,
            TemperatureRange(),
            solar,
            KelvinCode).Points;

    private static void CheckInDayDomain(IReadOnlyList<CurvePoint> points)
    {
        for (var index = 0; index < points.Count; index++)
        {
            var time = points[index].TimeMinutes;
            if (time < 0.0 || time >= CurveEvaluator.MinutesPerDay)
                throw new InvalidOperationException(
                    $"Anchor {index} sits at {time.ToString(CultureInfo.InvariantCulture)} outside [0, 1440).");

            if (index > 0 && time <= points[index - 1].TimeMinutes)
                throw new InvalidOperationException(
                    $"Anchor {index} at {time.ToString(CultureInfo.InvariantCulture)} does not follow " +
                    $"{points[index - 1].TimeMinutes.ToString(CultureInfo.InvariantCulture)}.");
        }
    }

    private static void CheckNotCollapsed(IReadOnlyList<CurvePoint> points)
    {
        if (points.Count < 3)
            throw new InvalidOperationException($"Expected at least 3 anchors, got {points.Count}.");

        var minimum = double.MaxValue;
        var maximum = double.MinValue;
        foreach (var point in points)
        {
            minimum = Math.Min(minimum, point.Value);
            maximum = Math.Max(maximum, point.Value);
        }

        if (maximum - minimum < 1.0)
            throw new InvalidOperationException($"Curve is flat at {minimum.ToString(CultureInfo.InvariantCulture)}.");
    }

    // ---------------------------------------------------------------- solar day

    /// <summary>
    /// A correctly configured location: solar noon sits near 12:00 local, the events straddle it
    /// symmetrically, and midnight is genuinely before dawn.
    /// </summary>
    public static void BeijingEventsMatchTheLocalWallClock()
    {
        var solar = Compute(Date, 39.9042, 116.4074, "Asia/Shanghai");

        Check.Equal(SolarDayState.Normal, solar.State);
        Check.Equal(1440, solar.Samples.Count);

        // 116.4E on a UTC+8 clock is 3.6 degrees west of the zone meridian, which is 14 minutes;
        // the equation of time for late March adds about 8 more, so noon lands at 12:23 local.
        Check.True(
            Math.Abs(solar.SolarNoonMinutes - 720.0) < 60.0,
            $"Solar noon {solar.SolarNoonMinutes.ToString(CultureInfo.InvariantCulture)} is not near 12:00.");

        Check.InRange(solar.SunriseMinutes!.Value, 340.0, 400.0);
        Check.InRange(solar.SunsetMinutes!.Value, 1060.0, 1130.0);
        Check.True(
            solar.SunsetMinutes > solar.SunriseMinutes,
            "Sunset must follow sunrise within the same local day.");
        // DayLengthHours is the real length of the local day (24 here); the daylight duration
        // between the events is what has to come out at about twelve hours.
        Check.Equal(24.0, solar.DayLengthHours, Tolerance);
        Check.InRange(solar.DaylightMinutes!.Value, 715.0, 735.0);

        Check.True(solar.SampleAt(0.0).SolarAltitudeDegrees < 0.0, "The sun is down at local midnight in March.");
        Check.True(solar.SampleAt(solar.SolarNoonMinutes).IsAboveHorizon, "The sun is up at solar noon.");
    }

    /// <summary>New York in June: the answer depends on the zone's daylight-saving offset, not on the longitude alone.</summary>
    public static void NewYorkNoonFollowsEasternDaylightTime()
    {
        var solar = Compute(new DateOnly(2026, 6, 21), 40.7128, -74.0060, "America/New_York");

        Check.Equal(24.0, solar.DayLengthHours, Tolerance);
        // 74W on a UTC-4 clock: solar noon lands at 12:57 local.
        Check.InRange(solar.SolarNoonMinutes, 750.0, 800.0);
        Check.True(
            Math.Abs(solar.SolarNoonMinutes - 720.0) < 90.0,
            $"Solar noon {solar.SolarNoonMinutes.ToString(CultureInfo.InvariantCulture)} ignores the zone offset.");
    }

    /// <summary>London in June and in January: the same longitude must give two different answers.</summary>
    public static void LondonNoonFollowsBritishSummerTime()
    {
        var summer = Compute(new DateOnly(2026, 6, 21), 51.5072, -0.1276, "Europe/London");
        var winter = Compute(new DateOnly(2026, 1, 15), 51.5072, -0.1276, "Europe/London");

        // 4 minutes of clock time per degree of longitude; London sits 15.1 degrees west of the
        // BST meridian (15E), which is an hour, and the equation of time moves it a few minutes more.
        Check.InRange(summer.SolarNoonMinutes, 760.0, 800.0);
        Check.InRange(winter.SolarNoonMinutes, 690.0, 750.0);
        Check.True(
            summer.SolarNoonMinutes - winter.SolarNoonMinutes > 40.0,
            "British Summer Time must move solar noon by about an hour.");
    }

    /// <summary>
    /// A location paired with the wrong zone is a user mistake the app can only diagnose, so the
    /// calculator must still return a full, finite day for the caller to measure and warn about.
    /// </summary>
    public static void InconsistentZoneIsMeasuredNotRejected()
    {
        var correct = Compute(new DateOnly(2026, 6, 21), 39.9042, 116.4074, "Asia/Shanghai");
        var beijingOnNewYork = Compute(new DateOnly(2026, 6, 21), 39.9042, 116.4074, "America/New_York");
        var newYorkOnShanghai = Compute(new DateOnly(2026, 6, 21), 40.7128, -74.0060, "Asia/Shanghai");

        Check.True(
            SolarCalculator.NoonDeviationMinutes(correct) < SolarCalculator.LocationToleranceMinutes,
            "A matching zone must not be reported as inconsistent.");
        Check.True(
            SolarCalculator.NoonDeviationMinutes(beijingOnNewYork) > SolarCalculator.LocationToleranceMinutes,
            "Beijing coordinates on a New York clock must exceed the tolerance.");
        Check.True(
            SolarCalculator.NoonDeviationMinutes(newYorkOnShanghai) > SolarCalculator.LocationToleranceMinutes,
            "New York coordinates on a Shanghai clock must exceed the tolerance.");

        foreach (var solar in new[] { beijingOnNewYork, newYorkOnShanghai })
        {
            Check.Equal(1440, solar.Samples.Count);
            foreach (var sample in solar.Samples)
            {
                if (!double.IsFinite(sample.SolarAltitudeDegrees))
                    throw new InvalidOperationException("A mismatched zone produced a non-finite altitude.");
            }
        }
    }

    /// <summary>The 23-hour spring-forward day: the curve is indexed by wall clock, so no minute is dropped.</summary>
    public static void SpringForwardDayIsTwentyThreeHours()
    {
        var solar = Compute(new DateOnly(2026, 3, 8), 40.7128, -74.0060, "America/New_York");

        Check.Equal(23.0, solar.DayLengthHours, Tolerance);
        Check.Equal(1440, solar.Samples.Count);

        // 02:00-02:59 does not exist on this date, but the curve domain still has a slot for it.
        for (var minute = 0; minute < solar.Samples.Count; minute++)
        {
            var sample = solar.SampleAt(minute);
            if (Math.Abs(sample.LocalMinutes - minute) > Tolerance)
                throw new InvalidOperationException(
                    $"Minute {minute} reports local minute {sample.LocalMinutes.ToString(CultureInfo.InvariantCulture)}.");

            if (!double.IsFinite(sample.SolarAltitudeDegrees))
                throw new InvalidOperationException($"Minute {minute} has a non-finite altitude.");
        }

        // The gap minutes must carry a real offset rather than the offset of the day they sit in.
        // New York is west of Greenwich, so both offsets are negative: -05:00 before, -04:00 after.
        Check.Equal(-5.0, solar.SampleAt(120.0).LocalTime.Offset.TotalHours, Tolerance);
        Check.Equal(-4.0, solar.SampleAt(180.0).LocalTime.Offset.TotalHours, Tolerance);
        Check.True(solar.SampleAt(1439.0).UtcTime < solar.DayEndUtc, "The last minute must precede the day end.");
        Check.True(solar.SampleAt(0.0).UtcTime >= solar.DayStartUtc, "The first minute must not precede the day start.");
    }

    /// <summary>The 25-hour fall-back day: the repeated hour is sampled twice and the day simply gets longer.</summary>
    public static void FallBackDayIsTwentyFiveHours()
    {
        var solar = Compute(new DateOnly(2026, 11, 1), 40.7128, -74.0060, "America/New_York");

        Check.Equal(25.0, solar.DayLengthHours, Tolerance);
        Check.Equal(1440, solar.Samples.Count);

        foreach (var minute in new[] { 0, 60, 120, 720, 1439 })
        {
            if (Math.Abs(solar.SampleAt(minute).LocalMinutes - minute) > Tolerance)
                throw new InvalidOperationException($"Minute {minute} was renumbered on a 25-hour day.");
        }

        // 01:00-01:59 happens twice: the first pass is -04:00, the second -05:00.
        Check.Equal(-4.0, solar.SampleAt(60.0).LocalTime.Offset.TotalHours, Tolerance);
        Check.Equal(-5.0, solar.SampleAt(120.0).LocalTime.Offset.TotalHours, Tolerance);
        Check.True(solar.SampleAt(1439.0).UtcTime < solar.DayEndUtc, "The last minute must precede the day end.");
        Check.True(solar.SampleAt(0.0).UtcTime >= solar.DayStartUtc, "The first minute must not precede the day start.");
    }

    /// <summary>The clock the chart and the scheduler share reports wall-clock time, not the UTC date.</summary>
    public static void CurveClockSeparatesLocalDateFromUtcDate()
    {
        var evening = new CurveClock(new DateTimeOffset(2026, 1, 1, 18, 0, 0, TimeSpan.Zero), "Asia/Shanghai");
        Check.Equal(new DateOnly(2026, 1, 2), evening.LocalDate);
        Check.Equal(120.0, evening.LocalMinutes, Tolerance);
        Check.Equal(120.0, evening.LocalTime.TimeOfDay.TotalMinutes, Tolerance);

        // 04:59Z is still the previous local day in New York; 05:00Z is the first minute after the change.
        var before = new CurveClock(new DateTimeOffset(2026, 3, 8, 4, 59, 0, TimeSpan.Zero), "America/New_York");
        var after = new CurveClock(new DateTimeOffset(2026, 3, 8, 5, 0, 0, TimeSpan.Zero), "America/New_York");

        Check.Equal(new DateOnly(2026, 3, 7), before.LocalDate);
        Check.Equal(1439.0, before.LocalMinutes, Tolerance);
        Check.Equal(new DateOnly(2026, 3, 8), after.LocalDate);
        Check.Equal(0.0, after.LocalMinutes, Tolerance);
    }

    /// <summary>Above the Arctic Circle in June the sun never sets, so there is nothing to interpolate to.</summary>
    public static void PolarDayHasNoHorizonEvents()
    {
        var solar = Compute(new DateOnly(2026, 6, 21), 78.2232, 15.6267, "Europe/Oslo");

        Check.Equal(SolarDayState.PolarDay, solar.State);
        Check.Equal(null, solar.SunriseMinutes);
        Check.Equal(null, solar.SunsetMinutes);
        Check.Equal(null, solar.CivilDawnMinutes);
        Check.Equal(null, solar.CivilDuskMinutes);

        foreach (var minute in new double[] { 0.0, 360.0, 720.0, 1439.0 })
            Check.True(solar.SampleAt(minute).IsAboveHorizon, $"The sun should be up at minute {minute}.");
    }

    /// <summary>Polar night: every sample stays below the horizon, so the day is night all the way through.</summary>
    public static void PolarNightStaysBelowTheHorizon()
    {
        var solar = Compute(new DateOnly(2026, 12, 21), 78.2232, 15.6267, "Europe/Oslo");

        Check.Equal(SolarDayState.PolarNight, solar.State);
        Check.Equal(null, solar.SunriseMinutes);
        Check.Equal(null, solar.SunsetMinutes);

        foreach (var sample in solar.Samples)
        {
            if (sample.SolarAltitudeDegrees >= SolarCalculator.HorizonAltitude)
                throw new InvalidOperationException(
                    $"Minute {sample.LocalMinutes} claims {sample.SolarAltitudeDegrees.ToString(CultureInfo.InvariantCulture)}° during polar night.");
        }
    }

    // ---------------------------------------------------------------- solar bearing

    /// <summary>The shortest angle between two compass bearings, in degrees, so 359° and 1° are 2° apart.</summary>
    private static double AngularDistance(double left, double right)
        => Math.Abs((left - right + 540.0) % 360.0 - 180.0);

    /// <summary>The bearing at one wall-clock minute, failing loudly when the model has no bearing there.</summary>
    private static double AzimuthAt(SolarDay solar, double minutes)
    {
        var state = solar.SampleAt(minutes);
        if (state.SolarAzimuthDegrees is { } azimuth)
            return azimuth;

        throw new InvalidOperationException(
            $"Minute {minutes.ToString(CultureInfo.InvariantCulture)} reports no azimuth at altitude " +
            $"{state.SolarAltitudeDegrees.ToString(CultureInfo.InvariantCulture)}°.");
    }

    /// <summary>
    /// Azimuth is measured clockwise from north, which is the only convention a wall-clock chart and
    /// a compass agree on. At the March equinox the sun rises just south of due east, stands due south
    /// at solar noon and sets just north of due west, and every reported bearing is a real angle.
    /// </summary>
    public static void AzimuthSweepsFromEastThroughSouthToWest()
    {
        var solar = Compute(Date, 39.9042, 116.4074, "Asia/Shanghai");

        Check.Equal(1440, solar.Samples.Count);
        foreach (var sample in solar.Samples)
        {
            if (sample.SolarAzimuthDegrees is { } azimuth)
                Check.InRange(azimuth, 0.0, 360.0);
        }

        Check.True(
            AngularDistance(AzimuthAt(solar, solar.SunriseMinutes!.Value), 90.0) < 6.0,
            $"Sunrise azimuth {AzimuthAt(solar, solar.SunriseMinutes!.Value)} is not east.");
        Check.True(
            AngularDistance(AzimuthAt(solar, solar.SunsetMinutes!.Value), 270.0) < 6.0,
            $"Sunset azimuth {AzimuthAt(solar, solar.SunsetMinutes!.Value)} is not west.");
        Check.True(
            AngularDistance(AzimuthAt(solar, solar.SolarNoonMinutes), 180.0) < 2.0,
            $"Noon azimuth {AzimuthAt(solar, solar.SolarNoonMinutes)} is not due south.");

        var morning = AzimuthAt(solar, solar.SunriseMinutes!.Value + 120.0);
        var afternoon = AzimuthAt(solar, solar.SunsetMinutes!.Value - 120.0);
        Check.True(
            morning > 90.0 && morning < 180.0,
            $"Mid-morning azimuth {morning} should be between east and south.");
        Check.True(
            afternoon > 180.0 && afternoon < 270.0,
            $"Mid-afternoon azimuth {afternoon} should be between south and west.");
    }

    /// <summary>
    /// The same equinox south of the equator: the sun is north at noon, so the bearing is 0° and not
    /// 180°. Getting this wrong silently would flip a southern-hemisphere curve.
    /// </summary>
    public static void SouthernHemisphereNoonFacesNorth()
    {
        var solar = Compute(new DateOnly(2026, 3, 20), -33.8688, 151.2093, "Australia/Sydney");

        var noon = AzimuthAt(solar, solar.SolarNoonMinutes);
        Check.True(
            AngularDistance(noon, 0.0) < 2.0,
            $"Sydney noon azimuth {noon} should face north (0°), not south (180°).");
        Check.True(
            AngularDistance(AzimuthAt(solar, solar.SunriseMinutes!.Value), 90.0) < 6.0,
            "Sunrise in Sydney is still in the east.");
        Check.True(
            AngularDistance(AzimuthAt(solar, solar.SunsetMinutes!.Value), 270.0) < 6.0,
            "Sunset in Sydney is still in the west.");
    }

    /// <summary>
    /// On the Tropic of Cancer at the June solstice the noon sun stands within a twentieth of a degree
    /// of the zenith. A bearing there is undefined, so the model reports null rather than a number
    /// that would make anything following the sun jump; away from the zenith a bearing must exist.
    /// </summary>
    public static void AzimuthIsUndefinedAtTheZenith()
    {
        var solar = Compute(new DateOnly(2026, 6, 21), 23.436, 0.0, "UTC");

        var peakIndex = 0;
        for (var minute = 1; minute < solar.Samples.Count; minute++)
        {
            if (solar.Samples[minute].SolarAltitudeDegrees > solar.Samples[peakIndex].SolarAltitudeDegrees)
                peakIndex = minute;
        }

        Check.True(
            solar.Samples[peakIndex].SolarAltitudeDegrees > 89.9,
            $"Noon altitude is {solar.Samples[peakIndex].SolarAltitudeDegrees.ToString(CultureInfo.InvariantCulture)}°, not near the zenith.");
        Check.True(
            solar.Samples[peakIndex].SolarAzimuthDegrees is null,
            $"The zenith sample at minute {peakIndex} reports azimuth {solar.Samples[peakIndex].SolarAzimuthDegrees}°.");

        // Three hours either side of noon the sun is clearly off the zenith, and the bearing has to
        // stay on the right half of the sky: east before noon, west after it.
        var morning = AzimuthAt(solar, solar.SolarNoonMinutes - 180.0);
        var afternoon = AzimuthAt(solar, solar.SolarNoonMinutes + 180.0);
        Check.True(
            morning > 60.0 && morning < 120.0,
            $"Mid-morning azimuth {morning} should point east.");
        Check.True(
            afternoon > 240.0 && afternoon < 300.0,
            $"Mid-afternoon azimuth {afternoon} should point west.");

        // The model hides a bearing inside 0.1° of the zenith; everything clearly below that must have one.
        foreach (var sample in solar.Samples)
        {
            if (sample.SolarAltitudeDegrees >= 89.95)
            {
                if (sample.SolarAzimuthDegrees is not null)
                    throw new InvalidOperationException(
                        $"Minute {sample.LocalMinutes} at {sample.SolarAltitudeDegrees.ToString(CultureInfo.InvariantCulture)}° still reports a bearing.");
            }
            else if (sample.SolarAltitudeDegrees <= 89.8)
            {
                if (sample.SolarAzimuthDegrees is null)
                    throw new InvalidOperationException(
                        $"Minute {sample.LocalMinutes} at {sample.SolarAltitudeDegrees.ToString(CultureInfo.InvariantCulture)}° lost its bearing.");
            }
        }
    }

    // ---------------------------------------------------------------- curve construction

    /// <summary>
    /// 30E is six hours east of both zone meridians, so the same sky lands in two different parts of
    /// the daily curve: on a Shanghai clock sunset falls past the end of the local day, and on a New
    /// York clock sunrise falls at the very end of it. Neither event may be clamped to 00:00 or 23:59,
    /// and the resulting curve must still contain both night and day.
    /// </summary>
    public static void SolarEventsAcrossMidnightAreFoldedNotClamped()
    {
        var recipe = new CurveAutoSettings();

        var shanghai = Compute(new DateOnly(2026, 6, 21), 40.0, 30.0, "Asia/Shanghai");
        Check.True(shanghai.SunriseMinutes < 720.0, "Sunrise should be mid-morning on a Shanghai clock.");
        Check.True(
            shanghai.SunsetMinutes > CurveEvaluator.MinutesPerDay,
            $"Sunset {shanghai.SunsetMinutes} should be reported past the end of the local day.");

        var newYork = Compute(new DateOnly(2026, 6, 21), 40.0, 30.0, "America/New_York");
        Check.True(newYork.SunriseMinutes > 1200.0, "Sunrise should land at the end of the New York day.");
        Check.True(
            newYork.SunsetMinutes > CurveEvaluator.MinutesPerDay,
            $"Sunset {newYork.SunsetMinutes} should be reported past the end of the local day.");

        foreach (var solar in new[] { shanghai, newYork })
        {
            var points = BuildBrightness(recipe, solar);
            CheckInDayDomain(points);
            CheckNotCollapsed(points);

            // A curve that folded to a clamp would be flat: sample the whole day and require
            // both ends of the brightness range to appear somewhere.
            var reachedDay = false;
            var reachedNight = false;
            for (var minute = 0.0; minute < CurveEvaluator.MinutesPerDay; minute += 10.0)
            {
                var value = CurveEvaluator.Sample(points, minute, 0.0);
                reachedDay |= value >= recipe.DayBrightnessPercent - 0.5;
                reachedNight |= value <= recipe.NightBrightnessPercent + 0.5;
            }

            Check.True(reachedDay, $"The curve for {solar.State} never reaches the day level.");
            Check.True(reachedNight, $"The curve for {solar.State} never reaches the night level.");
        }
    }

    /// <summary>
    /// The temperature ramp must reuse the brightness anchors exactly. Two curves with different
    /// anchor times cannot be regenerated as one shape by the UI, which is the whole point of
    /// deriving both from the same recipe.
    /// </summary>
    public static void TemperatureCurveSharesTheBrightnessAnchorTimes()
    {
        var recipe = new CurveAutoSettings();
        var solar = Compute(Date, recipe.Latitude, recipe.Longitude, recipe.TimeZoneId);

        var brightness = BuildBrightness(recipe, solar);
        var temperature = BuildTemperature(recipe, solar);

        Check.Equal(4, brightness.Count);
        Check.Equal(brightness.Count, temperature.Count);

        for (var index = 0; index < brightness.Count; index++)
        {
            Check.Equal(brightness[index].TimeMinutes, temperature[index].TimeMinutes);
        }

        CheckNotCollapsed(temperature);
        CheckInDayDomain(temperature);
        CheckInDayDomain(brightness);
        Check.Equal(4, temperature.Count);
    }

    /// <summary>A zero blend is clamped to a real ramp: two anchors would make the day a step function.</summary>
    public static void ZeroBlendStillProducesDistinctAnchors()
    {
        var recipe = new CurveAutoSettings { MorningBlendMinutes = 0.0, EveningBlendMinutes = 0.0 };
        var solar = Compute(Date, recipe.Latitude, recipe.Longitude, recipe.TimeZoneId);

        var points = BuildBrightness(recipe, solar);
        CheckInDayDomain(points);
        CheckNotCollapsed(points);
        Check.Equal(4, points.Count);
        Check.Equal(15.0, points[0].Value);  // night
        Check.Equal(80.0, points[1].Value);  // day
        Check.Equal(80.0, points[2].Value);  // day
        Check.Equal(15.0, points[3].Value);  // night
    }

    /// <summary>With no horizon events the curve must still be a usable, flat, editable day.</summary>
    public static void PolarCurvesAreFlatButStillUsable()
    {
        var recipe = new CurveAutoSettings();

        var day = BuildBrightness(recipe, Compute(new DateOnly(2026, 6, 21), 78.2232, 15.6267, "Europe/Oslo"));
        var night = BuildBrightness(recipe, Compute(new DateOnly(2026, 12, 21), 78.2232, 15.6267, "Europe/Oslo"));

        Check.Equal(2, day.Count);
        Check.Equal(2, night.Count);

        foreach (var minute in new double[] { 0.0, 720.0, 1439.9 })
        {
            Check.Equal(80.0, CurveEvaluator.Sample(day, minute, 0.0), Tolerance);
            Check.Equal(15.0, CurveEvaluator.Sample(night, minute, 0.0), Tolerance);
        }
    }

    // ---------------------------------------------------------------- validation

    /// <summary>Out-of-range coordinates are a caller bug, not a curve to draw.</summary>
    public static void InvalidCoordinatesAreRejected()
    {
        Check.Throws<ArgumentOutOfRangeException>(() => SolarCalculator.Compute(Date, 91.0, 0.0, Zone("Asia/Shanghai")));
        Check.Throws<ArgumentOutOfRangeException>(() => SolarCalculator.Compute(Date, -91.0, 0.0, Zone("Asia/Shanghai")));
        Check.Throws<ArgumentOutOfRangeException>(() => SolarCalculator.Compute(Date, 0.0, 181.0, Zone("Asia/Shanghai")));
        Check.Throws<ArgumentOutOfRangeException>(() => SolarCalculator.Compute(Date, double.NaN, 0.0, Zone("Asia/Shanghai")));
        Check.Throws<ArgumentOutOfRangeException>(() => SolarCalculator.Compute(Date, 0.0, double.PositiveInfinity, Zone("Asia/Shanghai")));
    }

    /// <summary>Labels fold into the daily clock: 1530 reads as 01:30 and anything past midnight reads as 00:00.</summary>
    public static void ClockLabelsFoldIntoTheDailyClock()
    {
        Check.Equal("01:30", CurveEvaluator.FormatClock(1530.0));
        Check.Equal("23:30", CurveEvaluator.FormatClock(-30.0));
        Check.Equal("12:00", CurveEvaluator.FormatClock(720.0));
        Check.Equal("23:59", CurveEvaluator.FormatClock(1439.0));
        Check.Equal("00:00", CurveEvaluator.FormatClock(1439.7));
        Check.Equal("00:00", CurveEvaluator.FormatClock(0.0));
    }
}