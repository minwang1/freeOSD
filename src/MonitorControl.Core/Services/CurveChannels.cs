using System;
using System.Collections.Generic;
using MonitorControl.Core.Models;

namespace MonitorControl.Core.Services;

/// <summary>
/// 一条曲线通道的全部“按通道不同”的事实：标题、VCP 代码、取值是否离散、配方取值范围与单位，
/// 以及三个把配方值/采样值换算成设备值的函数。
///
/// 存在的理由：通道维度此前散落在各处 <c>kind == CurveControlKind.X ? … : …</c> 的三元与 if/else 里，
/// 而 <see cref="CurveControlKind"/> 是封闭枚举——加第三个通道时那些分支不会编译失败，只会静默落进
/// <c>else</c>，把新通道当成亮度处理。改成一个一个通道一条描述符后，新增通道是“加数据”，
/// 调度、求值、能力映射、自动配方与界面都按 <see cref="CurveChannels.All"/> 循环。
/// </summary>
/// <param name="RequiresDeviceResolver">
/// 该通道的配方值能否在“没有设备码表”时换算成设备值。色温为 true：Kelvin 必须落到显示器上报的
/// 离散档位上，没有码表就没有安全的命名方式，只能不生成。
/// </param>
public sealed record CurveChannelDefinition(
    CurveControlKind Kind,
    string TitleZh,
    string TitleEn,
    byte? VcpCode,
    bool IsDiscrete,
    bool RequiresDeviceResolver,
    double RecipeMinimum,
    double RecipeMaximum,
    string RecipeUnit,
    Func<CurveAutoSettings, double> DayValue,
    Func<CurveAutoSettings, double> NightValue,
    Func<CurveAutoSettings, double, CurveAutoSettings> WithDayValue,
    Func<CurveAutoSettings, double, CurveAutoSettings> WithNightValue,
    Func<double, CurveDeviceRange, Func<double, uint>?, double> ToDeviceValue,
    Func<MonitorCapabilities, uint?, uint?, CurveDeviceRange> MapRange,
    CurveAutoBuildWarning UnavailableWarning);

/// <summary>
/// 全部曲线通道。顺序即界面顺序（亮度、对比度、色温），界面按 <see cref="All"/> 生成控件，
/// 因此这个顺序也是持久化文档里通道的书写顺序。
/// </summary>
public static class CurveChannels
{
    /// <summary>Lowest color temperature the recipe accepts, in Kelvin.</summary>
    public const double MinKelvin = 1000;

    /// <summary>Highest color temperature the recipe accepts, in Kelvin.</summary>
    public const double MaxKelvin = 20000;

    /// <summary>亮度：连续量，百分比配方映射到显示器上报的 [Minimum, Maximum]。</summary>
    public static CurveChannelDefinition Brightness { get; } = new(
        CurveControlKind.Brightness,
        TitleZh: "亮度",
        TitleEn: "Brightness",
        CurveCapabilityMapper.BrightnessVcpCode,
        IsDiscrete: false,
        RequiresDeviceResolver: false,
        RecipeMinimum: 0,
        RecipeMaximum: 100,
        RecipeUnit: "%",
        DayValue: recipe => recipe.DayBrightnessPercent,
        NightValue: recipe => recipe.NightBrightnessPercent,
        WithDayValue: (recipe, value) => recipe with { DayBrightnessPercent = value },
        WithNightValue: (recipe, value) => recipe with { NightBrightnessPercent = value },
        ToDeviceValue: (value, range, _) => PercentValue(value, range),
        MapRange: CurveCapabilityMapper.Brightness,
        UnavailableWarning: CurveAutoBuildWarning.Unsupported);

    /// <summary>对比度：与亮度同型的连续百分比通道，只是 VCP 代码与配方字段不同。</summary>
    public static CurveChannelDefinition Contrast { get; } = new(
        CurveControlKind.Contrast,
        TitleZh: "对比度",
        TitleEn: "Contrast",
        CurveCapabilityMapper.ContrastVcpCode,
        IsDiscrete: false,
        RequiresDeviceResolver: false,
        RecipeMinimum: 0,
        RecipeMaximum: 100,
        RecipeUnit: "%",
        DayValue: recipe => recipe.DayContrastPercent,
        NightValue: recipe => recipe.NightContrastPercent,
        WithDayValue: (recipe, value) => recipe with { DayContrastPercent = value },
        WithNightValue: (recipe, value) => recipe with { NightContrastPercent = value },
        ToDeviceValue: (value, range, _) => PercentValue(value, range),
        MapRange: CurveCapabilityMapper.Contrast,
        UnavailableWarning: CurveAutoBuildWarning.Unsupported);

    /// <summary>色温：离散档位，Kelvin 配方必须解析到显示器上报的枚举值。</summary>
    public static CurveChannelDefinition ColorTemperature { get; } = new(
        CurveControlKind.ColorTemperature,
        TitleZh: "色温",
        TitleEn: "Color Temperature",
        CurveCapabilityMapper.ColorTemperatureVcpCode,
        IsDiscrete: true,
        RequiresDeviceResolver: true,
        RecipeMinimum: MinKelvin,
        RecipeMaximum: MaxKelvin,
        RecipeUnit: "K",
        DayValue: recipe => recipe.DayColorTemperatureKelvin,
        NightValue: recipe => recipe.NightColorTemperatureKelvin,
        WithDayValue: (recipe, value) => recipe with { DayColorTemperatureKelvin = value },
        WithNightValue: (recipe, value) => recipe with { NightColorTemperatureKelvin = value },
        ToDeviceValue: (kelvin, _, resolver) => ResolveKelvin(kelvin, resolver),
        // 色温的可选值是显示器上报的枚举列表，与 reportedMaximum 无关；亮度才需要它兜底。
        MapRange: (capabilities, currentValue, _) => CurveCapabilityMapper.ColorTemperature(capabilities, currentValue),
        UnavailableWarning: CurveAutoBuildWarning.ColorTemperatureUnavailable);

    /// <summary>界面顺序的全部通道。</summary>
    public static IReadOnlyList<CurveChannelDefinition> All { get; } = new[] { Brightness, Contrast, ColorTemperature };

    private static readonly Dictionary<CurveControlKind, CurveChannelDefinition> ByKind = BuildIndex();

    /// <summary>按通道取描述符；未登记的枚举值属于调用方错误，直接抛出而不是回落到某个通道。</summary>
    public static CurveChannelDefinition Get(CurveControlKind kind) =>
        ByKind.TryGetValue(kind, out var definition)
            ? definition
            : throw new ArgumentOutOfRangeException(nameof(kind), kind, "未登记的曲线通道。");

    /// <summary>
    /// 按 VCP 代码找通道。界面与调度器收到的都是"某次 0x10 写入"，需要反查是哪条曲线；未知代码
    /// （音量等）返回 null，调用方据此忽略即可。
    /// </summary>
    public static CurveChannelDefinition? FromVcpCode(byte code)
    {
        foreach (var definition in All)
        {
            if (definition.VcpCode == code) return definition;
        }

        return null;
    }

    private static Dictionary<CurveControlKind, CurveChannelDefinition> BuildIndex()
    {
        var index = new Dictionary<CurveControlKind, CurveChannelDefinition>(All.Count);
        foreach (var definition in All) index[definition.Kind] = definition;
        return index;
    }

    /// <summary>
    /// 把配方百分比映射到设备单位；量化与取整留给写入阶段，和拖出来的锚点完全一致。
    /// 亮度与对比度都是"0–100% 映射到上报区间"的连续量，共用这一个实现。
    /// </summary>
    private static double PercentValue(double percent, CurveDeviceRange range)
    {
        var constrained = Math.Clamp(double.IsFinite(percent) ? percent : 0, 0, 100);
        var minimum = Math.Max(0, range.Minimum);
        var maximum = Math.Max(minimum, range.Maximum);
        return minimum + (constrained / 100.0) * (maximum - minimum);
    }

    /// <summary>Kelvin 必须落到码表给出的档位上；没有码表就没有安全的命名方式。</summary>
    private static double ResolveKelvin(double kelvin, Func<double, uint>? resolver)
    {
        if (resolver is null) throw new InvalidOperationException("色温曲线需要 Kelvin 解析器。");
        if (!double.IsFinite(kelvin) || kelvin <= 0)
            throw new ArgumentOutOfRangeException(nameof(kelvin), kelvin, "色温必须是正的 Kelvin 值。");
        return resolver(kelvin);
    }
}