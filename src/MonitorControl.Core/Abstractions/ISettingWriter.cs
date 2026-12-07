using MonitorControl.Core.Settings;

namespace MonitorControl.Core.Abstractions;

/// <summary>单次写入的结果类别。</summary>
public enum SettingWriteOutcome
{
    /// <summary>已写入设备。</summary>
    Applied = 0,

    /// <summary>最终值与此前已应用的值相同，未产生设备写入。</summary>
    Unchanged = 1,

    /// <summary>没有写入：该来源被更高优先级来源压住。</summary>
    Masked = 2,

    /// <summary>没有写入：不存在任何有效候选。</summary>
    NoCandidate = 3,

    /// <summary>写入失败或读回校验未通过；调用方不得当成成功。</summary>
    Failed = 4
}

/// <summary>单次写入结果。</summary>
public sealed record SettingWriteResult(
    SettingWriteOutcome Outcome,
    string? Message = null,
    SettingValue? AppliedValue = null)
{
    public bool Succeeded => Outcome is SettingWriteOutcome.Applied or SettingWriteOutcome.Unchanged;

    public static SettingWriteResult Applied(SettingValue? value = null) =>
        new(SettingWriteOutcome.Applied, null, value);

    public static SettingWriteResult Unchanged() => new(SettingWriteOutcome.Unchanged);

    public static SettingWriteResult Masked(string message) => new(SettingWriteOutcome.Masked, message);

    public static SettingWriteResult NoCandidate() => new(SettingWriteOutcome.NoCandidate, "没有可用的设置候选。");

    public static SettingWriteResult Failed(string message) => new(SettingWriteOutcome.Failed, message);
}

/// <summary>
/// 单类设置的写入器。自动化写入由设置协调器统一调度；手动命令是一次性直写，
/// 由调用方在现有显示器串行化边界内直接调用。写入器不得自行做来源优先级判断。
/// </summary>
public interface ISettingWriter
{
    /// <summary>该写入器负责的设置类别。</summary>
    SettingKind Kind { get; }

    /// <summary>
    /// 执行一次写入。<paramref name="source"/> 只用于区分手动直写与自动化执行细节
    /// （例如显示模式是否自动确认），不参与任何优先级判断。
    /// </summary>
    Task<SettingWriteResult> WriteAsync(
        SettingKey key,
        SettingSource source,
        SettingValue value,
        CancellationToken cancellationToken = default);
}

/// <summary>按设置类别分发到具体写入器。</summary>
public interface ISettingWriteDispatcher
{
    Task<SettingWriteResult> DispatchAsync(
        SettingKey key,
        SettingSource source,
        SettingValue value,
        CancellationToken cancellationToken = default);
}