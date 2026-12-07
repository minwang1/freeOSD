using MonitorControl.Core.Models;

namespace MonitorControl.Core.Settings;

/// <summary>设置类别。决定 <see cref="SettingValue"/> 必须携带的值类型。</summary>
public enum SettingKind
{
    /// <summary>DDC/CI 的 VCP 特性，按 VCP 码区分。</summary>
    Vcp = 0,

    /// <summary>HDR 开关。</summary>
    Hdr = 1,

    /// <summary>RGB 增益（三通道原子值）。</summary>
    RgbGain = 2,

    /// <summary>ICC 配置文件。</summary>
    IccProfile = 3,

    /// <summary>显示模式（分辨率/刷新率等）。</summary>
    DisplayMode = 4
}

/// <summary>
/// 具体设置项标识，例如 <c>Vcp(0x10)</c>、HDR、RGB 增益、ICC 配置文件、显示模式。
/// 同一 <see cref="SettingId"/> 在不同显示器上互不影响。
///
/// RGB 增益是“完整三通道值”，因此只有一个 <c>SettingId.RgbGain</c>：
/// 结构上无法表达单通道键，也就不可能出现三个键各写一次整组增益的错误。
/// </summary>
public readonly record struct SettingId : IComparable<SettingId>
{
    private SettingId(SettingKind kind, byte vcpCode)
    {
        Kind = kind;
        VcpCode = vcpCode;
    }

    public SettingKind Kind { get; }

    /// <summary>VCP 码；非 VCP 设置固定为 0。</summary>
    public byte VcpCode { get; }

    public static SettingId Vcp(byte code) => new(SettingKind.Vcp, code);

    public static SettingId Hdr => new(SettingKind.Hdr, 0);

    /// <summary>RGB 增益（三通道一起仲裁、一起写入）。</summary>
    public static SettingId RgbGain => new(SettingKind.RgbGain, 0);

    public static SettingId IccProfile => new(SettingKind.IccProfile, 0);

    public static SettingId DisplayMode => new(SettingKind.DisplayMode, 0);

    /// <summary>该设置是否为给定 VCP 码集合中的某一项。</summary>
    public bool IsVcp(ReadOnlySpan<byte> codes) =>
        Kind == SettingKind.Vcp && codes.IndexOf(VcpCode) >= 0;

    public int CompareTo(SettingId other)
    {
        var byKind = Kind.CompareTo(other.Kind);
        if (byKind != 0) return byKind;
        return VcpCode.CompareTo(other.VcpCode);
    }

    public override string ToString() => Kind switch
    {
        SettingKind.Vcp => $"Vcp(0x{VcpCode:X2})",
        SettingKind.Hdr => "Hdr",
        SettingKind.RgbGain => "RgbGain",
        SettingKind.IccProfile => "IccProfile",
        SettingKind.DisplayMode => "DisplayMode",
        _ => Kind.ToString()
    };
}

/// <summary>仲裁键：显示器 + 设置项。</summary>
public readonly record struct SettingKey
{
    public SettingKey(MonitorId monitorId, SettingId settingId)
    {
        MonitorId = monitorId;
        SettingId = settingId;
    }

    public MonitorId MonitorId { get; }

    public SettingId SettingId { get; }

    public override string ToString() => $"{MonitorId.Value}/{SettingId}";
}