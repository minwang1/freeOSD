namespace MonitorControl.Core.Settings;

/// <summary>
/// 纯仲裁器：只做“同一 <see cref="SettingKey"/> 下谁胜出”的确定性计算，
/// 没有任何 I/O、锁或设备访问。输出覆盖在胜出之后应用，不参与优先级。
/// </summary>
public sealed class SettingArbitrator
{
    /// <summary>
    /// 在给定候选集合中解析胜出值与最终输出值。候选集合为空且没有覆盖时，
    /// 结果没有输出值（调用方不得写入）。
    /// </summary>
    public ResolvedSetting Resolve(
        SettingKey key,
        IReadOnlyDictionary<SettingSource, SettingValue> candidates,
        OutputOverride? outputOverride)
    {
        ArgumentNullException.ThrowIfNull(candidates);

        SettingSource? winner = null;
        SettingValue? target = null;
        var bestRank = int.MaxValue;

        foreach (var candidate in candidates)
        {
            var rank = SettingPriority.Rank(candidate.Key);
            if (rank >= bestRank) continue;
            bestRank = rank;
            winner = candidate.Key;
            target = candidate.Value;
        }

        return new ResolvedSetting(key, winner, target, outputOverride?.Value ?? target);
    }
}