namespace MonitorControl.Core.Settings;

/// <summary>
/// 设置来源。调用方只声明“我是谁”，永远不传优先级数字；优先级由
/// <see cref="SettingPriority"/> 独占，仲裁由 <see cref="SettingArbitrator"/> 完成。
///
/// 只有 <see cref="ApplicationAutomation"/> 与 <see cref="Curve"/> 是持续参与仲裁的
/// 自动化来源。<see cref="Manual"/> 是一次性命令的来源标签：手动操作直接调用写入器，
/// 不登记候选、不参与优先级，也不保留历史。
/// </summary>
public enum SettingSource
{
    /// <summary>用户手动操作（滑杆、开关、显式应用预设、HDR/ICC/RGB 按钮等）。一次性写入，不参与仲裁。</summary>
    Manual = 0,

    /// <summary>前台应用规则自动应用的预设。</summary>
    ApplicationAutomation = 1,

    /// <summary>曲线/自动亮度等按时间计算出的值。</summary>
    Curve = 2
}

/// <summary>
/// 优先级真源。数值越小优先级越高；新增来源只能在这里登记，
/// 任何调用方都不得自行比较或传递这些数值。
/// </summary>
public static class SettingPriority
{
    /// <summary>保留给“非活动显示器变暗”，本任务不实现；不得用于其它来源。</summary>
    public const int ReservedInactiveMonitorDimmingRank = 0;

    private const int ApplicationAutomationRank = 1;
    private const int CurveRank = 2;

    /// <summary>返回来源的优先级序号；未登记的来源视为编程错误。</summary>
    public static int Rank(SettingSource source) => source switch
    {
        SettingSource.ApplicationAutomation => ApplicationAutomationRank,
        SettingSource.Curve => CurveRank,
        SettingSource.Manual => throw new ArgumentOutOfRangeException(
            nameof(source), source, "手动来源是一次性命令，不参与仲裁。"),
        _ => throw new ArgumentOutOfRangeException(nameof(source), source, "未登记的设置来源。")
    };

    /// <summary>该来源是否持续参与仲裁（手动来源永远为 false）。</summary>
    public static bool IsArbitrationSource(SettingSource source) =>
        source is SettingSource.ApplicationAutomation or SettingSource.Curve;

    /// <summary>候选来源是否压过当前占位来源。</summary>
    public static bool Wins(SettingSource candidate, SettingSource incumbent) =>
        Rank(candidate) < Rank(incumbent);
}