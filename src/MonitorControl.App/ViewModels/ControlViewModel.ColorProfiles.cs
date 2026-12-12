using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Threading;
using MonitorControl.Core.Abstractions;
using MonitorControl.Core.Models;
using MonitorControl.Core.Services;
using MonitorControl.App.Diagnostics;
using MonitorControl.App.Services;
using MonitorControl.Core.Settings;

namespace MonitorControl.App.ViewModels;

public sealed partial class ControlViewModel : ObservableObject
{
    private string? GetSelectedDisplayName(MonitorDescriptor? monitor) =>
        string.IsNullOrWhiteSpace(monitor?.ConnectionDescription) ? null : monitor.ConnectionDescription;

    // Test seams (mirrors of LoginStartupLoadForTests / ProfilesAndAutomationLoadsForTests):
    // the color load and the selection inspection are fire-and-forget in production, so
    // headless checks await these handles instead of polling status text. The inspector
    // seam replaces the static IccProfileInspector.Inspect (real ICC fixtures with mcRG
    // tags are too heavy to fabricate); null means the real inspector. The preview-delay
    // seam keeps the 350 ms production debounce while letting checks set it to zero.
    private Task? _colorLoadTask;
    private Task? _colorInspectionTask;
    private Task? _colorApplyTask;
    internal Task ColorLoadForTests => _colorLoadTask ?? Task.CompletedTask;
    internal Task ColorInspectionForTests => _colorInspectionTask ?? Task.CompletedTask;
    internal Task ColorApplyForTests => _colorApplyTask ?? Task.CompletedTask;
    internal Func<string, IccProfileInspection>? InspectColorProfileForTests { get; set; }
    internal TimeSpan RgbPreviewDelayForTests { get; set; } = TimeSpan.FromMilliseconds(350);

    internal IccProfileInspection InspectColorProfile(string path) =>
        InspectColorProfileForTests?.Invoke(path) ?? IccProfileInspector.Inspect(path);

    private Task LoadDisplayColorProfilesAsync()
    {
        var task = LoadDisplayColorProfilesCoreAsync();
        _colorLoadTask = task;
        return task;
    }

    private async Task LoadDisplayColorProfilesCoreAsync()
    {
        // 代次守卫：每个 await 之后复查 (generation, monitor, display)。切显示器或新一轮加载
        // 会递增代次；过期完成只记日志、绝不碰状态（此前每个 await 后都无条件写状态，
        // A→B→A 快速切换时两份加载会交错覆盖）。
        var generation = Interlocked.Increment(ref _colorLoadGeneration);
        if (_displayColorProfileService?.IsSupported != true || SelectedMonitor is not { } monitor || GetSelectedDisplayName(monitor) is not { } displayName)
        {
            DisplayColorProfileStatus = "此 Windows 版本或当前显示器不支持 ICC profile 管理。";
            RefreshColorManagementPageState();
            return;
        }
        var colorTarget = new DisplayColorTarget(monitor.Id, displayName);
        var stageClock = Stopwatch.StartNew();
        // -1 表示该阶段未执行（前一个 await 抛异常）；timing 行写在 finally 里，失败路径同样有耗时。
        var activeMs = -1L;
        var profilesMs = -1L;
        var profileCount = 0;
        var originalMs = -1L;
        var pipelineMs = -1L;
        try
        {
            var activeClock = Stopwatch.StartNew();
            var active = await _displayColorProfileService.GetActiveProfilePathAsync(colorTarget);
            activeMs = activeClock.ElapsedMilliseconds;
            if (!IsColorLoadCurrent(generation, monitor.Id, displayName))
            {
                DiagnosticLog.Write("INFO", "display.icc.stale.load", $"display={displayName}; stage=active");
                return;
            }
            var profilesClock = Stopwatch.StartNew();
            var profiles = await _displayColorProfileService.GetProfilesAsync(colorTarget);
            profilesMs = profilesClock.ElapsedMilliseconds;
            profileCount = profiles.Count;
            if (!IsColorLoadCurrent(generation, monitor.Id, displayName))
            {
                DiagnosticLog.Write("INFO", "display.icc.stale.load", $"display={displayName}; stage=profiles");
                return;
            }
            // 快照不在此处发布：HasOriginal/管线阶段若抛错或过期，可见列表必须仍与旧快照
            // 一致，任何后续无关 Refresh 都不得突然换上半成品列表。全部阶段成功后在最终
            // 复查点一次性发布快照+hasOriginal+Refresh（见下方 pipeline 之后）。
            var originalClock = Stopwatch.StartNew();
            var hasOriginal = await _displayColorProfileService.HasOriginalProfileAsync(colorTarget);
            originalMs = originalClock.ElapsedMilliseconds;
            if (!IsColorLoadCurrent(generation, monitor.Id, displayName))
            {
                DiagnosticLog.Write("INFO", "display.icc.stale.load", $"display={displayName}; stage=hasOriginal");
                return;
            }
            var pipelineClock = Stopwatch.StartNew();
            await LoadDisplayColorPipelineStatusAsync(colorTarget, generation);
            pipelineMs = pipelineClock.ElapsedMilliseconds;
            if (!IsColorLoadCurrent(generation, monitor.Id, displayName))
            {
                DiagnosticLog.Write("INFO", "display.icc.stale.load", $"display={displayName}; stage=pipeline");
                return;
            }
            // 发布点：快照、hasOriginal、状态文案与期望选中一起落地。状态文案也不提前写：
            // 管线阶段慢查询期间界面仍显示旧列表，文案提前换成新计数会与画面不一致。
            // 加载期间用户的显式选择（意图代次等于本轮加载代次）优先于“默认选中活动配置”。
            // 意图对在 gate 下成对读取，避免与 setter/重置的写入撕裂（新代次+旧路径）。
            long intentGeneration;
            string? intentPath;
            lock (_colorPageRefreshGate)
            {
                intentGeneration = _colorSelectionIntentLoadGeneration;
                intentPath = _colorSelectionIntentPath;
            }
            _displayColorProfilesSnapshot = profiles.ToArray();
            _hasOriginalDisplayColorProfile = hasOriginal;
            DisplayColorProfileStatus = profiles.Count == 0 ? "此显示器没有可选择的已关联 ICC 配置文件。" : $"已读取 {profiles.Count} 个配置文件。当前：{Path.GetFileName(active)}";
            var desiredSelection = _displayColorProfilesSnapshot.FirstOrDefault(profile => string.Equals(profile.Path, active, StringComparison.OrdinalIgnoreCase)) ?? _displayColorProfilesSnapshot.FirstOrDefault();
            if (intentGeneration == generation && intentPath is { } pickedPath)
            {
                var picked = _displayColorProfilesSnapshot.FirstOrDefault(profile =>
                    string.Equals(profile.Path, pickedPath, StringComparison.OrdinalIgnoreCase));
                if (picked is not null) desiredSelection = picked;
            }
            RefreshColorManagementPageState(desiredSelection);
            // 检查显式启动（不再经公开 setter 的副作用）；wrapper 递增 inspect 代。
            if (desiredSelection is not null) _ = InspectSelectedDisplayColorProfileAsync(desiredSelection);
        }
        catch (Exception exception)
        {
            if (IsColorLoadCurrent(generation, monitor.Id, displayName))
                DisplayColorProfileStatus = $"读取显示器 ICC 配置文件失败：{exception.Message}";
            else
                DiagnosticLog.Write("INFO", "display.icc.stale.load", $"display={displayName}; stage=exception");
        }
        finally
        {
            // 失败路径也要有耗时：catch 仍然只改状态文案，行为不变。
            DiagnosticLog.Write("INFO", "display.icc.load.timing",
                $"display={displayName}; activeProfileMs={activeMs}; profilesMs={profilesMs}; profileCount={profileCount}; originalProfileMs={originalMs}; pipelineMs={pipelineMs}; totalMs={stageClock.ElapsedMilliseconds}");
        }
    }

    private async Task LoadDisplayColorPipelineStatusAsync(DisplayColorTarget target, long generation)
    {
        var displayName = target.DisplayName;
        var monitorId = target.Id;
        if (_displayColorProfileService is null)
        {
            DisplayColorPipelineStatus = "当前平台未提供 Windows 色彩管线能力查询。";
            return;
        }

        try
        {
            var capabilities = await _displayColorProfileService.GetPipelineCapabilitiesAsync(target);
            if (!IsColorLoadCurrent(generation, monitorId, displayName)) return;
            _supportsVcgtAdjustment = capabilities.VcgtQuerySucceeded && capabilities.SupportsVcgt;
            _calibrationLoaderEnabled = capabilities.CalibrationManagementQuerySucceeded && capabilities.IsCalibrationManagementEnabled;
            // 命令状态由调用方 Load 的 Refresh 统一抬升（NotifyColorManagementDerivedState）。
            var vcgt = capabilities.VcgtQuerySucceeded
                ? capabilities.SupportsVcgt ? "支持" : "不支持"
                : $"查询失败 (0x{capabilities.VcgtHResult:X8})";
            var mhc2 = capabilities.Mhc2QuerySucceeded
                ? capabilities.SupportsMhc2
                    ? $"支持（LUT {capabilities.RegammaLutEntryCount} 项，矩阵 {capabilities.CscXyzMatrixRows}×{capabilities.CscXyzMatrixColumns}）"
                    : "不支持"
                : $"查询失败 (0x{capabilities.Mhc2HResult:X8})";
            var calibrationManagement = capabilities.CalibrationManagementQuerySucceeded
                ? capabilities.IsCalibrationManagementEnabled ? "已开启" : "已关闭"
                : $"查询失败 (Win32 {capabilities.CalibrationManagementWin32Error})";
            var hdr = "未知";
            if (_displaySettingsBackend is not null)
            {
                var hdrState = await _displaySettingsBackend.GetHdrStateAsync(monitorId);
                if (!IsColorLoadCurrent(generation, monitorId, displayName)) return;
                hdr = hdrState.IsSupported ? hdrState.IsEnabled ? "已开启" : "已关闭" : "不支持或无法读取";
            }

            DisplayColorPipelineStatus = $"只读能力：VCGT {vcgt}；系统校准加载器 {calibrationManagement}；MHC2 {mhc2}；HDR {hdr}。能力支持不代表所选 ICC 含有效校准数据或画面已发生变化。";
            DiagnosticLog.Write("INFO", "display.icc.pipeline.displayed", $"display={displayName}; scope={capabilities.Scope}; vcgtQuery={capabilities.VcgtQuerySucceeded}; supportsVcgt={capabilities.SupportsVcgt}; calibrationStateQuery={capabilities.CalibrationManagementQuerySucceeded}; calibrationManagementEnabled={capabilities.IsCalibrationManagementEnabled}; calibrationWin32Error={capabilities.CalibrationManagementWin32Error}; mhc2Query={capabilities.Mhc2QuerySucceeded}; supportsMhc2={capabilities.SupportsMhc2}; hdr={hdr}");
        }
        catch (Exception exception)
        {
            if (IsColorLoadCurrent(generation, monitorId, displayName))
                DisplayColorPipelineStatus = $"读取色彩管线能力失败：{exception.Message}";
            DiagnosticLog.Write("WARN", "display.icc.pipeline.failed", $"display={displayName}; error={exception}");
        }
    }

    private Task InspectSelectedDisplayColorProfileAsync(DisplayColorProfile? profile)
    {
        var generation = Interlocked.Increment(ref _colorInspectGeneration);
        // 检查捕获发起时的显示器身份：同名切换（显示名不变、Id 变）时路径检查不足以区分
        // 两台显示器同路径的 profile，必须连同 Id/显示名一起复查。
        var monitorId = SelectedMonitor?.Id;
        var displayName = GetSelectedDisplayName(SelectedMonitor);
        var task = InspectSelectedDisplayColorProfileCoreAsync(profile, generation, monitorId, displayName);
        _colorInspectionTask = task;
        return task;
    }

    /// <summary>
    /// 检查完成过期时收尾：本检查已在开头写下「正在只读检查…」，但被选中的 profile 已被
    /// 重建/清空且没有更新的检查接管时，必须把状态恢复默认，否则页面永久停在检查中。
    /// 仅在本代次仍是最新检查代次时恢复（更新检查在途时由它自己写状态）。
    /// </summary>
    private void RestoreDefaultInspectionStatusIfSuperseded(long generation, string profilePath)
    {
        if (generation != Volatile.Read(ref _colorInspectGeneration)) return;
        if (string.Equals(SelectedDisplayColorProfile?.Path, profilePath, StringComparison.OrdinalIgnoreCase)) return;
        DisplayColorProfileInspectionStatus = DefaultColorProfileInspectionStatus;
        NotifyColorManagementDerivedState();
    }

    private async Task InspectSelectedDisplayColorProfileCoreAsync(
        DisplayColorProfile? profile, long generation, MonitorId? monitorId, string? displayName)
    {
        if (profile is null)
        {
            DisplayColorProfileInspectionStatus = "选择配置文件后，可查看 ICC 文件头和校准标签摘要。";
            return;
        }

        DisplayColorProfileInspectionStatus = "正在只读检查 ICC 文件…";
        try
        {
            var inspection = await Task.Run(() => InspectColorProfile(profile.Path));
            // 代次 + 路径复查（不再只比引用：重载会换实例，同路径的新实例仍是当前选择）。
            if (!IsColorInspectionCurrent(generation, monitorId, displayName, profile.Path))
            {
                DiagnosticLog.Write("INFO", "display.icc.stale.inspection", $"profile={profile.Path}");
                RestoreDefaultInspectionStatusIfSuperseded(generation, profile.Path);
                return;
            }
            if (profile.IsDefault)
            {
                // 溯源门：增益只有在文件确为本显示器生成（mcRG v2 身份令牌相符）时才采纳。
                // 他方文件即使被 Windows 关联为本屏默认，也不得把它的增益读成自己的状态。
                var originMatches = monitorId is { } originMonitor &&
                    MonitorColorIdentity.MatchesOrigin(inspection.RgbGainOriginIdentityHash, originMonitor);
                if (inspection.RgbGainAdjustment is { } applied && originMatches)
                {
                    SetAppliedRgbGainsCore(applied, known: true);
                    // 采纳只写已应用镜像；草稿仅在用户未编辑（非脏）时跟随，且永不经公开
                    // setter 调度预览——加载/检查路径不得产生临时预览副作用。
                    if (!_isRgbGainDraftDirty) SetRgbGainDraftCore(applied);
                    RgbGainStatus = $"当前活动 profile 已应用 RGB：R {applied.RedPercent}% / G {applied.GreenPercent}% / B {applied.BluePercent}%。";
                }
                else if (inspection.RgbGainAdjustment is not null)
                {
                    SetKnownAppliedRgbGainsCore(false);
                    RgbGainStatus = "当前活动 profile 由其他显示器生成，其 RGB 参数未采纳。";
                    DiagnosticLog.Write("WARN", "display.icc.adoption.refused-origin-mismatch",
                        $"display={displayName}; profile={profile.Path}; origin={inspection.RgbGainOriginIdentityHash ?? "<none>"}; monitor={monitorId?.Value ?? "<none>"}");
                }
                else
                {
                    SetKnownAppliedRgbGainsCore(false);
                    RgbGainStatus = "当前 profile 不是由本应用生成，无法从 ICC 通用数据还原其 RGB 参数。";
                }
            }
            static string TagSummary(IccProfileTag? tag) => tag is null ? "无" : $"有（{tag.Size:N0} 字节）";
            var vcgt = inspection.VcgtSummary;
            var vcgtStructure = vcgt is null
                ? "无"
                : !vcgt.IsStructurallyValid
                    ? $"结构异常：{vcgt.ValidationMessage}"
                    : vcgt.Encoding == "Formula"
                        ? "公式型，3 通道"
                        : $"采样表，{vcgt.ChannelCount} 通道，{vcgt.SamplesPerChannel} 点/通道，{vcgt.EntryBits} 位";
            var mhc2 = inspection.Mhc2Summary;
            var mhc2Structure = mhc2 is null
                ? "无"
                : !mhc2.IsStructurallyValid
                    ? $"结构异常：{mhc2.ValidationMessage}"
                    : $"{mhc2.LutEntryCount} 点，矩阵 {(mhc2.HasMatrix ? "有" : "无")}，RGB LUT {(mhc2.HasRedLut ? "有" : "无")}/{(mhc2.HasGreenLut ? "有" : "无")}/{(mhc2.HasBlueLut ? "有" : "无")}";
            DisplayColorProfileInspectionStatus =
                $"{Path.GetFileName(inspection.FilePath)} · {inspection.ProfileClass} · {inspection.ColorSpace} → {inspection.ConnectionSpace} · {inspection.DeclaredSize:N0} 字节\n" +
                $"VCGT：{TagSummary(inspection.VcgtTag)}；结构：{vcgtStructure}　MS00：{TagSummary(inspection.Ms00Tag)}　MHC2：{TagSummary(inspection.Mhc2Tag)}；结构：{mhc2Structure}";
            DiagnosticLog.Write("INFO", "display.icc.inspection.completed", $"profile={inspection.FilePath}; bytes={inspection.DeclaredSize}; class={inspection.ProfileClass}; colorSpace={inspection.ColorSpace}; pcs={inspection.ConnectionSpace}; vcgt={inspection.VcgtTag?.Size}; vcgtEncoding={vcgt?.Encoding}; vcgtChannels={vcgt?.ChannelCount}; vcgtSamples={vcgt?.SamplesPerChannel}; vcgtEntryBits={vcgt?.EntryBits}; vcgtValid={vcgt?.IsStructurallyValid}; vcgtValidation={vcgt?.ValidationMessage}; ms00={inspection.Ms00Tag?.Size}; mhc2={inspection.Mhc2Tag?.Size}; mhc2LutEntries={mhc2?.LutEntryCount}; mhc2Matrix={mhc2?.HasMatrix}; mhc2RedLut={mhc2?.HasRedLut}; mhc2GreenLut={mhc2?.HasGreenLut}; mhc2BlueLut={mhc2?.HasBlueLut}; mhc2Valid={mhc2?.IsStructurallyValid}; mhc2Validation={mhc2?.ValidationMessage}");
            NotifyColorManagementDerivedState();
        }
        catch (Exception exception)
        {
            if (!IsColorInspectionCurrent(generation, monitorId, displayName, profile.Path))
            {
                RestoreDefaultInspectionStatusIfSuperseded(generation, profile.Path);
                return;
            }
            DisplayColorProfileInspectionStatus = $"ICC 文件只读检查失败：{exception.Message}";
            DiagnosticLog.Write("WARN", "display.icc.inspection.failed", $"profile={profile.Path}; error={exception}");
        }
    }

    /// <summary>
    /// 手动应用 ICC：一次性手动命令，直接下发并报告本次结果，不登记候选、不参与仲裁。
    /// </summary>
    private async Task ApplyDisplayColorProfileAsync()
    {
        if (_displayColorProfileService is null || SelectedMonitor is not { } monitor || SelectedDisplayColorProfile is not { } profile || GetSelectedDisplayName(monitor) is not { } displayName) return;
        try
        {
            CancelRgbPreviewDebounce();
            await RestorePendingRgbPreviewAsync();
            DisplayColorProfileStatus = $"正在应用“{profile.Name}”…";
            var result = await SubmitManualSettingAsync(
                monitor.Id,
                SettingId.IccProfile,
                SettingValue.ProfilePath(profile.Path)).ConfigureAwait(true);
            if (!IsSameMonitorCurrent(monitor.Id, displayName))
            {
                DiagnosticLog.Write("INFO", "display.icc.stale.apply", $"display={displayName}; profile={profile.Path}");
                return;
            }
            if (!result.Succeeded)
            {
                DisplayColorProfileStatus = $"应用 ICC 配置文件失败：{result.Message}";
                DiagnosticLog.Write("WARN", "display.icc.apply.failed", $"display={displayName}; profile={profile.Path}; outcome={result.Outcome}; message={result.Message}");
                return;
            }

            var hasOriginal = await _displayColorProfileService.HasOriginalProfileAsync(new DisplayColorTarget(monitor.Id, displayName));
            if (!IsSameMonitorCurrent(monitor.Id, displayName))
            {
                DiagnosticLog.Write("INFO", "display.icc.stale.apply", $"display={displayName}; profile={profile.Path}; stage=hasOriginal");
                return;
            }
            _hasOriginalDisplayColorProfile = hasOriginal;
            await LoadDisplayColorProfilesAsync();
            if (!IsSameMonitorCurrent(monitor.Id, displayName)) return;
            DisplayColorProfileStatus = $"已应用“{profile.Name}”。画面效果取决于 Windows 颜色管线和应用支持。";
            NotifyColorManagementDerivedState();
            DiagnosticLog.Write("INFO", "display.icc.apply.completed", $"display={displayName}; profile={profile.Path}");
        }
        catch (Exception exception)
        {
            if (IsSameMonitorCurrent(monitor.Id, displayName))
                DisplayColorProfileStatus = $"应用 ICC 配置文件失败：{exception.Message}";
            DiagnosticLog.Write("ERROR", "display.icc.apply.failed", $"error={exception}");
        }
    }

    private bool CanApplyRgbAdjustment() => _displayColorProfileService?.IsSupported == true &&
        SelectedMonitor is not null && !IsHdrEnabled && _supportsVcgtAdjustment && _calibrationLoaderEnabled;

    private void ScheduleRgbPreview()
    {
        CancelRgbPreviewDebounce();
        if (_displayColorProfileService?.IsSupported != true || SelectedMonitor is null || IsHdrEnabled) return;
        var debounce = new CancellationTokenSource();
        _rgbPreviewDebounce = debounce;
        _ = PreviewRgbAdjustmentAfterDelayAsync(debounce);
    }

    private void CancelRgbPreviewDebounce()
    {
        var debounce = _rgbPreviewDebounce;
        _rgbPreviewDebounce = null;
        if (debounce is null) return;
        debounce.Cancel();
    }

    private async Task PreviewRgbAdjustmentAfterDelayAsync(CancellationTokenSource debounce)
    {
        try
        {
            await Task.Delay(RgbPreviewDelayForTests, debounce.Token);
            if (!ReferenceEquals(_rgbPreviewDebounce, debounce) || SelectedMonitor is not { } monitor ||
                GetSelectedDisplayName(monitor) is not { } displayName || _displayColorProfileService is null) return;
            if (_displaySettingsBackend is not null)
            {
                var hdr = await _displaySettingsBackend.GetHdrStateAsync(monitor.Id);
                if (!ReferenceEquals(_rgbPreviewDebounce, debounce) || SelectedMonitor?.Id != monitor.Id) return;
                IsHdrEnabled = hdr.IsSupported && hdr.IsEnabled;
                if (IsHdrEnabled) return;
            }
            var gains = new RgbGainAdjustment(RedRgbGainPercent, GreenRgbGainPercent, BlueRgbGainPercent);
            gains.Validate();
            if (_rgbPreviewDisplayName is not null && !string.Equals(_rgbPreviewDisplayName, displayName, StringComparison.OrdinalIgnoreCase))
                await RestoreRgbPreviewForDisplayAsync(_rgbPreviewDisplayName);
            // 服从来源状态：RGB 增益已由自动化来源（前台自动化/曲线）生效时，
            // 临时预览不得在仲裁输出之外继续覆盖设备。
            if (IsRgbOwnedByAutomation(monitor.Id))
            {
                RgbGainStatus = "RGB 增益由更高优先级来源生效，已跳过临时预览。";
                return;
            }
            RgbGainStatus = "正在预览 RGB 调整（临时 Gamma Ramp）…";
            DiagnosticLog.Write("INFO", "display.icc.rgb.preview.started", $"display={displayName}; red={gains.RedPercent}; green={gains.GreenPercent}; blue={gains.BluePercent}");
            await _displayColorProfileService.PreviewRgbAdjustmentAsync(new DisplayColorTarget(monitor.Id, displayName), gains, debounce.Token);
            if (!ReferenceEquals(_rgbPreviewDebounce, debounce) || SelectedMonitor is not { } currentMonitor ||
                !string.Equals(GetSelectedDisplayName(currentMonitor), displayName, StringComparison.OrdinalIgnoreCase))
            {
                await RestoreRgbPreviewForDisplayAsync(displayName);
                return;
            }
            _rgbPreviewDisplayName = gains == RgbGainAdjustment.Neutral ? null : displayName;
            RgbGainStatus = $"临时预览：R {gains.RedPercent}% / G {gains.GreenPercent}% / B {gains.BluePercent}%。点击“应用 RGB 调整”可保存为 ICC profile。";
            DiagnosticLog.Write("INFO", "display.icc.rgb.preview.completed", $"display={displayName}; red={gains.RedPercent}; green={gains.GreenPercent}; blue={gains.BluePercent}; readback=true");
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            // 过期防抖的状态写直接丢弃：已被新拖动/切显示器取代的预览不得覆盖当前文案。
            if (ReferenceEquals(_rgbPreviewDebounce, debounce)) RgbGainStatus = $"RGB 临时预览不可用：{exception.Message}";
            DiagnosticLog.Write("WARN", "display.icc.rgb.preview.failed", $"error={exception}");
        }
        finally
        {
            if (ReferenceEquals(_rgbPreviewDebounce, debounce)) _rgbPreviewDebounce = null;
            debounce.Dispose();
        }
    }

    public async Task<bool> RestoreRgbPreviewBeforeExitAsync()
    {
        CancelRgbPreviewDebounce();
        if (_rgbPreviewDisplayName is { } displayName)
            await RestoreRgbPreviewForDisplayAsync(displayName);
        return _rgbPreviewDisplayName is null;
    }

    private async Task RestorePendingRgbPreviewAsync()
    {
        await RestoreRgbPreviewBeforeExitAsync();
    }

    private async Task RestoreRgbPreviewForDisplayAsync(string displayName)
    {
        if (_displayColorProfileService is null) return;
        // 预览恢复按显示名定位描述符再组装目标（切屏后旧屏描述符仍在 Monitors 列表中）；
        // 找不到描述符说明该屏已不在发现列表中，恢复无从路由，直接放行。
        var descriptor = Monitors.FirstOrDefault(monitor =>
            string.Equals(monitor.ConnectionDescription, displayName, StringComparison.OrdinalIgnoreCase));
        if (DisplayColorTarget.FromDescriptor(descriptor) is not { } colorTarget) return;
        try
        {
            await _displayColorProfileService.RestoreRgbPreviewAsync(colorTarget);
            if (string.Equals(_rgbPreviewDisplayName, displayName, StringComparison.OrdinalIgnoreCase)) _rgbPreviewDisplayName = null;
            DiagnosticLog.Write("INFO", "display.icc.rgb.preview.restored", $"display={displayName}");
            NotifyColorManagementDerivedState();
        }
        catch (Exception exception)
        {
            // 恢复的是旧显示器的预览（如切屏时）失败，文案不得盖到当前显示器的状态上。
            if (string.Equals(GetSelectedDisplayName(SelectedMonitor), displayName, StringComparison.OrdinalIgnoreCase))
                RgbGainStatus = $"恢复临时 RGB 预览失败：{exception.Message}";
            DiagnosticLog.Write("ERROR", "display.icc.rgb.preview.restore_failed", $"display={displayName}; error={exception}");
            NotifyColorManagementDerivedState();
        }
    }

    /// <summary>
    /// RGB 增益当前是否由某个自动化来源（前台应用自动化 / 曲线）持有。
    /// 没有胜出者时同样允许预览：没有任何自动化来源在生效，预览不会覆盖别人的仲裁输出。
    /// </summary>
    private bool IsRgbOwnedByAutomation(MonitorId monitorId)
    {
        var key = new SettingKey(monitorId, SettingId.RgbGain);
        if (!_settings.TryGetResolved(key, out var resolved)) return false;
        return resolved.WinnerSource is { } source && SettingPriority.IsArbitrationSource(source);
    }

    /// <summary>
    /// 仲裁结果变化时的 RGB 预览收敛：一旦 RGB 增益的获胜来源变成自动化来源
    /// （前台自动化或曲线接管），临时预览必须立即恢复，不能继续凌驾于仲裁输出之上。
    /// 事件可能来自后台线程，因此恢复动作投递到 UI 线程执行。
    /// </summary>
    private void OnSettingResolved(object? sender, ResolvedSetting resolved)
    {
        if (resolved.Key.SettingId.Kind is not (SettingKind.RgbGain or SettingKind.IccProfile)) return;
        if (resolved.WinnerSource is not { } source || !SettingPriority.IsArbitrationSource(source)) return;
        if (_rgbPreviewDisplayName is not { } displayName) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_rgbPreviewDisplayName is null) return;
            _ = RestoreRgbPreviewForDisplayAsync(displayName);
        });
    }

    private void ResetRgbAdjustment()
    {
        // Reset 是草稿意图：经 Core setter 一次写中性值（不逐个走公开 setter），显式置脏、
        // 通知派生状态，并调度一次预览（与拖动到中性位置的可观察行为一致）。
        SetRgbGainDraftCore(RgbGainAdjustment.Neutral);
        _isRgbGainDraftDirty = true;
        NotifyColorManagementDerivedState();
        ScheduleRgbPreview();
    }

    /// <summary>
    /// 手动应用 RGB 校准：三通道是一个原子设置（SettingId.RgbGain），
    /// 只下发一次整组手动写入，绝不按 R/G/B 三次调用写入器。
    /// </summary>
    private Task ApplyRgbAdjustmentAsync()
    {
        var task = ApplyRgbAdjustmentCoreAsync();
        _colorApplyTask = task;
        return task;
    }

    private async Task ApplyRgbAdjustmentCoreAsync()
    {
        if (_displayColorProfileService is null || SelectedMonitor is not { } monitor ||
            GetSelectedDisplayName(monitor) is not { } displayName) return;
        if (_displaySettingsBackend is not null)
        {
            var hdrState = await _displaySettingsBackend.GetHdrStateAsync(monitor.Id);
            IsHdrEnabled = hdrState.IsSupported && hdrState.IsEnabled;
            if (IsHdrEnabled)
            {
                RgbGainStatus = "当前 HDR 已开启；SDR VCGT RGB 校准不适用于 HDR，请关闭 HDR 后再应用。";
                return;
            }
        }

        try
        {
            // 捕获快照：落盘的就是这一组数值；弹窗期间用户继续拖动不得改写本次提交。
            var gains = new RgbGainAdjustment(_redRgbGainPercent, _greenRgbGainPercent, _blueRgbGainPercent);
            gains.Validate();
            if (PromptRgbProfileFileNameAsync is null)
            {
                RgbGainStatus = "保存对话框尚未初始化，请关闭并重新打开设置页后重试。";
                return;
            }
            var defaultFileName = await _displayColorProfileService.GetDefaultRgbProfileFileNameAsync(new DisplayColorTarget(monitor.Id, displayName), gains);
            if (!IsSameMonitorCurrent(monitor.Id, displayName))
            {
                DiagnosticLog.Write("INFO", "display.icc.stale.rgb.apply", $"display={displayName}; stage=defaultFileName");
                return;
            }
            var profileFileName = await PromptRgbProfileFileNameAsync(defaultFileName);
            if (string.IsNullOrWhiteSpace(profileFileName)) return;
            if (!IsSameMonitorCurrent(monitor.Id, displayName))
            {
                // 弹窗期间切了显示器：中止本次应用，不把旧屏的三元组写到新屏上。
                DiagnosticLog.Write("INFO", "display.icc.stale.rgb.apply", $"display={displayName}; stage=fileNamePrompt");
                return;
            }

            CancelRgbPreviewDebounce();
            await RestorePendingRgbPreviewAsync();
            if (!IsSameMonitorCurrent(monitor.Id, displayName)) return;
            RgbGainStatus = "正在生成并应用 SDR RGB 校准 profile…";
            DiagnosticLog.Write("INFO", "display.icc.rgb.apply.started", $"display={displayName}; fileName={profileFileName}; red={gains.RedPercent}; green={gains.GreenPercent}; blue={gains.BluePercent}");
            var result = await SubmitManualSettingAsync(
                monitor.Id,
                SettingId.RgbGain,
                SettingValue.Rgb(
                    gains.RedPercent,
                    gains.GreenPercent,
                    gains.BluePercent,
                    profileFileName)).ConfigureAwait(true);
            // 提交期间切了显示器：旧屏的写入已发生（不可撤），但之后的一切状态写都必须
            // 中止——新屏的镜像/草稿/文案不得被旧屏结果覆盖。旧屏预览已由切屏重置恢复。
            if (!IsSameMonitorCurrent(monitor.Id, displayName))
            {
                DiagnosticLog.Write("INFO", "display.icc.stale.rgb.apply", $"display={displayName}; stage=submitted");
                return;
            }
            if (!result.Succeeded)
            {
                RgbGainStatus = $"RGB 校准应用失败：{result.Message}";
                DiagnosticLog.Write("WARN", "display.icc.rgb.apply.failed", $"display={displayName}; outcome={result.Outcome}; message={result.Message}; error=not-succeeded");
                // 失败时恢复临时预览，但必须服从仲裁：自动化来源生效时不得再覆盖设备。
                if (!IsRgbOwnedByAutomation(monitor.Id)) await RestoreRgbPreviewForDisplayAsync(displayName);
                return;
            }

            SetAppliedRgbGainsCore(gains, known: true);
            // 仅当草稿仍是捕获快照时才清脏：提交期间用户继续拖动的草稿必须保持脏，
            // 后续检查采纳不得覆盖它（其防抖预览也继续有效）。
            if (_redRgbGainPercent == gains.RedPercent &&
                _greenRgbGainPercent == gains.GreenPercent &&
                _blueRgbGainPercent == gains.BluePercent)
            {
                _isRgbGainDraftDirty = false;
                // 提交期间拖回快照值留下的待定防抖必须取消：设备已应用该组增益，
                // 再发预览只会覆盖成功文案并无谓重放 Gamma Ramp。
                CancelRgbPreviewDebounce();
            }
            RgbGainStatus = $"已应用 RGB 校准：R {gains.RedPercent}% / G {gains.GreenPercent}% / B {gains.BluePercent}%。Windows 已读回活动 profile；画面效果需实机确认。";
            NotifyColorManagementDerivedState();
            var hasOriginal = await _displayColorProfileService.HasOriginalProfileAsync(new DisplayColorTarget(monitor.Id, displayName));
            if (!IsSameMonitorCurrent(monitor.Id, displayName))
            {
                DiagnosticLog.Write("INFO", "display.icc.stale.rgb.apply", $"display={displayName}; stage=hasOriginal");
                return;
            }
            _hasOriginalDisplayColorProfile = hasOriginal;
            await LoadDisplayColorProfilesAsync();
            NotifyColorManagementDerivedState();
            DiagnosticLog.Write("INFO", "display.icc.rgb.apply.readback", $"display={displayName}; red={gains.RedPercent}; green={gains.GreenPercent}; blue={gains.BluePercent}");
        }
        catch (Exception exception)
        {
            if (IsSameMonitorCurrent(monitor.Id, displayName))
                RgbGainStatus = $"RGB 校准应用失败：{exception.Message}";
            DiagnosticLog.Write("ERROR", "display.icc.rgb.apply.failed", $"display={displayName}; error={exception}");
        }
    }

    private async Task ImportDisplayColorProfileAsync()
    {
        if (_displayColorProfileService is null)
        {
            DisplayColorProfileStatus = "当前平台未提供 ICC 配置文件导入功能。";
            DiagnosticLog.Write("ERROR", "display.icc.import.unavailable", "service=missing");
            return;
        }
        if (PickDisplayColorProfileFileAsync is null)
        {
            DisplayColorProfileStatus = "文件选择器尚未初始化，请关闭并重新打开设置页后重试。";
            DiagnosticLog.Write("ERROR", "display.icc.import.unavailable", "filePicker=missing");
            return;
        }
        if (SelectedMonitor is not { } monitor || GetSelectedDisplayName(monitor) is not { } displayName)
        {
            DisplayColorProfileStatus = "请先扫描并选择一个显示器，再导入 ICC 配置文件。";
            DiagnosticLog.Write("WARN", "display.icc.import.unavailable", "display=missing");
            return;
        }
        try
        {
            DiagnosticLog.Write("INFO", "display.icc.import.started", $"display={displayName}");
            var sourcePath = await PickDisplayColorProfileFileAsync();
            if (string.IsNullOrWhiteSpace(sourcePath))
            {
                DiagnosticLog.Write("INFO", "display.icc.import.cancelled", $"display={displayName}");
                return;
            }
            DiagnosticLog.Write("INFO", "display.icc.import.file.selected", $"display={displayName}; source={sourcePath}");
            if (!IsSameMonitorCurrent(monitor.Id, displayName))
            {
                DiagnosticLog.Write("INFO", "display.icc.stale.import", $"display={displayName}; stage=filePicker");
                return;
            }
            DisplayColorProfileStatus = "正在安装并关联 ICC 配置文件…";
            var installedPath = await _displayColorProfileService.ImportProfileAsync(new DisplayColorTarget(monitor.Id, displayName), sourcePath);
            DiagnosticLog.Write("INFO", "display.icc.import.installed", $"display={displayName}; profile={installedPath}");
            if (!IsSameMonitorCurrent(monitor.Id, displayName))
            {
                DiagnosticLog.Write("INFO", "display.icc.stale.import", $"display={displayName}; stage=installed");
                return;
            }
            await LoadDisplayColorProfilesAsync();
            if (!IsSameMonitorCurrent(monitor.Id, displayName)) return;
            // 选择经 Refresh 恢复（内部路径），检查显式启动——不再经公开 setter 副作用赋值。
            var imported = _displayColorProfilesSnapshot.FirstOrDefault(profile => string.Equals(profile.Path, installedPath, StringComparison.OrdinalIgnoreCase));
            RefreshColorManagementPageState(imported);
            if (imported is not null) _ = InspectSelectedDisplayColorProfileAsync(imported);
            DisplayColorProfileStatus = $"已导入并关联“{Path.GetFileName(sourcePath)}”。它尚未设为默认；如需应用，请点击“应用配置文件”。";
            NotifyColorManagementDerivedState();
            DiagnosticLog.Write("INFO", "display.icc.import.completed", $"display={displayName}; profile={installedPath}");
        }
        catch (Exception exception)
        {
            if (IsSameMonitorCurrent(monitor.Id, displayName))
                DisplayColorProfileStatus = $"导入 ICC 配置文件失败：{exception.Message}";
            DiagnosticLog.Write("ERROR", "display.icc.import.failed", $"error={exception}");
        }
    }

    private async Task RestoreDisplayColorProfileAsync()
    {
        if (_displayColorProfileService is null || SelectedMonitor is not { } monitor || GetSelectedDisplayName(monitor) is not { } displayName) return;
        try
        {
            CancelRgbPreviewDebounce();
            await RestorePendingRgbPreviewAsync();
            DisplayColorProfileStatus = "正在恢复原 ICC 配置文件…";
            await _displayColorProfileService.RestoreOriginalProfileAsync(new DisplayColorTarget(monitor.Id, displayName));
            if (!IsSameMonitorCurrent(monitor.Id, displayName))
            {
                DiagnosticLog.Write("INFO", "display.icc.stale.restore", $"display={displayName}; stage=restored");
                return;
            }

            // 恢复原配置文件是一次手动改设置：它绕过协调器直接改变设备，因此必须作废该键的
            // “已应用值”缓存。否则重复应用同一配置文件会被判为 Unchanged 而跳过写入；
            // 若存在自动化来源候选，下一次仲裁刷新会重新把它压上。
            // 保留绕行（有意）：Core 里没有表达“原始备份”的 SettingValue/写入器，
            // 走协调器需新增 Core 契约，超出本次页面重构范围；详见页面文档。
            await InvalidateAppliedValueAsync(new SettingKey(monitor.Id, SettingId.IccProfile));
            if (!IsSameMonitorCurrent(monitor.Id, displayName))
            {
                DiagnosticLog.Write("INFO", "display.icc.stale.restore", $"display={displayName}; stage=invalidate");
                return;
            }

            _hasOriginalDisplayColorProfile = false;
            await LoadDisplayColorProfilesAsync();
            if (!IsSameMonitorCurrent(monitor.Id, displayName)) return;
            DisplayColorProfileStatus = "已恢复并验证原 ICC 配置文件。";
            NotifyColorManagementDerivedState();
            DiagnosticLog.Write("INFO", "display.icc.restore.completed", $"display={displayName}");
        }
        catch (Exception exception)
        {
            if (IsSameMonitorCurrent(monitor.Id, displayName))
                DisplayColorProfileStatus = $"恢复 ICC 配置文件失败，可重试：{exception.Message}";
            DiagnosticLog.Write("ERROR", "display.icc.restore.failed", $"error={exception}");
        }
    }

    private async Task DeleteGeneratedRgbProfileAsync()
    {
        if (!CanDeleteSelectedGeneratedRgbProfile || _displayColorProfileService is null ||
            SelectedMonitor is not { } monitor || SelectedDisplayColorProfile is not { } profile ||
            GetSelectedDisplayName(monitor) is not { } displayName) return;
        if (ConfirmGeneratedRgbProfileDeletionAsync is null || !await ConfirmGeneratedRgbProfileDeletionAsync(profile.Name)) return;
        if (!IsSameMonitorCurrent(monitor.Id, displayName) || !string.Equals(SelectedDisplayColorProfile?.Path, profile.Path, StringComparison.OrdinalIgnoreCase))
        {
            DiagnosticLog.Write("INFO", "display.icc.stale.delete", $"display={displayName}; profile={profile.Path}; stage=confirm");
            return;
        }
        try
        {
            DisplayColorProfileStatus = $"正在删除 RGB profile“{profile.Name}”…";
            DiagnosticLog.Write("INFO", "display.icc.rgb.profile.delete.started", $"display={displayName}; profile={profile.Path}");
            await _displayColorProfileService.DeleteGeneratedRgbProfileAsync(new DisplayColorTarget(monitor.Id, displayName), profile.Path);
            if (!IsSameMonitorCurrent(monitor.Id, displayName))
            {
                DiagnosticLog.Write("INFO", "display.icc.stale.delete", $"display={displayName}; profile={profile.Path}; stage=deleted");
                return;
            }
            SetSelectedDisplayColorProfileCore(null);
            await LoadDisplayColorProfilesAsync();
            if (!IsSameMonitorCurrent(monitor.Id, displayName)) return;
            DisplayColorProfileStatus = $"已删除 RGB profile“{profile.Name}”。";
            NotifyColorManagementDerivedState();
            DiagnosticLog.Write("INFO", "display.icc.rgb.profile.delete.completed", $"display={displayName}; profile={profile.Path}");
        }
        catch (Exception exception)
        {
            if (IsSameMonitorCurrent(monitor.Id, displayName))
                DisplayColorProfileStatus = $"删除 RGB profile 失败：{exception.Message}";
            DiagnosticLog.Write("ERROR", "display.icc.rgb.profile.delete.failed", $"display={displayName}; profile={profile.Path}; error={exception}");
        }
    }
}
