using System;
using System.Collections.Generic;
using MonitorControl.Core.Models;

namespace MonitorControl.Core.Services;

/// <summary>
/// OS-independent evaluation of daily brightness/color-temperature curves. Curves are
/// cyclic over a 24 hour day: anchors are joined by a shape-preserving cubic Hermite spline
/// (periodic PCHIP) so the curve is smooth instead of a polyline, while still passing exactly
/// through every anchor and never overshooting the two values it interpolates. The last anchor
/// wraps around midnight to the first one, so the curve and its slope are continuous across the
/// day boundary. Evaluation never touches hardware; it only produces the value a caller may write
/// after <see cref="CurveEvaluator.ToWritable"/> has constrained it to what the monitor reported.
/// </summary>
public static class CurveEvaluator
{
    public const double MinutesPerDay = 1440.0;

    /// <summary>Upper bound on stored anchors; keeps persisted files and hit testing bounded.</summary>
    public const int MaxPoints = 256;

    /// <summary>Absorbs floating-point noise when two anchors are treated as the same minute.</summary>
    public const double TimeEpsilon = 0.0001;

    private const double ValueEpsilon = 0.000001;

    /// <summary>Wraps a minute offset into the half-open local day [0, 1440).</summary>
    public static double NormalizeTime(double minutes)
    {
        if (!double.IsFinite(minutes)) return 0;
        var wrapped = minutes % MinutesPerDay;
        if (wrapped < 0) wrapped += MinutesPerDay;
        return wrapped >= MinutesPerDay - TimeEpsilon ? 0 : wrapped;
    }

    /// <summary>
    /// Produces the canonical anchor list: finite values only, sorted by time, one anchor per
    /// distinct time (a later entry replaces an earlier duplicate), capped at <see cref="MaxPoints"/>.
    ///
    /// When the cap is exceeded the result is thinned deterministically: the first and last anchor
    /// are always kept and the remaining ones are dropped in order of how little the polyline would
    /// change without them (the smallest gap between their surviving neighbours first). Truncating
    /// the sorted list instead would be both order-dependent and shape-dependent — the same curve
    /// would survive differently depending on where the surplus anchors happened to sit, and a
    /// 1440-point generated curve would lose the whole afternoon while keeping a dense midnight
    /// cluster. Ties break toward the lower minute, so the same input always yields the same list.
    /// </summary>
    public static IReadOnlyList<CurvePoint> Normalize(IReadOnlyList<CurvePoint>? points)
    {
        if (points is null || points.Count == 0) return Array.Empty<CurvePoint>();

        var sanitized = new List<CurvePoint>(points.Count);
        foreach (var point in points)
        {
            if (!double.IsFinite(point.TimeMinutes) || !double.IsFinite(point.Value)) continue;
            sanitized.Add(new CurvePoint(NormalizeTime(point.TimeMinutes), point.Value));
        }

        if (sanitized.Count == 0) return Array.Empty<CurvePoint>();

        sanitized.Sort(static (left, right) => left.TimeMinutes.CompareTo(right.TimeMinutes));

        var result = new List<CurvePoint>(sanitized.Count);
        foreach (var point in sanitized)
        {
            if (result.Count > 0 && Math.Abs(result[^1].TimeMinutes - point.TimeMinutes) <= TimeEpsilon)
            {
                result[^1] = point;
                continue;
            }

            result.Add(point);
        }

        return result.Count > MaxPoints ? Thin(result, MaxPoints) : result;
    }

    /// <summary>
    /// Reduces an already sorted, distinct-time list to <paramref name="maximum"/> anchors.
    /// Removal candidates live in a linked list so a removal only touches its two neighbours, and a
    /// min-heap ordered by (cost, minute) supplies the next drop, which keeps the whole pass at
    /// O(n log n) even for a hostile input file with far more anchors than the cap.
    /// </summary>
    private static IReadOnlyList<CurvePoint> Thin(List<CurvePoint> points, int maximum)
    {
        if (maximum <= 0) return Array.Empty<CurvePoint>();
        if (maximum == 1) return new List<CurvePoint>(1) { points[0] };
        if (points.Count <= maximum) return points;

        var count = points.Count;
        var previous = new int[count];
        var next = new int[count];
        var alive = new bool[count];
        var currentCost = new double[count];
        for (var index = 0; index < count; index++)
        {
            previous[index] = index - 1;
            next[index] = index + 1 < count ? index + 1 : -1;
            alive[index] = true;
            currentCost[index] = double.PositiveInfinity;
        }

        // The endpoints are the curve's identity at the day boundary, so they are never candidates.
        var candidates = new PriorityQueue<int, (double Cost, double Minute)>(count);
        for (var index = 1; index < count - 1; index++)
        {
            currentCost[index] = RemovalCost(points, previous[index], next[index]);
            candidates.Enqueue(index, (currentCost[index], points[index].TimeMinutes));
        }

        var remaining = count;
        while (remaining > maximum && candidates.Count > 0)
        {
            candidates.TryDequeue(out var index, out var entry);

            // Stale entry: the anchor is gone, or a neighbour was removed and its cost moved on.
            if (!alive[index] || entry.Cost != currentCost[index]) continue;

            alive[index] = false;
            remaining--;

            var left = previous[index];
            var right = next[index];
            if (left >= 0) next[left] = right;
            if (right >= 0) previous[right] = left;

            Reconsider(left);
            Reconsider(right);
        }

        var kept = new List<CurvePoint>(maximum);
        for (var index = 0; index < count; index++)
        {
            if (alive[index]) kept.Add(points[index]);
        }

        return kept;

        void Reconsider(int neighbour)
        {
            if (neighbour <= 0 || neighbour >= count - 1 || !alive[neighbour]) return;
            var cost = RemovalCost(points, previous[neighbour], next[neighbour]);
            currentCost[neighbour] = cost;
            candidates.Enqueue(neighbour, (cost, points[neighbour].TimeMinutes));
        }
    }

    private static double RemovalCost(List<CurvePoint> points, int left, int right)
    {
        if (left < 0 || right < 0) return double.PositiveInfinity;
        return Math.Abs(points[right].Value - points[left].Value);
    }

    /// <summary>
    /// Samples the curve at a local clock position. <paramref name="fallbackValue"/> is used
    /// when there is no anchor at all. The point list must be normalized (sorted, distinct
    /// times), which <see cref="Normalize"/> guarantees whenever anchors are edited.
    ///
    /// Anchors are joined by a periodic shape-preserving cubic Hermite spline (PCHIP): the
    /// curve passes exactly through every anchor, its slope is continuous across midnight, and
    /// because each tangent is a weighted harmonic mean of the neighbouring secants it is zero
    /// at every local extremum, so a segment never overshoots the two values it interpolates.
    /// The result is a real number: callers that write to a device must still pass it through
    /// <see cref="ToWritable"/>, which snaps colour temperature to a reported option.
    /// </summary>
    public static double Sample(IReadOnlyList<CurvePoint> points, double timeMinutes, double fallbackValue)
    {
        if (points.Count == 0) return fallbackValue;
        if (points.Count == 1) return points[0].Value;

        var time = NormalizeTime(timeMinutes);
        var leftIndex = SegmentStartIndex(points, time, out var rightIndex);
        var left = points[leftIndex];
        var right = points[rightIndex];
        var leftTime = left.TimeMinutes;
        var rightTime = right.TimeMinutes;
        if (rightTime <= leftTime) rightTime += MinutesPerDay;

        var span = rightTime - leftTime;
        if (span <= TimeEpsilon) return right.Value;

        // Times before the first anchor belong to the segment that wraps in from the last anchor of
        // the previous day. Lift the sample into that segment's unwrapped range; otherwise the ratio
        // collapses to 0 and the whole leading area (and the 24:00 sample) turns into a flat run.
        if (time < leftTime) time += MinutesPerDay;

        // Periodic neighbours: the anchor before the first one and the one after the last are the
        // same anchors shifted by a whole day, which keeps both the value and the slope continuous
        // across midnight.
        var previous = PreviousPoint(points, leftIndex, leftTime);
        var next = NextPoint(points, rightIndex, rightTime);

        // Unwrapped copies: tangents need monotonic times, which the wrap segment only has after
        // the right endpoint is shifted a day forward.
        var startPoint = new CurvePoint(leftTime, left.Value);
        var endPoint = new CurvePoint(rightTime, right.Value);
        var leftTangent = Tangent(previous, startPoint, endPoint);
        var rightTangent = Tangent(startPoint, endPoint, next);

        var ratio = Math.Clamp((time - leftTime) / span, 0, 1);
        var value = EvaluateHermite(left.Value, right.Value, leftTangent, rightTangent, span, ratio);

        // PCHIP is shape preserving by construction; the clamp only removes floating point noise.
        var low = Math.Min(left.Value, right.Value);
        var high = Math.Max(left.Value, right.Value);
        return Math.Clamp(value, low, high);
    }

    /// <summary>Index of the anchor that starts the segment containing <paramref name="time"/>.</summary>
    private static int SegmentStartIndex(IReadOnlyList<CurvePoint> points, double time, out int rightIndex)
    {
        var next = FirstIndexGreaterThan(points, time);
        if (next <= 0)
        {
            // Before the first anchor (or exactly on it): the segment wraps in from the last anchor.
            rightIndex = 0;
            return points.Count - 1;
        }

        rightIndex = next;
        return next - 1;
    }

    /// <summary>Neighbour before <paramref name="leftIndex"/>, unwrapped to sit left of <paramref name="leftTime"/>.</summary>
    private static CurvePoint PreviousPoint(IReadOnlyList<CurvePoint> points, int leftIndex, double leftTime)
    {
        var index = leftIndex > 0 ? leftIndex - 1 : points.Count - 1;
        var time = points[index].TimeMinutes;
        if (time >= leftTime) time -= MinutesPerDay;
        return new CurvePoint(time, points[index].Value);
    }

    /// <summary>Neighbour after <paramref name="rightIndex"/>, unwrapped to sit right of <paramref name="rightTime"/>.</summary>
    private static CurvePoint NextPoint(IReadOnlyList<CurvePoint> points, int rightIndex, double rightTime)
    {
        var index = rightIndex + 1 < points.Count ? rightIndex + 1 : 0;
        var time = points[index].TimeMinutes;
        if (time <= rightTime) time += MinutesPerDay;
        return new CurvePoint(time, points[index].Value);
    }

    /// <summary>
    /// PCHIP tangent at <paramref name="current"/>: the Fritsch–Carlson weighted harmonic mean of
    /// the two neighbouring secants, or zero when they disagree in sign or either is flat. A zero
    /// tangent at a local extremum is what keeps the interpolant from overshooting.
    /// </summary>
    private static double Tangent(CurvePoint previous, CurvePoint current, CurvePoint next)
    {
        var previousSpan = current.TimeMinutes - previous.TimeMinutes;
        var nextSpan = next.TimeMinutes - current.TimeMinutes;
        if (previousSpan <= TimeEpsilon || nextSpan <= TimeEpsilon) return 0;

        var previousSlope = (current.Value - previous.Value) / previousSpan;
        var nextSlope = (next.Value - current.Value) / nextSpan;
        if (previousSlope == 0 || nextSlope == 0) return 0;
        if (Math.Sign(previousSlope) != Math.Sign(nextSlope)) return 0;

        var previousWeight = (2 * nextSpan) + previousSpan;
        var nextWeight = nextSpan + (2 * previousSpan);
        return (previousWeight + nextWeight) /
            ((previousWeight / previousSlope) + (nextWeight / nextSlope));
    }

    /// <summary>Cubic Hermite basis evaluated at <paramref name="ratio"/> in [0, 1].</summary>
    private static double EvaluateHermite(
        double startValue,
        double endValue,
        double startTangent,
        double endTangent,
        double span,
        double ratio)
    {
        var squared = ratio * ratio;
        var cubed = squared * ratio;
        var startWeight = (2 * cubed) - (3 * squared) + 1;
        var startTangentWeight = cubed - (2 * squared) + ratio;
        var endWeight = (-2 * cubed) + (3 * squared);
        var endTangentWeight = cubed - squared;
        return (startWeight * startValue) +
            (startTangentWeight * span * startTangent) +
            (endWeight * endValue) +
            (endTangentWeight * span * endTangent);
    }

    /// <summary>Resolves one curve for a local timestamp into a value the device can accept.</summary>
    public static CurveTarget Resolve(
        MonitorCurveSettings settings,
        CurveControlKind kind,
        CurveDeviceRange range,
        DateTimeOffset localTime)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(range);

        // The effective curve, not the manual one: with the automatic mode on and the channel ticked,
        // the generated curve is what the device must follow.
        var curve = settings.EffectiveCurve(kind);
        var timeMinutes = localTime.TimeOfDay.TotalMinutes;
        var sampled = Sample(curve.Points, timeMinutes, curve.BaseValue);

        if (!range.IsSupported)
        {
            return new CurveTarget(kind, false, timeMinutes, sampled, null, range.UnsupportedReason);
        }

        return new CurveTarget(kind, true, timeMinutes, sampled, ToWritable(kind, sampled, range));
    }

    /// <summary>
    /// Constrains a sampled value to what the monitor reported. Brightness is clamped and
    /// rounded into its reported range; color temperature is snapped to the nearest reported
    /// discrete option. Values are never invented when the option list is empty.
    /// </summary>
    public static uint ToWritable(CurveControlKind kind, double value, CurveDeviceRange range)
    {
        ArgumentNullException.ThrowIfNull(range);
        return kind == CurveControlKind.ColorTemperature
            ? NearestOption(range.DiscreteValues, value)
            : ClampContinuous(value, range);
    }

    /// <summary>Clamps a raw value for storage/display without converting it to a device unit.</summary>
    public static double ClampToRange(double value, CurveDeviceRange range)
    {
        ArgumentNullException.ThrowIfNull(range);
        if (!range.IsSupported) return double.IsFinite(value) ? value : range.CurrentValue;
        if (range.HasDiscreteValues) return NearestOption(range.DiscreteValues, value);
        return ClampContinuous(value, range);
    }

    /// <summary>Clamps an anchor list into the reported range, snapping discrete controls to options.</summary>
    public static IReadOnlyList<CurvePoint> ClampPoints(IReadOnlyList<CurvePoint> points, CurveDeviceRange range)
    {
        var normalized = Normalize(points);
        if (normalized.Count == 0) return normalized;

        var clamped = new List<CurvePoint>(normalized.Count);
        foreach (var point in normalized)
            clamped.Add(new CurvePoint(point.TimeMinutes, ClampToRange(point.Value, range)));
        return clamped;
    }

    /// <summary>
    /// Produces a storable curve definition: enabled flag, provenance and generation date preserved,
    /// values constrained to the reported range/options, and a base value that is usable while no
    /// anchor exists.
    /// </summary>
    public static CurveSettings Sanitize(CurveSettings? settings, CurveDeviceRange range, double fallbackBaseValue)
    {
        ArgumentNullException.ThrowIfNull(range);
        var isEnabled = settings?.IsEnabled ?? false;
        var baseCandidate = settings is not null && double.IsFinite(settings.BaseValue) ? settings.BaseValue : fallbackBaseValue;
        var points = ClampPoints(settings?.Points ?? Array.Empty<CurvePoint>(), range);
        var baseValue = points.Count == 0 ? ClampToRange(baseCandidate, range) : baseCandidate;
        return new CurveSettings(isEnabled, baseValue, points, settings?.Source ?? CurveSource.Manual, settings?.AutoGeneratedDate);
    }

    /// <summary>Finds the reported option closest to a sampled value; ties prefer the lower option.</summary>
    public static uint NearestOption(IReadOnlyList<uint> options, double value)
    {
        if (options.Count == 0) return 0;

        var best = options[0];
        var bestDistance = double.MaxValue;
        foreach (var option in options)
        {
            var distance = Math.Abs(option - value);
            var isCloser = distance < bestDistance - ValueEpsilon;
            var isTieWithLowerValue = Math.Abs(distance - bestDistance) <= ValueEpsilon && option < best;
            if (!isCloser && !isTieWithLowerValue) continue;
            best = option;
            bestDistance = distance;
        }

        return best;
    }

    /// <summary>
    /// Formats a local clock position as HH:mm for status text, anchor lists and diagnostics.
    ///
    /// The minute is folded into the daily domain rather than clamped: a solar event that belongs to
    /// the previous or the next local day is a legitimate wall-clock position, and clamping it to
    /// 00:00 or 23:59 would silently mislabel it. A value that rounds up to 1440 is midnight.
    /// </summary>
    public static string FormatClock(double timeMinutes)
    {
        var total = (int)Math.Round(NormalizeTime(timeMinutes), MidpointRounding.AwayFromZero);
        if (total >= MinutesPerDay) total = 0;
        return $"{total / 60:00}:{total % 60:00}";
    }

    private static uint ClampContinuous(double value, CurveDeviceRange range)
    {
        var minimum = Math.Max(0, range.Minimum);
        var maximum = Math.Max(minimum, range.Maximum);
        var clamped = Math.Clamp(double.IsFinite(value) ? value : minimum, minimum, maximum);
        var rounded = Math.Round(clamped, MidpointRounding.AwayFromZero);
        if (rounded <= 0) return 0;
        if (rounded >= uint.MaxValue) return uint.MaxValue;
        return (uint)rounded;
    }

    private static int FirstIndexGreaterThan(IReadOnlyList<CurvePoint> points, double time)
    {
        var low = 0;
        var high = points.Count;
        while (low < high)
        {
            var middle = low + ((high - low) / 2);
            if (points[middle].TimeMinutes <= time) low = middle + 1;
            else high = middle;
        }

        return low < points.Count ? low : -1;
    }
}