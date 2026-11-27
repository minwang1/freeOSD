using System;
using System.Collections.Generic;
using System.Globalization;
using MonitorControl.Core.Models;
using MonitorControl.Core.Services;

namespace MonitorControl.Core.Tests;

/// <summary>
/// Hardware-independent checks for curve evaluation and the automatic builder's failure reporting.
///
/// The spline is checked where a wrong answer would be invisible in a screenshot: overshoot, midnight
/// continuity, and the cap that thins a hostile document. The builder is checked on the one branch the
/// UI depends on and a screenshot cannot show — a curve that is refused must say <em>why</em>, because
/// the owner turns that warning into the sentence the user reads.
/// </summary>
internal static class CurveEvaluatorTests
{
    private const double Tolerance = 1e-6;

    private static readonly DateOnly Date = new(2026, 3, 20);

    private static TimeZoneInfo Zone(string id) => TimeZoneInfo.FindSystemTimeZoneById(id);

    private static CurveDeviceRange BrightnessRange(double maximum = 100.0) =>
        new(CurveControlKind.Brightness, true, 0.0, maximum, maximum, Array.Empty<uint>());

    private static CurveDeviceRange TemperatureRange() =>
        new(
            CurveControlKind.ColorTemperature,
            true,
            5000.0,
            6500.0,
            6500.0,
            new uint[] { 5000u, 5500u, 6000u, 6500u });

    private static CurveAutoSettings Recipe() => new();

    private static SolarDay Solar(double latitude = 39.9042, double longitude = 116.4074, string zone = "Asia/Shanghai")
        => SolarCalculator.Compute(Date, latitude, longitude, Zone(zone));

    // ---------------------------------------------------------------- sampling

    /// <summary>
    /// A generated curve has to be usable at every minute of the day, including both edges, and must
    /// stay between its own anchors: a spline that overshoots would push the display past the value
    /// the user configured, which is exactly what the shape-preserving choice exists to prevent.
    /// </summary>
    public static void SampledCurveStaysBetweenItsAnchors()
    {
        var points = CurveAutoBuilder.Build(Recipe(), CurveChannels.Brightness, BrightnessRange(), Solar()).Points;
        Check.True(points.Count > 2, "The generated curve must have more than two anchors.");

        for (var minute = 0.0; minute < CurveEvaluator.MinutesPerDay; minute += 1.0)
        {
            var value = CurveEvaluator.Sample(points, minute, 0.0);
            Check.InRange(value, 15.0 - Tolerance, 80.0 + Tolerance);
        }
    }

    /// <summary>
    /// The curve is periodic, so the value just before midnight must continue the segment that wraps in
    /// from the last anchor — not fall back to the base value, and not flatten at the day's first anchor.
    /// </summary>
    public static void SamplingWrapsAcrossMidnight()
    {
        var points = new List<CurvePoint>
        {
            new(120.0, 20.0),
            new(720.0, 80.0),
            new(1320.0, 20.0)
        };

        var justBeforeMidnight = CurveEvaluator.Sample(points, 1439.0, -1.0);
        var midnight = CurveEvaluator.Sample(points, 0.0, -1.0);
        Check.True(justBeforeMidnight > 0.0, $"Minute 1439 sampled the fallback ({justBeforeMidnight}).");
        Check.Equal(midnight, justBeforeMidnight, 0.5);

        // Both edges belong to the same wrapped segment, so neither may equal the fallback sentinel.
        Check.True(midnight > 0.0, "Midnight sampled the fallback instead of the wrapped segment.");
    }

    /// <summary>
    /// A document with far more anchors than the cap is thinned deterministically: the same input
    /// always produces the same list, the endpoints survive, and the result is inside the cap.
    /// </summary>
    public static void ThinningIsDeterministicAndKeepsEndpoints()
    {
        var crowded = new List<CurvePoint>();
        for (var minute = 0; minute < 600; minute++)
            crowded.Add(new CurvePoint(minute * 2.0, minute % 7));

        var first = CurveEvaluator.Normalize(crowded);
        var second = CurveEvaluator.Normalize(crowded);

        Check.Equal(CurveEvaluator.MaxPoints, first.Count);
        Check.Equal(first.Count, second.Count);
        for (var index = 0; index < first.Count; index++)
        {
            Check.Equal(first[index].TimeMinutes, second[index].TimeMinutes);
            Check.Equal(first[index].Value, second[index].Value);
        }

        Check.Equal(crowded[0].TimeMinutes, first[0].TimeMinutes);
        Check.Equal(crowded[^1].TimeMinutes, first[^1].TimeMinutes);
    }

    /// <summary>A value outside the reported range is clamped and rounded for the device, never passed through.</summary>
    public static void WritableValuesAreClampedToTheReportedRange()
    {
        var range = BrightnessRange(70.0);

        Check.Equal(0u, CurveEvaluator.ToWritable(CurveControlKind.Brightness, -12.0, range));
        Check.Equal(70u, CurveEvaluator.ToWritable(CurveControlKind.Brightness, 400.0, range));
        Check.Equal(35u, CurveEvaluator.ToWritable(CurveControlKind.Brightness, 35.4, range));
    }

    /// <summary>A sampled color temperature is snapped to a reported preset, and ties prefer the lower one.</summary>
    public static void ColorTemperatureSnapsToReportedPresets()
    {
        var range = TemperatureRange();

        Check.Equal(5000u, CurveEvaluator.ToWritable(CurveControlKind.ColorTemperature, 4800.0, range));
        Check.Equal(5500u, CurveEvaluator.ToWritable(CurveControlKind.ColorTemperature, 5750.0, range));
        Check.Equal(6500u, CurveEvaluator.ToWritable(CurveControlKind.ColorTemperature, 9000.0, range));
    }

    // ---------------------------------------------------------------- automatic builder

    /// <summary>
    /// A channel the display does not offer must be reported as <see cref="CurveAutoBuildWarning.Unsupported"/>
    /// with no anchors, because the owner uses the warning to explain the skip.
    /// </summary>
    public static void UnsupportedChannelIsReportedNotBuilt()
    {
        var unsupported = new CurveDeviceRange(
            CurveControlKind.Brightness, false, 0, 0, 0, Array.Empty<uint>(), "no control");

        var result = CurveAutoBuilder.Build(Recipe(), CurveChannels.Brightness, unsupported, Solar());

        Check.Equal(CurveAutoBuildWarning.Unsupported, result.Warning);
        Check.Equal(0, result.Points.Count);
    }

    /// <summary>
    /// Color temperature without a resolvable Kelvin code must be reported as unavailable rather than
    /// silently built from an invented temperature: the code is what gets written to the display.
    /// </summary>
    public static void ColorTemperatureWithoutKelvinCodesIsUnavailable()
    {
        var result = CurveAutoBuilder.Build(
            Recipe(), CurveChannels.ColorTemperature, TemperatureRange(), Solar(), kelvinResolver: null);

        Check.Equal(CurveAutoBuildWarning.ColorTemperatureUnavailable, result.Warning);
        Check.Equal(0, result.Points.Count);

        // The brightness channel of the same recipe is unaffected by the temperature failure.
        var brightness = CurveAutoBuilder.Build(Recipe(), CurveChannels.Brightness, BrightnessRange(), Solar());
        Check.Equal(CurveAutoBuildWarning.None, brightness.Warning);
        Check.True(brightness.Points.Count > 0, "Brightness must still be generated.");
    }

    /// <summary>A successful build reports no warning, so the owner's status line only mentions real skips.</summary>
    public static void SuccessfulBuildCarriesNoWarning()
    {
        var result = CurveAutoBuilder.Build(Recipe(), CurveChannels.Brightness, BrightnessRange(), Solar());
        Check.Equal(CurveAutoBuildWarning.None, result.Warning);
        Check.True(result.Points.Count > 0, "A normal day must produce anchors.");
    }

    /// <summary>The Kelvin resolver is consulted for both day and night, so both ends of the ramp are real presets.</summary>
    public static void ColorTemperatureUsesTheResolverForBothEnds()
    {
        var requested = new List<double>();
        var range = TemperatureRange();

        var result = CurveAutoBuilder.Build(
            Recipe(),
            CurveChannels.ColorTemperature,
            range,
            Solar(),
            kelvin =>
            {
                requested.Add(kelvin);
                return kelvin >= 6000 ? 6500u : 4000u;
            });

        Check.Equal(CurveAutoBuildWarning.None, result.Warning);
        Check.Equal(2, requested.Count);
        Check.InRange(requested[0], 1000.0, 20000.0);
        Check.InRange(requested[1], 1000.0, 20000.0);

        foreach (var point in result.Points)
            Check.True(point.Value is 6500.0 or 4000.0, $"Anchor value {point.Value} is not a resolved preset.");
    }

    // ---------------------------------------------------------------- contrast channel

    /// <summary>
    /// 对比度必须是与亮度同型的连续百分比通道（VCP 0x12、不需要设备码表），并且界面顺序排在亮度与色温之间：
    /// 界面按 <see cref="CurveChannels.All"/> 的顺序生成，"对比度在亮度下方"完全由这个顺序决定。
    /// </summary>
    public static void ContrastIsRegisteredAsAContinuousPercentChannel()
    {
        var contrast = CurveChannels.Contrast;

        Check.Equal(CurveControlKind.Contrast, contrast.Kind);
        Check.Equal(false, contrast.IsDiscrete);
        Check.Equal(false, contrast.RequiresDeviceResolver);
        Check.Equal(0.0, contrast.RecipeMinimum);
        Check.Equal(100.0, contrast.RecipeMaximum);
        Check.Equal("%", contrast.RecipeUnit);
        Check.Equal(CurveCapabilityMapper.ContrastVcpCode, contrast.VcpCode);

        Check.Equal(3, CurveChannels.All.Count);
        Check.Equal(CurveControlKind.Brightness, CurveChannels.All[0].Kind);
        Check.Equal(CurveControlKind.Contrast, CurveChannels.All[1].Kind);
        Check.Equal(CurveControlKind.ColorTemperature, CurveChannels.All[2].Kind);

        Check.Equal(CurveControlKind.Contrast, CurveChannels.FromVcpCode(0x12)!.Kind);
    }

    /// <summary>
    /// 配方百分比按通道上报区间线性映射：70% 的白天对比度在 0–80 的显示器上是 56 而不是 70，
    /// 越界采样值仍然夹到区间端点，绝不写进设备。
    /// </summary>
    public static void ContrastRecipePercentsMapOntoTheReportedRange()
    {
        var range = new CurveDeviceRange(
            CurveControlKind.Contrast, true, 0.0, 80.0, 80.0, Array.Empty<uint>());

        var result = CurveAutoBuilder.Build(Recipe(), CurveChannels.Contrast, range, Solar());

        Check.Equal(CurveAutoBuildWarning.None, result.Warning);
        Check.True(result.Points.Count > 2, "A normal day must produce contrast anchors.");
        foreach (var point in result.Points)
            Check.InRange(point.Value, 40.0 - Tolerance, 56.0 + Tolerance);

        Check.Equal(0u, CurveEvaluator.ToWritable(CurveControlKind.Contrast, -12.0, range));
        Check.Equal(80u, CurveEvaluator.ToWritable(CurveControlKind.Contrast, 400.0, range));
    }

    /// <summary>
    /// 能力映射走 VCP 0x12：只有显示器声明了可写对比度才生成曲线；"读不到能力表"和"声明了但没有最大值"
    /// 都必须报成不可用并说明原因，否则界面会把"不知道"显示成"不支持"。
    /// </summary>
    public static void ContrastCapabilitiesAreMappedFromVcp0x12()
    {
        var supported = new MonitorCapabilities(new[]
        {
            new VcpFeature(0x10, "Brightness", VcpFeatureKind.Continuous, 100),
            new VcpFeature(0x12, "Contrast", VcpFeatureKind.Continuous, 100)
        });

        var mapped = CurveChannels.Contrast.MapRange(supported, 50, null);
        Check.Equal(CurveControlKind.Contrast, mapped.Kind);
        Check.True(mapped.IsSupported, "An advertised writable contrast feature must be supported.");
        Check.Equal(0.0, mapped.Minimum);
        Check.Equal(100.0, mapped.Maximum);
        Check.Equal(50u, mapped.CurrentValue);
        Check.True(mapped.HasCapabilityData, "A parsed feature list is capability data.");

        var missing = CurveChannels.Contrast.MapRange(
            new MonitorCapabilities(new[] { new VcpFeature(0x10, "Brightness", VcpFeatureKind.Continuous, 100) }),
            50,
            null);
        Check.Equal(false, missing.IsSupported);
        Check.True(
            missing.UnsupportedReason!.Contains("0x12"),
            "The reason must name the VCP code the display does not advertise.");

        var unreadable = CurveChannels.Contrast.MapRange(
            new MonitorCapabilities(Array.Empty<VcpFeature>()), 50, null);
        Check.Equal(false, unreadable.IsSupported);
        Check.Equal(false, unreadable.HasCapabilityData);

        var noMaximum = CurveChannels.Contrast.MapRange(
            new MonitorCapabilities(new[] { new VcpFeature(0x12, "Contrast", VcpFeatureKind.Continuous, null) }),
            50,
            null);
        Check.Equal(false, noMaximum.IsSupported);
        Check.True(
            noMaximum.UnsupportedReason!.Contains("maximum"),
            "A missing maximum must be reported as a missing maximum.");
    }

    // ---------------------------------------------------------------- load failure classification

    /// <summary>
    /// Only a damaged document may be replaced. A newer schema, an older one, and another monitor's
    /// document are all intact, and a file that could not be opened is unknown — offering a rebuild for
    /// any of them would let the app delete data it merely failed to understand.
    /// </summary>
    public static void OnlyDamagedDocumentsMayBeRebuilt()
    {
        foreach (var failure in new[]
                 {
                     CurveLoadFailure.Damaged,
                     CurveLoadFailure.Unsupported,
                     CurveLoadFailure.Unreadable,
                     CurveLoadFailure.None
                 })
        {
            var result = CurveLoadResult.Failed("test", failure);
            var expected = failure == CurveLoadFailure.Damaged;
            Check.True(
                result.CanRebuild == expected,
                $"CanRebuild must be {expected} for {failure}, but was {result.CanRebuild}.");
        }
    }
}
