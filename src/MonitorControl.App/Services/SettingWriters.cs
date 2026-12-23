using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MonitorControl.Core.Abstractions;
using MonitorControl.Core.Models;
using MonitorControl.Core.Settings;

namespace MonitorControl.App.Services;

/// <summary>
/// 设置写入器集合：每类设置一个写入器，只做“设备操作 + 读回校验”，
/// 不做来源优先级判断，也不持有每显示器门禁（门禁由调用方统一持有，
/// 见 ControlViewModel.SubmitSettingAsync），避免出现第二把设备锁。
/// </summary>
internal static class SettingWriters
{
    /// <summary>创建应用侧的全部写入器。</summary>
    public static IReadOnlyList<ISettingWriter> Create(
        IMonitorBackend monitorBackend,
        IPlatformDisplaySettingsBackend? displaySettingsBackend,
        IDisplayColorProfileService? colorProfileService,
        Action<MonitorId, string> invalidateSnapshot,
        Action<MonitorId, byte, uint?, bool> notifyExternalWrite,
        Func<MonitorId, DisplayColorTarget?> colorTargetResolver,
        Func<MonitorId, SettingSource, SettingValue, CancellationToken, Task<SettingWriteResult>> displayModeRunner)
    {
        var writers = new List<ISettingWriter>
        {
            new VcpSettingWriter(monitorBackend, invalidateSnapshot, notifyExternalWrite)
        };

        if (displaySettingsBackend is not null)
        {
            writers.Add(new HdrSettingWriter(displaySettingsBackend));
        }

        if (colorProfileService is not null)
        {
            writers.Add(new RgbGainSettingWriter(colorProfileService, colorTargetResolver));
            writers.Add(new IccProfileSettingWriter(colorProfileService, colorTargetResolver));
        }

        writers.Add(new DisplayModeSettingWriter(displayModeRunner));
        return writers;
    }

    /// <summary>
    /// VCP 写入器：先作废 UI 快照，再写设备并读回校验；读回不一致视为失败，
    /// 绝不报告成功。亮度等百分比候选在此映射成设备原始值。
    /// </summary>
    private sealed class VcpSettingWriter : ISettingWriter
    {
        private static readonly TimeSpan[] ReadbackRetryDelays =
        [
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromMilliseconds(250),
            TimeSpan.FromMilliseconds(500)
        ];

        private readonly IMonitorBackend _backend;
        private readonly Action<MonitorId, string> _invalidateSnapshot;
        private readonly Action<MonitorId, byte, uint?, bool> _notifyExternalWrite;

        public VcpSettingWriter(
            IMonitorBackend backend,
            Action<MonitorId, string> invalidateSnapshot,
            Action<MonitorId, byte, uint?, bool> notifyExternalWrite)
        {
            _backend = backend;
            _invalidateSnapshot = invalidateSnapshot;
            _notifyExternalWrite = notifyExternalWrite;
        }

        public SettingKind Kind => SettingKind.Vcp;

        public async Task<SettingWriteResult> WriteAsync(
            SettingKey key,
            SettingSource source,
            SettingValue value,
            CancellationToken cancellationToken = default)
        {
            var code = key.SettingId.VcpCode;
            try
            {
                uint target;
                if (value.TryGetRaw(out var raw))
                {
                    target = raw;
                }
                else if (value.TryGetPercent(out var percent))
                {
                    // 百分比（例如自动变暗的输出覆盖）在这里映射成设备值，
                    // 由设备自身的上限决定，写入器之外不做单位换算。
                    // 读取最大值也属于本次写入的一部分：读失败必须返回 Failed，不得抛给调用方。
                    var current = await _backend.ReadVcpAsync(key.MonitorId, code, cancellationToken);
                    var maximum = current.Maximum ?? 100u;
                    target = (uint)Math.Clamp(Math.Round(percent / 100.0 * maximum), 0, maximum);
                }
                else
                {
                    return SettingWriteResult.Failed($"{key.SettingId}：不支持的值类型 {value.Kind}。");
                }

                // 失败写入的副作用不能留给缓存，因此先作废快照。
                _invalidateSnapshot(key.MonitorId, "setting-write");
                await _backend.WriteVcpAsync(key.MonitorId, code, target, cancellationToken);
                var actual = await ReadbackAsync(key, target, cancellationToken);
                if (actual != target)
                {
                    _notifyExternalWrite(key.MonitorId, code, actual, false);
                    return SettingWriteResult.Failed($"读回值为 {actual}，目标值为 {target}。");
                }

                _notifyExternalWrite(key.MonitorId, code, actual, true);
                return SettingWriteResult.Applied(value);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                _notifyExternalWrite(key.MonitorId, code, null, false);
                return SettingWriteResult.Failed(exception.Message);
            }
        }

        private async Task<uint> ReadbackAsync(SettingKey key, uint target, CancellationToken cancellationToken)
        {
            var code = key.SettingId.VcpCode;
            var actual = (await _backend.ReadVcpAsync(key.MonitorId, code, cancellationToken)).Current;
            for (var attempt = 0; attempt < ReadbackRetryDelays.Length && actual != target; attempt++)
            {
                await Task.Delay(ReadbackRetryDelays[attempt], cancellationToken);
                actual = (await _backend.ReadVcpAsync(key.MonitorId, code, cancellationToken)).Current;
            }

            return actual;
        }
    }

    /// <summary>HDR 开关写入器：写入后读回校验，读回不支持时不报成功。</summary>
    private sealed class HdrSettingWriter : ISettingWriter
    {
        private readonly IPlatformDisplaySettingsBackend _backend;

        public HdrSettingWriter(IPlatformDisplaySettingsBackend backend) => _backend = backend;

        public SettingKind Kind => SettingKind.Hdr;

        public async Task<SettingWriteResult> WriteAsync(
            SettingKey key,
            SettingSource source,
            SettingValue value,
            CancellationToken cancellationToken = default)
        {
            if (!value.TryGetToggle(out var enabled))
            {
                return SettingWriteResult.Failed($"{key.SettingId}：需要布尔值。");
            }

            try
            {
                await _backend.SetHdrStateAsync(key.MonitorId, enabled, cancellationToken);
                var actual = await _backend.GetHdrStateAsync(key.MonitorId, cancellationToken);

                // 读回不可用就等于本次写入无法确认：必须失败，不能拿请求值冒充成功。
                if (!actual.IsSupported)
                {
                    return SettingWriteResult.Failed("HDR 状态读回不可用，无法确认本次写入。");
                }

                if (actual.IsEnabled != enabled)
                {
                    return SettingWriteResult.Failed($"HDR 读回不匹配：期望 {enabled}，实际 {actual.IsEnabled}。");
                }

                // 成功时回报设备真实状态，界面据此显示，而不是回显请求值。
                return SettingWriteResult.Applied(SettingValue.Toggle(actual.IsEnabled));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                return SettingWriteResult.Failed(exception.Message);
            }
        }
    }

    /// <summary>
    /// RGB 增益写入器：三通道是一个原子值，一次调用写完整组增益。
    /// 平台服务没有增益读回接口，因此无法校验；这里如实返回 Applied(请求值)，
    /// 由上层界面把“已应用”理解为“已下发”。
    /// </summary>
    private sealed class RgbGainSettingWriter : ISettingWriter
    {
        private readonly IDisplayColorProfileService _service;
        private readonly Func<MonitorId, DisplayColorTarget?> _colorTargetResolver;

        public RgbGainSettingWriter(
            IDisplayColorProfileService service,
            Func<MonitorId, DisplayColorTarget?> colorTargetResolver)
        {
            _service = service;
            _colorTargetResolver = colorTargetResolver;
        }

        public SettingKind Kind => SettingKind.RgbGain;

        public async Task<SettingWriteResult> WriteAsync(
            SettingKey key,
            SettingSource source,
            SettingValue value,
            CancellationToken cancellationToken = default)
        {
            if (!value.TryGetRgbGain(out var rgb))
            {
                return SettingWriteResult.Failed($"{key.SettingId}：需要 RGB 增益值。");
            }

            if (_colorTargetResolver(key.MonitorId) is not { } colorTarget)
            {
                return SettingWriteResult.Failed("无法确定显示器名称。");
            }

            if (string.IsNullOrWhiteSpace(rgb.BaseProfilePath))
            {
                return SettingWriteResult.Failed("RGB 校准：未选择基底文件，请在色彩管理页的“基底文件”下拉中选择基底后再应用。");
            }

            try
            {
                // 三通道一起下发：禁止按通道拆分写入，否则一次仲裁会被放大成三次设备写入。
                await _service.ApplyRgbAdjustmentAsync(
                    colorTarget,
                    ToGains(rgb),
                    rgb.ProfileFileName,
                    rgb.BaseProfilePath,
                    cancellationToken);
                return SettingWriteResult.Applied(value);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                return SettingWriteResult.Failed(exception.Message);
            }
        }

        private static RgbGainAdjustment ToGains(RgbGainValue rgb) => new(
            ToPercent(rgb.RedPercent),
            ToPercent(rgb.GreenPercent),
            ToPercent(rgb.BluePercent));

        // 增益以整数百分比持久化，仲裁层用 double 承载，这里做一次无偏差取整。
        private static int ToPercent(double value) => (int)Math.Round(value, MidpointRounding.AwayFromZero);
    }

    /// <summary>ICC 配置文件写入器：应用后读回活动配置文件路径并校验。</summary>
    private sealed class IccProfileSettingWriter : ISettingWriter
    {
        private readonly IDisplayColorProfileService _service;
        private readonly Func<MonitorId, DisplayColorTarget?> _colorTargetResolver;

        public IccProfileSettingWriter(
            IDisplayColorProfileService service,
            Func<MonitorId, DisplayColorTarget?> colorTargetResolver)
        {
            _service = service;
            _colorTargetResolver = colorTargetResolver;
        }

        public SettingKind Kind => SettingKind.IccProfile;

        public async Task<SettingWriteResult> WriteAsync(
            SettingKey key,
            SettingSource source,
            SettingValue value,
            CancellationToken cancellationToken = default)
        {
            if (!value.TryGetProfilePath(out var profilePath))
            {
                return SettingWriteResult.Failed($"{key.SettingId}：需要配置文件路径。");
            }

            if (_colorTargetResolver(key.MonitorId) is not { } colorTarget)
            {
                return SettingWriteResult.Failed("无法确定显示器名称。");
            }

            try
            {
                await _service.ApplyProfileAsync(colorTarget, profilePath, cancellationToken);
                var activeProfilePath = await _service.GetActiveProfilePathAsync(colorTarget, cancellationToken);
                // The platform resolves local-folder copies to their installed COLOR-dir
                // counterparts before set-default, so readback returns the installed path
                // while the request may carry the local path. Same filename = same profile;
                // full-path equality would false-fail every folder-sourced apply.
                if (!string.Equals(
                        Path.GetFileName(activeProfilePath ?? ""),
                        Path.GetFileName(profilePath),
                        StringComparison.OrdinalIgnoreCase))
                {
                    return SettingWriteResult.Failed(
                        $"活动配置文件为 {activeProfilePath ?? "空"}，与请求的 {profilePath} 不一致。");
                }

                return SettingWriteResult.Applied(value);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                return SettingWriteResult.Failed(exception.Message);
            }
        }
    }

    /// <summary>
    /// 显示模式写入器：实际试用/确认/回滚由调用方提供的运行器完成，
    /// 因为该流程要保留 15 秒试用与超时回滚，且不能持有每显示器门禁。
    /// </summary>
    private sealed class DisplayModeSettingWriter : ISettingWriter
    {
        private readonly Func<MonitorId, SettingSource, SettingValue, CancellationToken, Task<SettingWriteResult>> _runner;

        public DisplayModeSettingWriter(
            Func<MonitorId, SettingSource, SettingValue, CancellationToken, Task<SettingWriteResult>> runner) =>
            _runner = runner;

        public SettingKind Kind => SettingKind.DisplayMode;

        public Task<SettingWriteResult> WriteAsync(
            SettingKey key,
            SettingSource source,
            SettingValue value,
            CancellationToken cancellationToken = default) =>
            _runner(key.MonitorId, source, value, cancellationToken);
    }
}