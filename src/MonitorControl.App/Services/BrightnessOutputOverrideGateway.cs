using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using MonitorControl.Core.Abstractions;
using MonitorControl.Core.Models;
using MonitorControl.Core.Settings;

namespace MonitorControl.App.Services;

/// <summary>
/// 连接不可见显示器自动变暗策略与设置来源仲裁协调器的亮度输出覆盖网关（Rank 0）。
///
/// 正常路径（显示器有曲线/自动化亮度候选）是对协调器
/// <c>SetOutputOverrideAsync((id, Vcp(0x10)), OutputOverride.BrightnessPercent(...))</c> 的薄适配：
/// 覆盖只改变最终输出、不参与优先级比较，清除时协调器重放当前赢家——因此恢复的永远是
/// 解除变暗那一刻最新的曲线/预设目标，而不是变暗前捕获的值。
///
/// 协调器契约刻意冻结：没有任何候选时输出覆盖返回 <see cref="SettingWriteOutcome.NoCandidate"/>
/// 且不写设备（手动写入不登记候选，也没有合成的“基线值”）。若用户只手动调过亮度而没有
/// 任何自动候选，协调器路径变暗不了。本网关在 App 组合层补齐这条回退：变暗边缘先读回
/// 当前设备原始亮度，协调器返回 <c>NoCandidate</c> 时存下该快照并以一次性手动 Percent
/// 写入变暗；清除时若仍无候选，则按原始值手动恢复。快照仅用于撤销本网关自己造成的变暗，
/// 候选一旦出现即丢弃快照、恢复权交回协调器。
///
/// 变暗钳制（运行时，逐屏）：实际写入值 = <c>min(保存的变暗值, 触发瞬间该屏当前亮度的百分比)</c>。
/// 变暗边缘读回的设备值按最大值换算为当前百分比；快照保留到清除为止，重复 Set 以快照为基准
/// （不得用已变暗的输出当基准），候选与无候选两条路径一致。设置页 Apply 不与当前亮度比较
/// （多屏亮度各异，只限制滑杆 0–100），逐屏钳制只在本网关发生。
///
/// 线程：策略在线程池上以 ConfigureAwait(false) 调用本网关，委托直接转调 ViewModel 的
/// gate-aware 包装方法，续延留在线程池。禁止 Dispatcher.Invoke：策略持有 _applyGate 时
/// 阻塞等待 UI 线程、而 UI 线程又在等待 SetSettingsAsync，会死锁。
/// </summary>
internal sealed class BrightnessOutputOverrideGateway : IBrightnessOutputOverrideGateway
{
    private readonly Func<MonitorId, double, CancellationToken, Task<SettingWriteResult>> _setOverride;
    private readonly Func<MonitorId, CancellationToken, Task<SettingWriteResult>> _clearOverride;
    private readonly Func<MonitorId, SettingValue, CancellationToken, Task<SettingWriteResult>> _submitManual;
    private readonly Func<MonitorId, CancellationToken, Task<VcpValue>> _captureValue;
    private readonly ConcurrentDictionary<MonitorId, DimSnapshot> _restoreByMonitor = new();

    /// <summary>变暗边缘读回的设备亮度快照：原始值用于无候选恢复，最大值用于百分比钳制换算。</summary>
    private readonly record struct DimSnapshot(uint Raw, uint Maximum);

    public BrightnessOutputOverrideGateway(
        Func<MonitorId, double, CancellationToken, Task<SettingWriteResult>> setOverride,
        Func<MonitorId, CancellationToken, Task<SettingWriteResult>> clearOverride,
        Func<MonitorId, SettingValue, CancellationToken, Task<SettingWriteResult>> submitManual,
        Func<MonitorId, CancellationToken, Task<VcpValue>> captureValue)
    {
        _setOverride = setOverride ?? throw new ArgumentNullException(nameof(setOverride));
        _clearOverride = clearOverride ?? throw new ArgumentNullException(nameof(clearOverride));
        _submitManual = submitManual ?? throw new ArgumentNullException(nameof(submitManual));
        _captureValue = captureValue ?? throw new ArgumentNullException(nameof(captureValue));
    }

    public async Task SetBrightnessOverrideAsync(MonitorId monitorId, double percent, CancellationToken cancellationToken = default)
    {
        // 变暗边缘才捕获：重复 Set（例如改了变暗百分比后的重应用）若已存快照就不得再捕获，
        // 否则会把已变暗的设备值当成恢复依据或钳制基准。已有快照时 captureValue 不再被调用。
        var hasSnapshot = _restoreByMonitor.TryGetValue(monitorId, out var existingSnapshot);
        DimSnapshot? capturedSnapshot = null;
        if (!hasSnapshot)
        {
            var captured = await _captureValue(monitorId, cancellationToken).ConfigureAwait(false);
            capturedSnapshot = new DimSnapshot(captured.Current, captured.Maximum ?? 100u);
        }

        // 钳制：有效变暗值不超过变暗当刻的当前亮度百分比，设定值再高也只会变暗、绝不会变亮。
        // 设备最大值读不到时写入器本身按 100 兜底，这里保持同一约定；最大值为 0 时无从换算，
        // 退回设定值原样（写入器随后会钳到 [0, 最大值] 并如实回报失败）。
        var clampBasis = capturedSnapshot ?? existingSnapshot;
        var currentPercent = clampBasis.Maximum == 0
            ? percent
            : clampBasis.Raw * 100.0 / clampBasis.Maximum;
        var effectivePercent = Math.Min(percent, Math.Max(0, currentPercent));

        var result = await _setOverride(monitorId, effectivePercent, cancellationToken).ConfigureAwait(false);
        switch (result.Outcome)
        {
            case SettingWriteOutcome.Applied:
            case SettingWriteOutcome.Unchanged:
                // 有生效候选：恢复权归协调器，但快照要保留到清除为止——它既是重复 Set 的
                // 钳制基准（设备当前输出已是变暗值，不能再拿它当基准），也是候选在变暗期间
                // 消失时清除路径的手动恢复依据。清除成功时统一丢弃。
                if (capturedSnapshot is { } captured)
                {
                    _restoreByMonitor[monitorId] = captured;
                }
                return;

            case SettingWriteOutcome.NoCandidate:
            {
                // 协调器存了覆盖但没有任何候选可写，覆盖本身不会动设备。用快照走手动写入变暗；
                // 已有快照（重复 Set 且仍无候选）直接以新百分比再写一次即可。
                var snapshot = capturedSnapshot ?? existingSnapshot;
                _restoreByMonitor[monitorId] = snapshot;
                var manual = await _submitManual(monitorId, SettingValue.Percent(effectivePercent), cancellationToken).ConfigureAwait(false);
                if (manual.Succeeded) return;

                // 手动变暗失败：必须清掉协调器里已存的悬挂覆盖，否则下一次候选发布会被
                // 这次失败的变暗悄悄劫持。清理尽力而为，最终错误以手动失败为准上报。
                _restoreByMonitor.TryRemove(monitorId, out _);
                await ClearDanglingOverrideAsync(monitorId).ConfigureAwait(false);
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(manual.Message)
                    ? "自动变暗写入亮度失败。"
                    : manual.Message);
            }

            default:
                // Failed（有候选但写入/读回失败）或 Masked：协调器同样已存覆盖，
                // 失败后留着它会让下一次发布按错误变暗值输出，先清掉再上报。
                _restoreByMonitor.TryRemove(monitorId, out _);
                await ClearDanglingOverrideAsync(monitorId).ConfigureAwait(false);
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(result.Message)
                    ? "自动变暗写入亮度失败。"
                    : result.Message);
        }
    }

    public async Task ClearBrightnessOverrideAsync(MonitorId monitorId, CancellationToken cancellationToken = default)
    {
        var result = await _clearOverride(monitorId, cancellationToken).ConfigureAwait(false);
        switch (result.Outcome)
        {
            case SettingWriteOutcome.Applied:
            case SettingWriteOutcome.Unchanged:
                // 协调器已重放当前赢家；任何快照都只是过期副本，丢弃。
                _restoreByMonitor.TryRemove(monitorId, out _);
                return;

            case SettingWriteOutcome.NoCandidate:
                if (!_restoreByMonitor.TryGetValue(monitorId, out var snapshot))
                {
                    // 从未以快照方式变暗过（或协调器侧本就无覆盖），设备值与我们无关，不写。
                    return;
                }

                var manual = await _submitManual(monitorId, SettingValue.Raw(snapshot.Raw), cancellationToken).ConfigureAwait(false);
                if (manual.Succeeded)
                {
                    _restoreByMonitor.TryRemove(monitorId, out _);
                    return;
                }

                // 恢复失败：保留快照等下一次 Clear 重试，并上报让策略记录一次错误。
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(manual.Message)
                    ? "自动变暗解除后恢复亮度失败。"
                    : manual.Message);

            default:
                // 协调器清除失败：保留快照（如有），等下次重试；错误照常上报。
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(result.Message)
                    ? "自动变暗解除失败。"
                    : result.Message);
        }
    }

    private async Task ClearDanglingOverrideAsync(MonitorId monitorId)
    {
        try
        {
            await _clearOverride(monitorId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 清理悬挂覆盖失败不掩盖原始写错误；下一次候选发布失败时仍会如实上报。
        }
    }
}
