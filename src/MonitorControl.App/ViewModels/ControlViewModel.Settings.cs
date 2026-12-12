using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MonitorControl.App.Services;
using MonitorControl.Core.Abstractions;
using MonitorControl.Core.Models;
using MonitorControl.Core.Settings;

namespace MonitorControl.App.ViewModels;

public sealed partial class ControlViewModel
{
    /// <summary>
    /// 组装设置来源仲裁器：只有前台应用自动化与曲线能登记候选；手动命令直接走
    /// <see cref="SettingCoordinator.SubmitManualAsync"/>，不进入仲裁。具体设备写入由
    /// <see cref="SettingWriters"/> 适配到既有后端，视图模型不做优先级比较。
    /// </summary>
    private SettingCoordinator CreateSettingCoordinator()
    {
        var coordinator = new SettingCoordinator(
            new SettingWriteDispatcher(SettingWriters.Create(
                _backend,
                _displaySettingsBackend,
                _displayColorProfileService,
                InvalidateVcpSnapshot,
                (monitorId, code, value, verified) => _curveScheduler?.NotifyExternalVcpWrite(monitorId, code, value, verified),
                ResolveColorTarget,
                RunDisplayModeTrialForSettingAsync)));

        // 来源变化可能让临时 RGB 预览凌驾于仲裁输出之上，这里订阅结果变化以便及时恢复。
        coordinator.Resolved += OnSettingResolved;
        return coordinator;
    }

    private DisplayColorTarget? ResolveColorTarget(MonitorId monitorId) =>
        DisplayColorTarget.FromDescriptor(Monitors.FirstOrDefault(monitor => monitor.Id == monitorId));

    /// <summary>已解析快照，供诊断与界面显示当前生效来源。</summary>
    internal IReadOnlyDictionary<SettingKey, ResolvedSetting> ResolvedSettings => _settings.ResolvedSnapshot;

    /// <summary>
    /// 自动化来源（前台应用自动化 / 曲线）的候选提交入口。调用方必须完成该来源自己的前置校验
    /// （能力、显示器身份、启用开关等）；<paramref name="validateUnderGate"/> 用于必须在设备门禁内
    /// 复核的条件（例如曲线页的暂停/代次），<paramref name="staleMessage"/> 是复核失败时对用户显示的原因。
    /// 手动来源不得使用本方法。
    /// </summary>
    internal async Task<SettingWriteResult> SubmitSettingAsync(
        MonitorId monitorId,
        SettingId settingId,
        SettingSource source,
        SettingValue value,
        CancellationToken cancellationToken = default,
        Func<bool>? validateUnderGate = null,
        bool useMonitorGate = true,
        string? staleMessage = null)
    {
        var key = new SettingKey(monitorId, settingId);
        var stale = staleMessage ?? "显示器设置已变化，已跳过本次写入。";
        if (!useMonitorGate)
        {
            if (validateUnderGate is not null && !validateUnderGate())
                return SettingWriteResult.Failed(stale);

            return await _settings.PublishCandidateAsync(key, source, value, cancellationToken).ConfigureAwait(true);
        }

        // 门禁内复核必须在候选登记之前完成：否则候选已经进仲裁器，却在门禁里被判为过期。
        var gate = MonitorGate(monitorId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(true);
        try
        {
            if (validateUnderGate is not null && !validateUnderGate())
            {
                await _settings.RemoveCandidateAsync(key, source, CancellationToken.None).ConfigureAwait(true);
                return SettingWriteResult.Failed(stale);
            }

            return await _settings.PublishCandidateAsync(key, source, value, cancellationToken).ConfigureAwait(true);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// 一次性手动写入：直接调用写入器，立即改变设备，不登记候选、不参与仲裁、不保留历史。
    /// 写入后协调器会作废该键的已应用值缓存，因此下一次自动化刷新可以覆盖这次手动命令。
    /// </summary>
    internal async Task<SettingWriteResult> SubmitManualSettingAsync(
        MonitorId monitorId,
        SettingId settingId,
        SettingValue value,
        CancellationToken cancellationToken = default,
        Func<bool>? validateUnderGate = null,
        bool useMonitorGate = true,
        string? staleMessage = null)
    {
        var key = new SettingKey(monitorId, settingId);
        var stale = staleMessage ?? "显示器设置已变化，已跳过本次写入。";
        if (!useMonitorGate)
        {
            if (validateUnderGate is not null && !validateUnderGate())
                return SettingWriteResult.Failed(stale);

            return await _settings.SubmitManualAsync(key, value, cancellationToken).ConfigureAwait(true);
        }

        var gate = MonitorGate(monitorId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(true);
        try
        {
            if (validateUnderGate is not null && !validateUnderGate())
                return SettingWriteResult.Failed(stale);

            return await _settings.SubmitManualAsync(key, value, cancellationToken).ConfigureAwait(true);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// 批量一次性手动写入（显式应用预设）：整组设置在同一把显示器门禁内逐条下发，
    /// 每条都直接写设备并作废对应键的已应用值缓存；不撤销、不登记任何候选。
    /// </summary>
    internal async Task<IReadOnlyDictionary<SettingKey, SettingWriteResult>> SubmitManualCandidatesAsync(
        MonitorId monitorId,
        IReadOnlyList<SettingCandidate> candidates,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidates);

        var gate = MonitorGate(monitorId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(true);
        try
        {
            var results = new Dictionary<SettingKey, SettingWriteResult>(candidates.Count);
            foreach (var candidate in candidates)
            {
                results[candidate.Key] = await _settings
                    .SubmitManualAsync(candidate.Key, candidate.Value, cancellationToken)
                    .ConfigureAwait(true);
            }

            return results;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// 整体替换某自动化来源在这台显示器上的一组候选（前台应用自动化），
    /// 未出现在列表里的旧字段会被撤销，避免切换预设后残留上一份设置。
    /// </summary>
    internal async Task<IReadOnlyDictionary<SettingKey, SettingWriteResult>> ReplaceSourceCandidatesAsync(
        MonitorId monitorId,
        SettingSource source,
        IReadOnlyList<SettingCandidate> candidates,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidates);

        var gate = MonitorGate(monitorId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(true);
        try
        {
            return await _settings
                .ReplaceSourceCandidatesAsync(monitorId, source, candidates, cancellationToken)
                .ConfigureAwait(true);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// 撤销单个自动化候选（例如曲线通道被关闭），由仲裁器重新决定生效来源；
    /// 没有其它自动化来源时返回 NoCandidate 且不再写设备，绝不合成手动回退值。
    /// </summary>
    internal async Task<SettingWriteResult> RemoveCandidateAsync(
        SettingKey key,
        SettingSource source,
        CancellationToken cancellationToken = default)
    {
        var gate = MonitorGate(key.MonitorId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(true);
        try
        {
            return await _settings.RemoveCandidateAsync(key, source, cancellationToken).ConfigureAwait(true);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// 读回某一 VCP 的当前设备值（含最大值，走每显示器门禁，与写入串行）。供自动变暗网关在
    /// 变暗边缘捕获恢复依据与钳制基准：协调器无候选时网关以该原始值作为手动恢复目标，
    /// 并按最大值换算当前百分比以钳制有效变暗值。参数化 code 避免硬编码 0x10。
    /// </summary>
    internal async Task<VcpValue> CaptureVcpValueAsync(MonitorId monitorId, byte code, CancellationToken cancellationToken = default)
    {
        var gate = MonitorGate(monitorId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(true);
        try
        {
            return await _backend.ReadVcpAsync(monitorId, code, cancellationToken).ConfigureAwait(true);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>手动命令绕过写入器直接改变设备后，作废该键的已应用值缓存。</summary>
    internal Task InvalidateAppliedValueAsync(
        SettingKey key,
        CancellationToken cancellationToken = default) =>
        _settings.InvalidateAppliedValueAsync(key, cancellationToken);

    /// <summary>设置输出覆盖（自动变暗）：在胜出之后生效，不参与优先级比较。</summary>
    internal async Task<SettingWriteResult> SetOutputOverrideAsync(
        SettingKey key,
        OutputOverride outputOverride,
        CancellationToken cancellationToken = default)
    {
        var gate = MonitorGate(key.MonitorId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(true);
        try
        {
            return await _settings.SetOutputOverrideAsync(key, outputOverride, cancellationToken).ConfigureAwait(true);
        }
        finally
        {
            gate.Release();
        }
    }

    internal async Task<SettingWriteResult> ClearOutputOverrideAsync(
        SettingKey key,
        CancellationToken cancellationToken = default)
    {
        var gate = MonitorGate(key.MonitorId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(true);
        try
        {
            return await _settings.ClearOutputOverrideAsync(key, cancellationToken).ConfigureAwait(true);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// 手动 VCP 写入：一次性直接下发，完成后把结果回写到控件。
    /// 手动命令不会被仲裁压住；失败时控件回到已确认值。
    /// </summary>
    internal async Task<SettingWriteResult> SubmitVcpAsync(
        MonitorDescriptor monitor,
        VcpControlViewModel? control,
        byte code,
        uint value,
        CancellationToken cancellationToken = default,
        Func<bool>? validateUnderGate = null)
    {
        var result = await SubmitManualSettingAsync(
            monitor.Id,
            SettingId.Vcp(code),
            SettingValue.Raw(value),
            cancellationToken,
            validateUnderGate).ConfigureAwait(true);
        ApplyVcpResult(control, value, result);
        return result;
    }

    /// <summary>
    /// 手动显示模式命令：一次性直接下发，不登记候选。显示模式刻意不占用每显示器 DDC 门禁——
    /// 试用/确认最长 15 秒，占着门禁会把该显示器上所有 VCP 写入堵死；串行化由显示模式自己的门禁负责。
    /// </summary>
    internal Task<SettingWriteResult> SubmitManualDisplayModeAsync(
        MonitorDescriptor monitor,
        DisplayModePreference preference,
        CancellationToken cancellationToken = default) =>
        SubmitManualSettingAsync(
            monitor.Id,
            SettingId.DisplayMode,
            SettingValue.DisplayMode(preference),
            cancellationToken,
            useMonitorGate: false);

    /// <summary>
    /// 自动化显示模式候选：只有前台应用自动化使用。只有试用确认成功（Applied/Unchanged）才保留候选；
    /// 取消、超时回滚、试用失败都必须撤销候选，否则一条从未生效的显示模式会继续压住其它来源。
    /// </summary>
    internal Task<SettingWriteResult> SubmitAutomatedDisplayModeAsync(
        MonitorDescriptor monitor,
        SettingSource source,
        DisplayModePreference preference,
        CancellationToken cancellationToken = default) =>
        SubmitSettingAsync(
            monitor.Id,
            SettingId.DisplayMode,
            source,
            SettingValue.DisplayMode(preference),
            cancellationToken,
            useMonitorGate: false);

    /// <summary>
    /// 异步写入完成时的界面时序判定：只有“显示器仍被选中”且“控件选择仍等于本次请求值”
    /// 才允许回填控件。抽成纯函数以便无界面测试覆盖旧请求/切换显示器的场景。
    /// </summary>
    internal static bool IsVcpCompletionCurrent(MonitorId? selectedMonitorId, MonitorId controlMonitorId, bool isSelectionCurrent)
        => selectedMonitorId.HasValue && selectedMonitorId.Value == controlMonitorId && isSelectionCurrent;

    private void ApplyVcpResult(VcpControlViewModel? control, uint requestedValue, SettingWriteResult result)
    {
        if (control is null) return;

        // 异步写入完成时，用户可能已经切到别的显示器或改了选择：
        // 旧请求不得覆盖新选择，也不得把新选择拖回旧值。
        if (!IsVcpCompletionCurrent(SelectedMonitor?.Id, control.MonitorId, control.IsSelectionCurrent(requestedValue))) return;

        if (result.Outcome is SettingWriteOutcome.Applied &&
            result.AppliedValue is { } applied &&
            applied.TryGetRaw(out var raw))
        {
            control.SetReadValue(raw);
            return;
        }

        // 未写入（失败/无候选）时回到已确认值，界面不显示没有真正生效的数字。
        control.RestoreConfirmedValue();
    }

    /// <summary>
    /// 显示器模式写入的实际执行体：保留既有试用 / 确认 / 超时回滚流程。
    /// 手动来源弹确认对话框，前台应用自动化自动确认。
    /// </summary>
    private async Task<SettingWriteResult> RunDisplayModeTrialForSettingAsync(
        MonitorId monitorId,
        SettingSource source,
        SettingValue value,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!value.TryGetDisplayMode(out var preference))
            return SettingWriteResult.Failed($"{monitorId.Value}：显示模式候选值类型不正确。");

        // 显示模式的实际执行体只有一份（ControlViewModel.DisplayModes.cs 的试用/确认/回滚流程），
        // 这里只负责把候选偏好解析成当前显示器真实支持的模式。
        if (SelectedMonitor?.Id != monitorId)
            return SettingWriteResult.Failed("找不到对应的显示器。");
        if (_displaySettingsBackend is null)
            return SettingWriteResult.Failed("当前平台不支持自动设置分辨率和刷新率。");

        // 前台应用自动化沿用既有的互斥判断：已有试用或待恢复时不排队，直接给出原因。
        if (source is not SettingSource.Manual)
        {
            if (_activeRefreshRateTrialId is not null)
                return SettingWriteResult.Failed("已有显示模式试用正在进行，请完成或等待回滚后再应用预设。");
            if (_restoreFailureTrialId is not null)
                return SettingWriteResult.Failed("原显示模式尚未恢复，请先在控制页重试恢复。");
        }

        var available = await _displaySettingsBackend.GetAvailableModesAsync(monitorId).ConfigureAwait(true);
        if (available.FirstOrDefault(candidate => MatchesPreference(candidate, preference)) is not { } target)
            return SettingWriteResult.Failed(
                $"当前显示器不支持 {preference.Width}×{preference.Height} @ " +
                $"{preference.RefreshRateNumerator / (double)Math.Max(1, preference.RefreshRateDenominator):0.##} Hz。");

        var current = available.FirstOrDefault(candidate => candidate.IsCurrent);
        var isResolution = current is null || current.Width != target.Width || current.Height != target.Height;

        return await ApplyDisplayModeTrialAsync(
            target,
            isResolution,
            isResolution ? current : null,
            autoConfirm: source is SettingSource.ApplicationAutomation).ConfigureAwait(true);
    }

    private static bool MatchesPreference(DisplayMode candidate, DisplayModePreference preference) =>
        candidate.Width == preference.Width &&
        candidate.Height == preference.Height &&
        candidate.BitsPerPixel == preference.BitsPerPixel &&
        candidate.RefreshRateNumerator == preference.RefreshRateNumerator &&
        candidate.RefreshRateDenominator == preference.RefreshRateDenominator &&
        candidate.ScanLineOrdering == preference.ScanLineOrdering &&
        candidate.Orientation == preference.Orientation;
}