using System.Collections.Concurrent;
using MonitorControl.Core.Abstractions;
using MonitorControl.Core.Models;

namespace MonitorControl.Core.Settings;

/// <summary>一条来源候选。</summary>
public sealed record SettingCandidate(SettingKey Key, SettingValue Value);

/// <summary>
/// 设置协调器：保存各自动化来源候选与输出覆盖，做确定性仲裁，并保证同一
/// <see cref="SettingKey"/> 的写入串行化。
///
/// 设计约束（docs/setting-ownership-implementation-plan.md）：
/// - 只有 <see cref="SettingSource.ApplicationAutomation"/> 与 <see cref="SettingSource.Curve"/>
///   能登记候选；手动命令走 <see cref="SubmitManualAsync"/>，一次性写入且永不进入仲裁。
/// - 只有仲裁器拥有优先级，本类不比较来源，也不接受优先级参数。
/// - 输出覆盖在胜出解析之后应用，永远不参与优先级。
/// - 每个键一把锁；锁内先解析再写入，因此旧目标的排队写入不可能覆盖新目标。
/// - 本类不引入第二把设备锁：具体写入器复用既有的每显示器门禁。
/// </summary>
public sealed class SettingCoordinator
{
    private readonly SettingArbitrator _arbitrator = new();
    private readonly ISettingWriteDispatcher _dispatcher;
    private readonly ConcurrentDictionary<SettingKey, ConcurrentDictionary<SettingSource, SettingValue>> _candidates = new();
    private readonly ConcurrentDictionary<SettingKey, OutputOverride> _overrides = new();
    private readonly ConcurrentDictionary<SettingKey, SettingValue> _applied = new();
    private readonly ConcurrentDictionary<SettingKey, ResolvedSetting> _resolved = new();
    private readonly ConcurrentDictionary<SettingKey, SemaphoreSlim> _gates = new();

    public SettingCoordinator(ISettingWriteDispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        _dispatcher = dispatcher;
    }

    /// <summary>每次仲裁结果变化都会触发，供 UI 与诊断展示。</summary>
    public event EventHandler<ResolvedSetting>? Resolved;

    /// <summary>当前仲裁结果快照（只读视图）。</summary>
    public IReadOnlyDictionary<SettingKey, ResolvedSetting> ResolvedSnapshot => _resolved;

    public bool TryGetResolved(SettingKey key, out ResolvedSetting resolved) =>
        _resolved.TryGetValue(key, out resolved!);

    /// <summary>读取某来源当前候选值；用于显示模式批量替换时保留此前已确认的值。</summary>
    public bool TryGetCandidate(SettingKey key, SettingSource source, out SettingValue value)
    {
        value = null!;
        return _candidates.TryGetValue(key, out var bucket) && bucket.TryGetValue(source, out value!);
    }

    /// <summary>发布（或覆盖）某自动化来源在该键上的候选值。</summary>
    public Task<SettingWriteResult> PublishCandidateAsync(
        SettingKey key,
        SettingSource source,
        SettingValue value,
        CancellationToken cancellationToken = default) =>
        SubmitAsync(key, source, value, cancellationToken);

    /// <summary>
    /// 一次性手动写入：直接调用已注册写入器，不登记候选、不参与仲裁、不保留历史。
    /// 写入后无论结果如何都作废该键的“已应用值”缓存，确保下一次自动化刷新即使目标值
    /// 与上一次自动化目标相同也会重新下发，不会被误判为 Unchanged。
    /// </summary>
    public async Task<SettingWriteResult> SubmitManualAsync(
        SettingKey key,
        SettingValue value,
        CancellationToken cancellationToken = default)
    {
        Validate(key, value);

        var gate = _gates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var result = await _dispatcher
                .DispatchAsync(key, SettingSource.Manual, value, cancellationToken)
                .ConfigureAwait(false);

            // 手动命令可能已经改变设备值；缓存必须失效，下一次自动化刷新要重新写入。
            _applied.TryRemove(key, out _);
            return result;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// 作废某键的“已应用值”缓存，不写设备。用于手动命令绕过写入器直接改变设备后
    /// （例如恢复原 ICC 配置文件），让下一次自动化刷新重新下发即使目标值未变。
    /// </summary>
    public async Task InvalidateAppliedValueAsync(
        SettingKey key,
        CancellationToken cancellationToken = default)
    {
        var gate = _gates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _applied.TryRemove(key, out _);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>撤销某自动化来源在该键上的候选；胜出者随之重新仲裁。</summary>
    public Task<SettingWriteResult> RemoveCandidateAsync(
        SettingKey key,
        SettingSource source,
        CancellationToken cancellationToken = default)
    {
        EnsureArbitrationSource(source);
        if (_candidates.TryGetValue(key, out var bucket))
        {
            bucket.TryRemove(source, out _);
        }

        return ReconcileAsync(key, cancellationToken);
    }

    /// <summary>
    /// 撤销某来源在全部显示器上的候选（例如关闭前台应用自动化，或规则不再命中且没有默认预设）。
    /// 逐个键复用 <see cref="RemoveCandidateAsync"/>，因此每个键都会重新仲裁并应用下一个有效来源；
    /// 返回被撤销的键，便于调用方汇报。
    /// </summary>
    public async Task<IReadOnlyList<SettingKey>> RemoveSourceCandidatesAsync(
        SettingSource source,
        CancellationToken cancellationToken = default)
    {
        EnsureArbitrationSource(source);
        var removed = new List<SettingKey>();

        foreach (var pair in _candidates.ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!pair.Value.ContainsKey(source)) continue;

            pair.Value.TryRemove(source, out _);
            removed.Add(pair.Key);
            await ReconcileAsync(pair.Key, cancellationToken).ConfigureAwait(false);
        }

        return removed;
    }

    /// <summary>
    /// 整体替换某自动化来源在这台显示器上的一组候选：列表中没有的旧键会被撤销，
    /// 因而预设切换不会残留上一预设的字段。只对该来源值真正变化的键重新仲裁；
    /// 未变化的键直接返回 Unchanged，不产生多余的设备写入。
    /// 返回每个受影响键的写入结果，便于调用方逐字段汇报失败原因。
    /// </summary>
    public async Task<IReadOnlyDictionary<SettingKey, SettingWriteResult>> ReplaceSourceCandidatesAsync(
        MonitorId monitorId,
        SettingSource source,
        IReadOnlyList<SettingCandidate> candidates,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        EnsureArbitrationSource(source);

        var keep = new HashSet<SettingKey>(candidates.Select(candidate => candidate.Key));
        var affected = new List<SettingKey>();
        var results = new Dictionary<SettingKey, SettingWriteResult>(candidates.Count);
        // 该来源此前已确认的候选值：显示模式试用被取消、超时回滚或失败时，必须回到这个值，
        // 而不是把一条从未生效的新候选留在仲裁里继续压住其它来源。
        var previous = new Dictionary<SettingKey, SettingValue>(candidates.Count);

        foreach (var pair in _candidates)
        {
            var key = pair.Key;
            if (!key.MonitorId.Equals(monitorId)) continue;
            if (!pair.Value.ContainsKey(source)) continue;
            if (keep.Contains(key)) continue;

            previous[key] = pair.Value[source];
            pair.Value.TryRemove(source, out _);
            affected.Add(key);
        }

        foreach (var candidate in candidates)
        {
            Validate(candidate.Key, candidate.Value);
            var bucket = _candidates.GetOrAdd(candidate.Key, _ => new ConcurrentDictionary<SettingSource, SettingValue>());
            if (bucket.TryGetValue(source, out var prior))
            {
                previous[candidate.Key] = prior;
                if (prior.Equals(candidate.Value))
                {
                    // 值没有变化：保留候选，但不重新仲裁，也不写设备。
                    results[candidate.Key] = SettingWriteResult.Unchanged();
                    continue;
                }
            }

            bucket[source] = candidate.Value;
            affected.Add(candidate.Key);
        }

        foreach (var key in affected.Distinct())
        {
            var result = await ReconcileAsync(key, cancellationToken).ConfigureAwait(false);

            // 与单键发布保持一致：本次来源不是胜出者时如实报告被压住，不得当成成功。
            // 仅对本次提交的键做此判断；被撤销的旧键只是顺带重新仲裁，结果仅供参考。
            if (keep.Contains(key)
                && result.Outcome != SettingWriteOutcome.Failed
                && (!TryGetResolved(key, out var resolved) || resolved.WinnerSource != source))
            {
                var winner = TryGetResolved(key, out var current) ? current.WinnerSource?.ToString() ?? "无" : "无";
                result = SettingWriteResult.Masked($"已被 {winner} 压住，未写入。");
            }

            results[key] = result;
        }

        // 试用失败（取消、超时回滚、失败）不能把新候选留在仲裁里：该来源此前有已确认值就恢复它，
        // 原本没有候选就撤销新候选。失败结果本身照原样返回，调用方仍会看到这次没生效。
        foreach (var key in affected.Distinct())
        {
            if (!keep.Contains(key)) continue;
            if (!results.TryGetValue(key, out var result) || result.Outcome != SettingWriteOutcome.Failed) continue;

            if (previous.TryGetValue(key, out var prior))
            {
                _candidates
                    .GetOrAdd(key, _ => new ConcurrentDictionary<SettingSource, SettingValue>())[source] = prior;
            }
            else if (_candidates.TryGetValue(key, out var bucket))
            {
                bucket.TryRemove(source, out _);
            }

            // 回滚是一次修复，必须走完：这里不再观察取消令牌，否则取消会把"恢复旧值"打断在半路。
            await ReconcileAsync(key, CancellationToken.None).ConfigureAwait(false);
        }

        return results;
    }

    /// <summary>
    /// 撤销某来源在<strong>单台显示器</strong>上的候选（例如曲线关闭/暂停/任务失效后撤销该显示器的 Curve 候选）。
    /// 逐个键复用 <see cref="RemoveCandidateAsync"/>，因此每个键都会重新仲裁并应用下一个有效来源；
    /// 返回被撤销的键。撤销只动这一台显示器，其它显示器的同来源候选不受影响。
    /// </summary>
    public async Task<IReadOnlyList<SettingKey>> RemoveSourceCandidatesAsync(
        MonitorId monitorId,
        SettingSource source,
        CancellationToken cancellationToken = default)
    {
        EnsureArbitrationSource(source);
        var removed = new List<SettingKey>();

        foreach (var pair in _candidates.ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!pair.Key.MonitorId.Equals(monitorId)) continue;
            if (!pair.Value.ContainsKey(source)) continue;

            pair.Value.TryRemove(source, out _);
            removed.Add(pair.Key);
            await ReconcileAsync(pair.Key, cancellationToken).ConfigureAwait(false);
        }

        return removed;
    }

    /// <summary>设置输出覆盖（例如自动变暗），在胜出之后生效。</summary>
    public Task<SettingWriteResult> SetOutputOverrideAsync(
        SettingKey key,
        OutputOverride outputOverride,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(outputOverride);
        if (!outputOverride.Value.Matches(key.SettingId))
        {
            throw new SettingValueMismatchException(key.SettingId, outputOverride.Value);
        }

        _overrides[key] = outputOverride;
        return ReconcileAsync(key, cancellationToken);
    }

    /// <summary>清除输出覆盖，回落到基础目标值。</summary>
    public Task<SettingWriteResult> ClearOutputOverrideAsync(
        SettingKey key,
        CancellationToken cancellationToken = default)
    {
        _overrides.TryRemove(key, out _);
        return ReconcileAsync(key, cancellationToken);
    }

    private async Task<SettingWriteResult> SubmitAsync(
        SettingKey key,
        SettingSource source,
        SettingValue value,
        CancellationToken cancellationToken)
    {
        EnsureArbitrationSource(source);
        Validate(key, value);
        var bucket = _candidates.GetOrAdd(key, _ => new ConcurrentDictionary<SettingSource, SettingValue>());
        var hadPrevious = bucket.TryGetValue(source, out var previous);
        bucket[source] = value;

        SettingWriteResult result;
        try
        {
            result = await ReconcileAsync(key, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (
            cancellationToken.IsCancellationRequested && key.SettingId.Kind == SettingKind.DisplayMode)
        {
            await RestorePreviousDisplayModeCandidateAsync(
                key, source, value, hadPrevious, previous).ConfigureAwait(false);
            throw;
        }

        // Display mode is a timed trial. A failed or cancelled trial must not replace a
        // previously confirmed candidate (or leave a new, never-confirmed candidate behind).
        if (key.SettingId.Kind == SettingKind.DisplayMode && result.Outcome == SettingWriteOutcome.Failed)
        {
            await RestorePreviousDisplayModeCandidateAsync(
                key, source, value, hadPrevious, previous).ConfigureAwait(false);
        }

        if (result.Outcome == SettingWriteOutcome.Failed) return result;

        // 发布者不是胜出者时，本次发布被更高优先级压住：如实报告，不写入设备。
        if (!TryGetResolved(key, out var resolved) || resolved.WinnerSource != source)
        {
            var winner = resolved.WinnerSource?.ToString() ?? "无";
            return SettingWriteResult.Masked($"已被 {winner} 压住，未写入。");
        }

        return result;
    }

    private async Task RestorePreviousDisplayModeCandidateAsync(
        SettingKey key,
        SettingSource source,
        SettingValue attempted,
        bool hadPrevious,
        SettingValue? previous)
    {
        if (!_candidates.TryGetValue(key, out var bucket)) return;

        bool restored;
        if (hadPrevious && previous is not null)
        {
            // Do not overwrite a newer request that arrived while the trial was running.
            restored = bucket.TryUpdate(source, previous, attempted);
        }
        else
        {
            // ConcurrentDictionary's pair removal is conditional on the attempted value still being current.
            restored = ((ICollection<KeyValuePair<SettingSource, SettingValue>>)bucket)
                .Remove(new KeyValuePair<SettingSource, SettingValue>(source, attempted));
        }

        if (restored)
            await ReconcileAsync(key, CancellationToken.None).ConfigureAwait(false);
    }

    private ResolvedSetting Resolve(SettingKey key)
    {
        var empty = new ConcurrentDictionary<SettingSource, SettingValue>();
        var bucket = _candidates.TryGetValue(key, out var existing) ? existing : empty;
        _overrides.TryGetValue(key, out var outputOverride);
        return _arbitrator.Resolve(key, bucket, outputOverride);
    }

    private async Task<SettingWriteResult> ReconcileAsync(SettingKey key, CancellationToken cancellationToken)
    {
        var gate = _gates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // 锁内重新解析：排队期间来源可能已经变化，旧目标不得再写入。
            var resolution = Resolve(key);

            // 没有任何候选时不派发硬件写入：没有胜出来源，写入器就失去了“写什么”的依据。
            // 只有输出覆盖而没有基础候选同样返回 NoCandidate，绝不解引用空胜者。
            if (resolution.WinnerSource is null)
            {
                _applied.TryRemove(key, out _);

                // 最后一份候选被撤销后没有任何胜出者：旧快照不得残留，
                // 否则“无候选”的键会被误当成仍然生效（界面也会继续显示旧值）。
                _resolved.TryRemove(key, out _);
                return SettingWriteResult.NoCandidate();
            }

            _resolved[key] = resolution;
            Resolved?.Invoke(this, resolution);

            var output = resolution.OutputValue!;
            if (!output.Matches(key.SettingId))
            {
                return SettingWriteResult.Failed($"输出值 {output.Kind} 与设置 {key.SettingId} 不匹配。");
            }

            if (_applied.TryGetValue(key, out var applied) && applied.Equals(output))
            {
                return SettingWriteResult.Unchanged();
            }

            var result = await _dispatcher
                .DispatchAsync(key, resolution.WinnerSource!.Value, output, cancellationToken)
                .ConfigureAwait(false);
            switch (result.Outcome)
            {
                case SettingWriteOutcome.Applied:
                    _applied[key] = result.AppliedValue ?? output;
                    break;
                case SettingWriteOutcome.Unchanged:
                    _applied[key] = output;
                    break;
                case SettingWriteOutcome.Failed:
                    // 失败不得伪装成功，也不得留下“已应用”记录导致后续被跳过。
                    _applied.TryRemove(key, out _);
                    break;
            }

            return result;
        }
        finally
        {
            gate.Release();
        }
    }

    private static void EnsureArbitrationSource(SettingSource source)
    {
        if (!SettingPriority.IsArbitrationSource(source))
        {
            throw new ArgumentException(
                $"来源 {source} 不参与仲裁；手动命令必须走 SubmitManualAsync。",
                nameof(source));
        }
    }

    private static void Validate(SettingKey key, SettingValue value)
    {
        if (!value.Matches(key.SettingId))
        {
            throw new SettingValueMismatchException(key.SettingId, value);
        }
    }
}