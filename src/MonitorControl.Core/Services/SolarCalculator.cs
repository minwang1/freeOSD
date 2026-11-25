using System;
using System.Collections.Generic;

namespace MonitorControl.Core.Services;

/// <summary>How the sun behaves on one day at one location.</summary>
public enum SolarDayState
{
    /// <summary>The sun rises and sets at the usual zenith.</summary>
    Normal,

    /// <summary>The sun never sets (midnight sun) — no sunset exists.</summary>
    PolarDay,

    /// <summary>The sun never rises (polar night) — no sunrise exists.</summary>
    PolarNight,
}

/// <summary>
/// The sun's position at one instant. <see cref="UtcTime"/> is the astronomical basis (the NOAA
/// equations only ever see UTC); <see cref="LocalTime"/> is the same instant rendered in the
/// configured time zone, which is what a wall-clock curve domain is made of. Keeping both on one
/// value is what lets every consumer avoid its own zone conversion.
/// </summary>
public readonly record struct SolarState(
    DateTimeOffset UtcTime,
    DateTimeOffset LocalTime,
    double SolarAltitudeDegrees,
    double? SolarAzimuthDegrees)
{
    /// <summary>Minutes since local midnight, always in [0, 1440).</summary>
    public double LocalMinutes => LocalTime.TimeOfDay.TotalMinutes;

    /// <summary>True when the sun's centre is above the horizon (refraction and radius ignored).</summary>
    public bool IsAboveHorizon => SolarAltitudeDegrees > 0.0;
}

/// <summary>
/// Everything both automatic curves need about one local calendar day. <see cref="Samples"/> holds
/// one <see cref="SolarState"/> per local wall-clock minute, and every horizon event is derived from
/// those samples, so sunrise, sunset, solar noon and the curves can never disagree with each other.
/// </summary>
public sealed record SolarDay
{
    public required DateOnly Date { get; init; }

    public required double Latitude { get; init; }

    public required double Longitude { get; init; }

    public required string TimeZoneId { get; init; }

    /// <summary>UTC instant of local 00:00 on <see cref="Date"/> (the first occurrence if midnight is repeated).</summary>
    public required DateTimeOffset DayStartUtc { get; init; }

    /// <summary>
    /// UTC instant of local 00:00 on the following date. <see cref="DayLengthHours"/> is 23 or 25 on
    /// daylight-saving transition days; the interval is always resolved through the time zone, never
    /// by adding 24 hours to <see cref="DayStartUtc"/>.
    /// </summary>
    public required DateTimeOffset DayEndUtc { get; init; }

    /// <summary>One solar state per local wall-clock minute of the day, indexed by minute.</summary>
    public required IReadOnlyList<SolarState> Samples { get; init; }

    /// <summary>
    /// Wall-clock minute of local solar noon, in [0, 1440). It is the day's highest sun, which is not
    /// the same as 12:00 when the zone offset and the longitude disagree.
    /// </summary>
    public required double SolarNoonMinutes { get; init; }

    /// <summary>
    /// Sunrise as a wall-clock minute of <see cref="Date"/>. Values outside [0, 1440) are meaningful:
    /// a negative value is an event on the previous local day and a value &gt;= 1440 is on the next
    /// one, which is what happens when the coordinates sit far from the configured time zone.
    /// </summary>
    public required double? SunriseMinutes { get; init; }

    /// <summary>Sunset as a wall-clock minute, in the same coordinate system as <see cref="SunriseMinutes"/>.</summary>
    public required double? SunsetMinutes { get; init; }

    /// <summary>Civil dawn (sun 6° below the horizon, rising), same coordinate system.</summary>
    public required double? CivilDawnMinutes { get; init; }

    /// <summary>Civil dusk (sun 6° below the horizon, setting), same coordinate system.</summary>
    public required double? CivilDuskMinutes { get; init; }

    public required SolarDayState State { get; init; }

    /// <summary>Real length of the local day in hours: 23, 24 or 25 on a DST boundary.</summary>
    public double DayLengthHours => (DayEndUtc - DayStartUtc).TotalHours;

    /// <summary>Time between sunrise and sunset in minutes, or null when the sun does not rise and set.</summary>
    public double? DaylightMinutes => SunriseMinutes is { } rise && SunsetMinutes is { } set ? set - rise : null;

    /// <summary>Solar state at a wall-clock minute of this day, rounded to the nearest sample.</summary>
    public SolarState SampleAt(double localMinutes)
    {
        var minutes = double.IsFinite(localMinutes) ? localMinutes : 0.0;
        var index = (int)Math.Round(Math.Clamp(minutes, 0.0, Samples.Count - 1.0), MidpointRounding.AwayFromZero);
        return Samples[index];
    }
}

/// <summary>
/// NOAA solar-position math (the NOAA_Solar_Calculations spreadsheet formulation) for one local
/// calendar date at one geographic location.
///
/// The model is deliberately single-source: <see cref="ComputeState"/> is the only place that turns
/// an instant into an altitude/azimuth, <see cref="Compute"/> samples it once per local wall-clock
/// minute across the day's real UTC interval, and all horizon events are crossings of those samples.
/// There is no second time conversion, so a curve can never be built on a different sun than another.
///
/// The instance is pure and thread-safe: no clock reads, no culture-sensitive parsing, no I/O.
/// </summary>
public static class SolarCalculator
{
    /// <summary>Zenith (degrees) whose centre crossing defines sunrise/sunset: refraction + solar radius.</summary>
    public const double SunriseZenith = 90.833;

    /// <summary>Civil twilight zenith (degrees): sun centre 6° below the horizon.</summary>
    public const double CivilTwilightZenith = 96.0;

    /// <summary>
    /// Altitude (degrees) of the sun's centre at sunrise and sunset: 34' of refraction plus the 16'
    /// solar radius put the visible limb on the horizon while the centre is still below it.
    /// </summary>
    public const double HorizonAltitude = 90.0 - SunriseZenith;

    /// <summary>Altitude (degrees) of the sun's centre at civil dawn and dusk (6° below the horizon).</summary>
    public const double CivilTwilightAltitude = 90.0 - CivilTwilightZenith;

    /// <summary>Minutes in a wall-clock day; the curve domain is a day, so this never becomes 1380 or 1500.</summary>
    public const double MinutesPerDay = 1440.0;

    private const double DegreesToRadians = Math.PI / 180.0;
    private const double RadiansToDegrees = 180.0 / Math.PI;

    /// <summary>Steps allowed when local midnight falls inside a spring-forward gap.</summary>
    private const int MaxMidnightSearchMinutes = 180;

    /// <summary>Altitude span (degrees) below which the azimuth is treated as undefined (zenith).</summary>
    private const double ZenithTolerance = 0.1;

    /// <summary>
    /// Computes the local day's UTC bounds, the sun's state for every local minute, and the horizon
    /// events derived from them. <paramref name="date"/> is a local calendar date in
    /// <paramref name="timeZone"/>; it is never reinterpreted as a UTC date.
    /// </summary>
    public static SolarDay Compute(DateOnly date, double latitude, double longitude, TimeZoneInfo timeZone)
    {
        ArgumentNullException.ThrowIfNull(timeZone);

        if (!double.IsFinite(latitude) || latitude < -90.0 || latitude > 90.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(latitude),
                latitude,
                "Latitude must be a finite value between -90 and 90 degrees.");
        }

        if (!double.IsFinite(longitude) || longitude < -180.0 || longitude > 180.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(longitude),
                longitude,
                "Longitude must be a finite value between -180 and 180 degrees (east-positive).");
        }

        // The two local midnights are resolved independently through the time zone, so a 23-hour or
        // 25-hour day falls out on its own and no caller has to know that the offset changed.
        var dayStart = ResolveLocalMidnight(date, timeZone);
        var dayEnd = ResolveLocalMidnight(date.AddDays(1), timeZone);
        if (dayEnd <= dayStart)
        {
            // A zone whose midnight cannot be resolved at all must still yield a usable day rather
            // than an empty one. This is a last resort; the normal path always produces 23/24/25 h.
            dayEnd = dayStart.AddHours(24.0);
        }

        var samples = SampleLocalDay(dayStart, dayEnd, date, latitude, longitude, timeZone);
        var events = DeriveEvents(samples);

        return new SolarDay
        {
            Date = date,
            Latitude = latitude,
            Longitude = longitude,
            TimeZoneId = timeZone.Id,
            DayStartUtc = dayStart,
            DayEndUtc = dayEnd,
            Samples = samples,
            SolarNoonMinutes = events.SolarNoonMinutes,
            SunriseMinutes = events.SunriseMinutes,
            SunsetMinutes = events.SunsetMinutes,
            CivilDawnMinutes = events.CivilDawnMinutes,
            CivilDuskMinutes = events.CivilDuskMinutes,
            State = events.State,
        };
    }

    /// <summary>
    /// Deviation from solar noon, in minutes, above which a location and a zone are reported as
    /// probably not describing the same place.
    /// </summary>
    public const double LocationToleranceMinutes = 180.0;

    /// <summary>
    /// Distance, in minutes, between solar noon and the middle of the configured wall-clock day
    /// (720 minutes).
    ///
    /// A coordinate pair and a zone are consistent when the sun culminates near local noon: a zone is
    /// a civil convention that follows the sun by construction. A large deviation means the two
    /// settings describe different places, the usual copy/paste or hand-edited recipe. The value comes
    /// from the computed solar noon, never from longitude ÷ 15, so it stays correct for zones that
    /// legally disagree with their meridian (western China, far-western Spain) and reports nothing
    /// there. It is a diagnostic only: nothing here blocks a save or rewrites the user's zone.
    /// </summary>
    public static double NoonDeviationMinutes(SolarDay solar)
    {
        ArgumentNullException.ThrowIfNull(solar);
        return Math.Abs(solar.SolarNoonMinutes - MinutesPerDay / 2.0);
    }

    /// <summary>
    /// Solar altitude and azimuth at one absolute instant. This is the only place the NOAA equations
    /// are evaluated, so sunrise, the samples and any future consumer share one definition of "where
    /// the sun is".
    /// </summary>
    public static SolarState ComputeState(DateTimeOffset instant, double latitude, double longitude, TimeZoneInfo timeZone)
    {
        ArgumentNullException.ThrowIfNull(timeZone);

        if (!double.IsFinite(latitude) || latitude < -90.0 || latitude > 90.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(latitude),
                latitude,
                "Latitude must be a finite value between -90 and 90 degrees.");
        }

        if (!double.IsFinite(longitude) || longitude < -180.0 || longitude > 180.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(longitude),
                longitude,
                "Longitude must be a finite value between -180 and 180 degrees (east-positive).");
        }

        // NOAA is defined in UTC, so the fractional year is anchored on the UTC calendar date that
        // the instant itself falls in — not on the local date of the day being sampled.
        var utc = instant.UtcDateTime;
        var gamma = FractionalYear(DateOnly.FromDateTime(utc), utc.Hour + utc.Minute / 60.0);
        var equationOfTime = EquationOfTimeMinutes(gamma);
        var declination = SolarDeclinationRadians(gamma);
        var latitudeRadians = latitude * DegreesToRadians;

        // True solar time: UTC minutes plus the equation of time plus four minutes per degree east of
        // Greenwich. The hour angle is zero when the sun crosses the local meridian.
        var trueSolarMinutes = Repeat(utc.TimeOfDay.TotalMinutes + equationOfTime + 4.0 * longitude, MinutesPerDay);
        var hourAngleRadians = (trueSolarMinutes / 4.0 - 180.0) * DegreesToRadians;

        var sinAltitude = Math.Sin(latitudeRadians) * Math.Sin(declination)
            + Math.Cos(latitudeRadians) * Math.Cos(declination) * Math.Cos(hourAngleRadians);
        var altitude = Math.Asin(Math.Clamp(sinAltitude, -1.0, 1.0)) * RadiansToDegrees;

        // Azimuth is measured clockwise from north; it is undefined while the sun is at the zenith.
        var azimuthRadians = Math.Atan2(
            Math.Sin(hourAngleRadians),
            Math.Cos(hourAngleRadians) * Math.Sin(latitudeRadians) - Math.Tan(declination) * Math.Cos(latitudeRadians));
        double? azimuth = altitude >= 90.0 - ZenithTolerance
            ? null
            : Repeat(azimuthRadians * RadiansToDegrees + 180.0, 360.0);

        // ConvertTime, not ConvertTimeFromUtc: the instant is a DateTimeOffset and the zone's own
        // offset rules (including a daylight-saving transition) must decide the local rendering.
        var localTime = TimeZoneInfo.ConvertTime(instant, timeZone);
        return new SolarState(instant, localTime, altitude, azimuth);
    }

    /// <summary>
    /// Resolves local midnight on <paramref name="date"/> to a UTC instant.
    ///
    /// Two zone behaviours have to be handled explicitly: midnight can fall inside a spring-forward
    /// gap (some zones shift at 00:00), where the first valid wall minute becomes the start of the
    /// day; and midnight can be repeated on a fall-back transition, where the earlier occurrence is
    /// chosen so the day keeps its real length instead of losing an hour.
    /// </summary>
    private static DateTimeOffset ResolveLocalMidnight(DateOnly date, TimeZoneInfo timeZone)
    {
        var wallClock = date.ToDateTime(TimeOnly.MinValue);

        if (timeZone.IsInvalidTime(wallClock))
        {
            var resolved = wallClock;
            var found = false;
            for (var step = 1; step <= MaxMidnightSearchMinutes; step++)
            {
                var candidate = wallClock.AddMinutes(step);
                if (timeZone.IsInvalidTime(candidate)) continue;

                resolved = candidate;
                found = true;
                break;
            }

            if (!found)
            {
                // No valid wall minute within the search window; keep the original value and let the
                // normal conversion decide. This is a zone data problem, not a curve problem.
                resolved = wallClock;
            }

            wallClock = resolved;
        }

        if (timeZone.IsAmbiguousTime(wallClock))
        {
            // The larger offset is the earlier UTC instant, i.e. the first time the wall clock reads
            // midnight, which is the start of the local day.
            var offsets = timeZone.GetAmbiguousTimeOffsets(wallClock);
            var offset = offsets.Length > 0 ? offsets.Max() : timeZone.GetUtcOffset(wallClock);
            return new DateTimeOffset(wallClock, offset);
        }

        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(wallClock, timeZone), TimeSpan.Zero);
    }

    /// <summary>
    /// Samples the sun once per local wall-clock minute between the day's real UTC bounds.
    ///
    /// The loop walks real minutes, not wall minutes, so a 23-hour day visits 1380 distinct wall
    /// minutes and a 25-hour day visits 1500 with 60 repeats (the first occurrence of each repeated
    /// minute is kept). Minutes inside a spring-forward gap are interpolated from their neighbours
    /// instead of being left at a default, which would show up as a hole in the curve.
    /// </summary>
    private static SolarState[] SampleLocalDay(
        DateTimeOffset dayStart,
        DateTimeOffset dayEnd,
        DateOnly date,
        double latitude,
        double longitude,
        TimeZoneInfo timeZone)
    {
        var samples = new SolarState[(int)MinutesPerDay];
        var filled = new bool[samples.Length];

        for (var instant = dayStart; instant < dayEnd; instant = instant.AddMinutes(1.0))
        {
            var state = ComputeState(instant, latitude, longitude, timeZone);
            var minute = (int)Math.Floor(state.LocalTime.TimeOfDay.TotalMinutes);
            if ((uint)minute >= samples.Length) continue;
            if (filled[minute]) continue;

            samples[minute] = state;
            filled[minute] = true;
        }

        FillGaps(samples, filled, date);
        return samples;
    }

    /// <summary>
    /// Interpolates the wall minutes a spring-forward gap skipped, using the nearest samples before
    /// and after the gap on the wall-clock axis. Azimuth takes the shortest arc so 359° → 1° does not
    /// sweep the whole circle.
    ///
    /// The two neighbouring real samples are resolved once for the whole day instead of searched from
    /// every hole: each of those searches restarted at its own minute and could walk the entire circle,
    /// so a day with many skipped minutes cost the square of the skipped count. Only the index lookup
    /// changed; the neighbour each hole ends up with — and therefore every interpolated value — is the
    /// same as before.
    /// </summary>
    private static void FillGaps(SolarState[] samples, bool[] filled, DateOnly date)
    {
        var count = samples.Length;
        var wallMidnight = date.ToDateTime(TimeOnly.MinValue);

        // Nearest real sample strictly before each minute on the wall-clock axis, and the first/last real
        // sample of the day, which is what a minute before 00:00 or after the final sample wraps onto.
        var previousSample = new int[count];
        var firstFilled = -1;
        var lastFilled = -1;
        for (var index = 0; index < count; index++)
        {
            previousSample[index] = lastFilled;
            if (!filled[index]) continue;

            if (firstFilled < 0) firstFilled = index;
            lastFilled = index;
        }

        // Nearest real sample strictly after each minute, walking the axis backwards.
        var nextSample = new int[count];
        var following = -1;
        for (var index = count - 1; index >= 0; index--)
        {
            nextSample[index] = following;
            if (filled[index]) following = index;
        }

        if (firstFilled >= 0)
        {
            // The axis is a circle: a minute before the day's first real sample looks back past
            // midnight to the last one, and a minute after the last real sample looks forward past
            // midnight to the first one.
            for (var index = 0; index < count; index++)
            {
                if (previousSample[index] < 0) previousSample[index] = lastFilled;
                if (nextSample[index] < 0) nextSample[index] = firstFilled;
            }
        }

        for (var index = 0; index < count; index++)
        {
            if (filled[index]) continue;

            var previousIndex = previousSample[index];
            if (previousIndex < 0) continue;

            // The neighbour's offset is the zone's real offset for that wall minute, so a synthesized
            // minute never reports the day's opening offset during the second half of a DST change.
            var localTime = new DateTimeOffset(wallMidnight.AddMinutes(index), samples[previousIndex].LocalTime.Offset);

            var nextIndex = nextSample[index];

            // With a single real sample for the whole day (degenerate zone data) the neighbour on both
            // sides is that sample: reuse it so the minute is at least continuous, and do not treat it
            // as an interpolation partner.
            if (nextIndex == previousIndex) nextIndex = -1;

            if (nextIndex < 0)
            {
                samples[index] = WithLocalTime(samples[previousIndex], localTime);
                continue;
            }

            var span = nextIndex - previousIndex;
            if (span <= 0) span += count;
            var offset = index - previousIndex;
            if (offset < 0) offset += count;
            var fraction = (double)offset / span;

            var previous = samples[previousIndex];
            var next = samples[nextIndex];
            var altitude = previous.SolarAltitudeDegrees
                + (next.SolarAltitudeDegrees - previous.SolarAltitudeDegrees) * fraction;

            var arc = Repeat((next.SolarAzimuthDegrees ?? 0.0) - (previous.SolarAzimuthDegrees ?? 0.0) + 180.0, 360.0) - 180.0;
            double? azimuth = previous.SolarAzimuthDegrees is { } startAzimuth && next.SolarAzimuthDegrees is not null
                ? Repeat(startAzimuth + arc * fraction, 360.0)
                : null;

            var utcTime = previous.UtcTime + (next.UtcTime - previous.UtcTime) * fraction;
            samples[index] = new SolarState(utcTime, localTime, altitude, azimuth);
        }
    }

    private static SolarState WithLocalTime(SolarState state, DateTimeOffset localTime) =>
        new(state.UtcTime, localTime, state.SolarAltitudeDegrees, state.SolarAzimuthDegrees);

    private readonly record struct Crossing(double TimeMinutes, bool IsRising);

    private readonly record struct SolarEvents(
        double SolarNoonMinutes,
        double? SunriseMinutes,
        double? SunsetMinutes,
        double? CivilDawnMinutes,
        double? CivilDuskMinutes,
        SolarDayState State);

    /// <summary>
    /// Derives solar noon and the horizon events from the sampled altitude curve. Working from the
    /// samples (rather than a second analytic solve) is what guarantees that sunrise, sunset and the
    /// state agree with the per-minute altitude a curve actually sees.
    /// </summary>
    private static SolarEvents DeriveEvents(SolarState[] samples)
    {
        var noonIndex = 0;
        for (var index = 1; index < samples.Length; index++)
        {
            if (samples[index].SolarAltitudeDegrees > samples[noonIndex].SolarAltitudeDegrees)
            {
                noonIndex = index;
            }
        }

        var solarNoonMinutes = noonIndex + ParabolicOffset(samples, noonIndex);
        var horizon = FindCrossings(samples, HorizonAltitude);

        double? sunrise = null;
        double? sunset = null;

        // The first upward crossing opens the day; the setting that closes it is the first downward
        // crossing after it. When the only setting sits before that sunrise (a sun that is up across
        // midnight, e.g. far-eastern longitudes on a western time zone) it is the *previous* evening's
        // sunset, so it is reported one day later instead of being folded back to a smaller number.
        foreach (var crossing in horizon)
        {
            if (!crossing.IsRising) continue;

            sunrise = crossing.TimeMinutes;
            sunset = null;

            foreach (var candidate in horizon)
            {
                if (candidate.IsRising || candidate.TimeMinutes <= crossing.TimeMinutes) continue;

                sunset = candidate.TimeMinutes;
                break;
            }

            if (sunset is null)
            {
                foreach (var candidate in horizon)
                {
                    if (candidate.IsRising) continue;

                    sunset = candidate.TimeMinutes + MinutesPerDay;
                    break;
                }
            }

            break;
        }

        var state = horizon.Count == 0
            ? samples[0].SolarAltitudeDegrees > HorizonAltitude ? SolarDayState.PolarDay : SolarDayState.PolarNight
            : SolarDayState.Normal;

        var civil = FindCrossings(samples, CivilTwilightAltitude);

        return new SolarEvents(
            solarNoonMinutes,
            sunrise,
            sunset,
            NearestCrossing(civil, rising: true, solarNoonMinutes),
            NearestCrossing(civil, rising: false, solarNoonMinutes),
            state);
    }

    /// <summary>Finds every minute where the altitude crosses <paramref name="altitudeThreshold"/>.</summary>
    private static List<Crossing> FindCrossings(SolarState[] samples, double altitudeThreshold)
    {
        var crossings = new List<Crossing>(4);
        var count = samples.Length;

        for (var index = 0; index < count; index++)
        {
            var current = samples[index].SolarAltitudeDegrees - altitudeThreshold;
            var next = samples[(index + 1) % count].SolarAltitudeDegrees - altitudeThreshold;

            var rising = current < 0.0 && next >= 0.0;
            var setting = current >= 0.0 && next < 0.0;
            if (!rising && !setting) continue;

            // Linear interpolation inside the minute; the last minute of the day reports a crossing
            // past 1440, which is the next local day rather than a value to clamp.
            var fraction = current / (current - next);
            crossings.Add(new Crossing(index + fraction, rising));
        }

        return crossings;
    }

    private static double? NearestCrossing(List<Crossing> crossings, bool rising, double referenceMinutes)
    {
        double? best = null;
        foreach (var crossing in crossings)
        {
            if (crossing.IsRising != rising) continue;

            var distance = Math.Abs(crossing.TimeMinutes - referenceMinutes);
            var bestDistance = best is { } current ? Math.Abs(current - referenceMinutes) : double.MaxValue;
            if (distance < bestDistance) best = crossing.TimeMinutes;
        }

        return best;
    }

    /// <summary>Sub-minute refinement of the highest sample, from the parabola through its neighbours.</summary>
    private static double ParabolicOffset(SolarState[] samples, int index)
    {
        var count = samples.Length;
        var before = samples[(index - 1 + count) % count].SolarAltitudeDegrees;
        var here = samples[index].SolarAltitudeDegrees;
        var after = samples[(index + 1) % count].SolarAltitudeDegrees;
        var denominator = before - 2.0 * here + after;
        if (!double.IsFinite(denominator) || Math.Abs(denominator) < 1e-9) return 0.0;

        return Math.Clamp(0.5 * (before - after) / denominator, -1.0, 1.0);
    }

    /// <summary>Fractional year in radians (radians, not degrees) from the UTC calendar date.</summary>
    private static double FractionalYear(DateOnly utcDate, double utcHour)
    {
        return 2.0 * Math.PI / 365.0 * (utcDate.DayOfYear - 1 + (utcHour - 12.0) / 24.0);
    }

    /// <summary>Minutes to add to mean solar time to obtain apparent solar time (equation of time).</summary>
    private static double EquationOfTimeMinutes(double gamma)
    {
        return 229.18
            * (0.000075
                + 0.001868 * Math.Cos(gamma)
                - 0.032077 * Math.Sin(gamma)
                - 0.014615 * Math.Cos(2.0 * gamma)
                - 0.040849 * Math.Sin(2.0 * gamma));
    }

    private static double SolarDeclinationRadians(double gamma)
    {
        return 0.006918
            - 0.399912 * Math.Cos(gamma)
            + 0.070257 * Math.Sin(gamma)
            - 0.006758 * Math.Cos(2.0 * gamma)
            + 0.000907 * Math.Sin(2.0 * gamma)
            - 0.002697 * Math.Cos(3.0 * gamma)
            + 0.00148 * Math.Sin(3.0 * gamma);
    }

    /// <summary>Folds a value into [0, period) the way wall-clock minutes and compass angles need.</summary>
    private static double Repeat(double value, double period)
    {
        if (!double.IsFinite(value)) return 0.0;

        var folded = value - Math.Floor(value / period) * period;
        return folded >= period ? 0.0 : folded;
    }
}