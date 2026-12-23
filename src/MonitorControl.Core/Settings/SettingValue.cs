using MonitorControl.Core.Models;

namespace MonitorControl.Core.Settings;

/// <summary>设置值携带的类型标签。</summary>
public enum SettingValueKind
{
    /// <summary>设备原始值（VCP 原始码）。</summary>
    Raw = 0,

    /// <summary>百分比（0–100），由具体写入器映射为设备值。</summary>
    Percent = 1,

    /// <summary>开关。</summary>
    Toggle = 2,

    /// <summary>RGB 增益。</summary>
    RgbGain = 3,

    /// <summary>ICC 配置文件路径。</summary>
    ProfilePath = 4,

    /// <summary>显示模式。</summary>
    DisplayMode = 5
}

/// <summary>
/// RGB 增益（完整三通道值，作为单一原子设置仲裁与写入）。
/// <see cref="ProfileFileName"/> 是承载该增益的 ICC 文件名：<c>null</c> 表示由写入器取默认名。
/// <see cref="BaseProfilePath"/> 是生成基底文件的路径（来自色彩管理页的基底文件下拉；
/// 没有自动基底选择，必须由调用方提供；预设捕获的增益不带它，本字段不落盘）。
/// </summary>
public readonly record struct RgbGainValue(
    double RedPercent,
    double GreenPercent,
    double BluePercent,
    string? ProfileFileName = null,
    string? BaseProfilePath = null);

/// <summary>
/// 类型化设置值。对外只暴露与 <see cref="SettingId"/> 匹配的访问器，
/// 不存在 <c>object</c> 值契约；类型不匹配在发布候选时立即失败。
/// </summary>
public sealed record SettingValue
{
    private SettingValue(
        SettingValueKind kind,
        uint raw,
        double number,
        bool flag,
        string? text,
        RgbGainValue rgb,
        DisplayModePreference? displayMode)
    {
        Kind = kind;
        RawValue = raw;
        NumberValue = number;
        FlagValue = flag;
        TextValue = text;
        RgbValue = rgb;
        DisplayModeValue = displayMode;
    }

    public SettingValueKind Kind { get; }

    private uint RawValue { get; }

    private double NumberValue { get; }

    private bool FlagValue { get; }

    private string? TextValue { get; }

    private RgbGainValue RgbValue { get; }

    private DisplayModePreference? DisplayModeValue { get; }

    public static SettingValue Raw(uint value) => new(SettingValueKind.Raw, value, 0, false, null, default, null);

    public static SettingValue Percent(double value) =>
        new(SettingValueKind.Percent, 0, value, false, null, default, null);

    public static SettingValue Toggle(bool enabled) =>
        new(SettingValueKind.Toggle, 0, 0, enabled, null, default, null);

    public static SettingValue Rgb(RgbGainValue gain) =>
        new(SettingValueKind.RgbGain, 0, 0, false, null, gain, null);

    /// <summary>三通道增益是一个原子值，因此只有一个工厂方法，不接受单通道参数。</summary>
    public static SettingValue Rgb(double redPercent, double greenPercent, double bluePercent, string? profileFileName = null, string? baseProfilePath = null) =>
        new(SettingValueKind.RgbGain, 0, 0, false, null, new RgbGainValue(redPercent, greenPercent, bluePercent, profileFileName, baseProfilePath), null);

    public static SettingValue ProfilePath(string path) =>
        new(SettingValueKind.ProfilePath, 0, 0, false, path, default, null);

    public static SettingValue DisplayMode(DisplayModePreference mode) =>
        new(SettingValueKind.DisplayMode, 0, 0, false, null, default, mode);

    /// <summary>该值是否能用于给定设置项。</summary>
    public bool Matches(SettingId id) => id.Kind switch
    {
        // 亮度等 VCP 项既接受设备原始值，也接受百分比（自动变暗走百分比覆盖）。
        SettingKind.Vcp => Kind is SettingValueKind.Raw or SettingValueKind.Percent,
        SettingKind.Hdr => Kind == SettingValueKind.Toggle,
        SettingKind.RgbGain => Kind == SettingValueKind.RgbGain,
        SettingKind.IccProfile => Kind == SettingValueKind.ProfilePath,
        SettingKind.DisplayMode => Kind == SettingValueKind.DisplayMode,
        _ => false
    };

    public bool TryGetRaw(out uint value)
    {
        value = Kind == SettingValueKind.Raw ? RawValue : 0;
        return Kind == SettingValueKind.Raw;
    }

    public bool TryGetPercent(out double value)
    {
        value = Kind == SettingValueKind.Percent ? NumberValue : 0;
        return Kind == SettingValueKind.Percent;
    }

    public bool TryGetToggle(out bool value)
    {
        value = Kind == SettingValueKind.Toggle && FlagValue;
        return Kind == SettingValueKind.Toggle;
    }

    public bool TryGetRgbGain(out RgbGainValue value)
    {
        value = Kind == SettingValueKind.RgbGain ? RgbValue : default;
        return Kind == SettingValueKind.RgbGain;
    }

    public bool TryGetProfilePath(out string value)
    {
        value = Kind == SettingValueKind.ProfilePath ? TextValue! : "";
        return Kind == SettingValueKind.ProfilePath;
    }

    public bool TryGetDisplayMode(out DisplayModePreference value)
    {
        value = Kind == SettingValueKind.DisplayMode ? DisplayModeValue! : null!;
        return Kind == SettingValueKind.DisplayMode;
    }
}

/// <summary>
/// 输出覆盖：在胜出候选解析之后应用，绝不参与优先级比较。
/// 自动变暗等“不改基础目标、只改最终输出”的功能只能使用本类型。
/// </summary>
public sealed record OutputOverride
{
    private OutputOverride(SettingValue value) => Value = value;

    public SettingValue Value { get; }

    public static OutputOverride From(SettingValue value) => new(value);

    /// <summary>亮度百分比覆盖；最终设备值仍由亮度写入器映射。</summary>
    public static OutputOverride BrightnessPercent(double percent) =>
        new(SettingValue.Percent(percent));
}

/// <summary>
/// 仲裁结果：胜出来源、基础目标值、最终输出值。仅供 UI 与诊断展示；
/// 输出覆盖不会伪装成候选来源。
/// </summary>
public sealed record ResolvedSetting(
    SettingKey Key,
    SettingSource? WinnerSource,
    SettingValue? BaseTarget,
    SettingValue? OutputValue)
{
    public bool HasCandidate => WinnerSource is not null;

    public bool HasOutput => OutputValue is not null;

    /// <summary>最终输出是否被覆盖改写为与基础目标不同的值。</summary>
    public bool IsOverridden =>
        OutputValue is not null && (BaseTarget is null || !Equals(OutputValue, BaseTarget));
}

/// <summary>发布候选时值类型与设置项不匹配。</summary>
public sealed class SettingValueMismatchException : Exception
{
    public SettingValueMismatchException(SettingId settingId, SettingValue value)
        : base($"设置 {settingId} 不接受 {value.Kind} 类型的值。")
    {
        SettingId = settingId;
        Value = value;
    }

    public SettingId SettingId { get; }

    public SettingValue Value { get; }
}
