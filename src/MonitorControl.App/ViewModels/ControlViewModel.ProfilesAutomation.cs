using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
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
    /// <summary>Refills the stored profile list only; derived page state is rebuilt by the caller.</summary>
    private async Task ReloadProfilesAsync()
    {
        var profiles = await _profileStore.LoadAllAsync();
        Profiles.Clear();
        foreach (var profile in profiles) Profiles.Add(profile);
    }

    private async Task LoadProfilesAsync()
    {
        IsLoadingProfiles = true;
        try
        {
            await ReloadProfilesAsync();
            RefreshProfilesPageState();
            ProfileStatus = $"已加载 {VisibleProfiles.Count} 个预设。";
        }
        catch (Exception exception) { ProfileStatus = $"读取预设失败：{exception.Message}"; }
        finally { IsLoadingProfiles = false; RaiseProfileCommands(); }
    }

    private async Task SaveProfileAsync()
    {
        var monitor = SelectedMonitor;
        if (monitor is null || string.IsNullOrWhiteSpace(ProfileName)) return;
        if (IsLoading)
        {
            ProfileStatus = "显示器正在读取中，暂不能保存预设。";
            return;
        }
        // Duplicate checks are scoped to this monitor: the same name may exist on other
        // monitors (profiles are stored per monitor identity).
        if (Profiles.Any(profile => string.Equals(profile.Name, ProfileName.Trim(), StringComparison.OrdinalIgnoreCase) &&
                                    SameMonitorIdentity(profile.MonitorIdentity, monitor.Id.Value)))
        {
            ProfileStatus = $"预设“{ProfileName.Trim()}”已存在，请选择它并使用“修改预设”。";
            return;
        }
        if (Profiles.Any(profile => SameMonitorIdentity(profile.MonitorIdentity, monitor.Id.Value) &&
                                    ProfileStore.ShareProfileFile(profile.Name, ProfileName.Trim())))
        {
            ProfileStatus = $"预设“{ProfileName.Trim()}”与已有预设的文件名冲突，请更换名称。";
            return;
        }
        var values = new Dictionary<byte, uint>();
        foreach (var control in ContinuousControls.Concat(DiscreteControls))
            if (control.MonitorId == monitor.Id && control.TryGetConfirmedValue(out var value)) values[control.Code] = value;
        try
        {
            var activeMode = string.Equals(_availableDisplayModesMonitorId, monitor.Id.Value, StringComparison.OrdinalIgnoreCase)
                ? _availableDisplayModes.FirstOrDefault(mode => mode.IsCurrent)
                : null;
            DisplayModePreference? displayModePreference = activeMode is null ? null : new DisplayModePreference(
                activeMode.Width, activeMode.Height, activeMode.BitsPerPixel, activeMode.RefreshRateNumerator,
                activeMode.RefreshRateDenominator, activeMode.ScanLineOrdering, activeMode.Orientation);
            RgbGainAdjustment? rgb = null;
            string? colorProfilePath = null;
            var foreignColorSkipped = false;
            bool? hdrEnabled = null;
            if (_displaySettingsBackend is not null && IsHdrSupported)
            {
                var hdrState = await _displaySettingsBackend.GetHdrStateAsync(monitor.Id);
                hdrEnabled = hdrState.IsSupported ? hdrState.IsEnabled : null;
            }
            if (_displayColorProfileService?.IsSupported == true && DisplayColorTarget.FromDescriptor(monitor) is { } colorTarget)
            {
                var activePath = await _displayColorProfileService.GetActiveProfilePathAsync(colorTarget);
                if (!string.IsNullOrWhiteSpace(activePath) && File.Exists(activePath))
                {
                    try
                    {
                        var inspection = await Task.Run(() => InspectColorProfile(activePath));
                        // 溯源门（与页面采纳一致）：只有本屏生成的活动配置才把增益存入预设；
                        // 他方生成文件（或无溯源的旧版生成文件）两者都不存——存路径也注定被
                        // 平台应用门拒绝，只会留下一个永远应用失败的预设还误报保存成功。
                        // 普通用户 ICC（无 mcRG）仍按路径保存。
                        var hasGainMetadata = inspection.Tags.Any(tag => tag.Signature == "mcRG");
                        if (inspection.RgbGainAdjustment is { } appliedRgb &&
                            MonitorColorIdentity.MatchesOrigin(inspection.RgbGainOriginIdentityHash, monitor.Id))
                            rgb = appliedRgb;
                        else if (hasGainMetadata || inspection.RgbGainAdjustment is not null)
                        {
                            foreignColorSkipped = true;
                            DiagnosticLog.Write("WARN", "profile.capture.icc-origin-mismatch", $"profile={ProfileName.Trim()}; colorProfile={activePath}; action=skip-color-settings");
                        }
                        else colorProfilePath = activePath;
                    }
                    catch (Exception inspectionException)
                    {
                        colorProfilePath = activePath;
                        DiagnosticLog.Write("WARN", "profile.capture.icc-inspection-failed", $"profile={ProfileName.Trim()}; colorProfile={activePath}; action=save-active-profile-path; error={inspectionException.Message}");
                    }
                }
            }
            else if (GetKnownAppliedRgbGains() is { } knownRgb)
            {
                rgb = knownRgb;
            }
            if (values.Count == 0 && rgb is null && colorProfilePath is null && displayModePreference is null)
            {
                ProfileStatus = foreignColorSkipped
                    ? "当前活动配置由其他显示器生成，未保存其颜色设置；且没有可保存的其他设置。"
                    : "没有可保存的已确认控件值或当前活动 ICC/RGB 设置。";
                return;
            }

            var profile = new MonitorProfile(ProfileStore.CurrentSchemaVersion, ProfileName.Trim(), DateTimeOffset.UtcNow,
                monitor.Id.Value, values, new Dictionary<string, IdentifiedControlMetadata>(),
                HdrEnabled: hdrEnabled, RgbGainAdjustment: rgb, ColorProfilePath: colorProfilePath, DisplayMode: displayModePreference);
            var switchedDuringSave = SelectedMonitor?.Id != monitor.Id;
            await _profileStore.SaveAsync(profile);
            ProfileName = "";
            await ReloadProfilesAsync();
            RefreshProfilesPageState(FindProfileByName(profile.Name, monitor));
            if (switchedDuringSave)
                ProfileStatus = $"已保存预设“{profile.Name}”到“{monitor.Name}”（保存期间已切换到其他显示器）。";
            else
            ProfileStatus = $"已保存预设“{profile.Name}”，包含 {values.Count} 项 VCP 控件" +
                (profile.HdrEnabled is { } savedHdr ? $"及 HDR（{(savedHdr ? "开启" : "关闭")}）" : "") +
                (profile.RgbGainAdjustment is { } savedRgb ? $"及 RGB（{savedRgb.RedPercent}/{savedRgb.GreenPercent}/{savedRgb.BluePercent}%）" : "") +
                (profile.ColorProfilePath is { } savedColorPath ? $"及 ICC（{Path.GetFileName(savedColorPath)}）" : "") +
                (displayModePreference is { } savedMode ? $"及显示模式（{savedMode.Width}×{savedMode.Height} @ {savedMode.RefreshRateNumerator / (double)savedMode.RefreshRateDenominator:0.##} Hz）" : "") +
                (foreignColorSkipped ? "（当前活动配置由其他显示器生成，未保存其颜色设置。）" : "") + ".";
        }
        catch (Exception exception) { ProfileStatus = $"保存预设失败：{exception.Message}"; }
    }

    private async Task DeleteProfileAsync(string profileName)
    {
        if (string.IsNullOrWhiteSpace(profileName)) return;
        // Never delete a profile that is no longer the saved selection: the confirmation
        // dialog names a specific preset and stale state must not remove another one.
        if (SelectedProfile is not { Name: var selectedName } ||
            !string.Equals(selectedName, profileName, StringComparison.OrdinalIgnoreCase))
        {
            ProfileStatus = $"所选预设已变化，未删除预设“{profileName}”。请重新选择后重试。";
            return;
        }
        // Capture the deleted profile's identity before the reload: cascades below are
        // scoped to it, so a same-named profile on another monitor keeps its automation.
        var deletedProfile = SelectedProfile;
        var deletedIdentity = deletedProfile.MonitorIdentity;
        // Legacy ownership is decided directly against the profiles' recorded identities —
        // the owning monitor need not be currently discovered for the check to be correct.
        var legacyBelongsToDeleted =
            string.Equals(_legacyDefaultProfileName, profileName, StringComparison.OrdinalIgnoreCase) &&
            Profiles.Any(profile => string.Equals(profile.Name, _legacyDefaultProfileName, StringComparison.OrdinalIgnoreCase) &&
                                    SameMonitorIdentity(profile.MonitorIdentity, deletedIdentity));
        try
        {
            if (!await _profileStore.DeleteAsync(profileName, deletedProfile.MonitorIdentity))
                throw new FileNotFoundException($"找不到预设“{profileName}”对应的文件。请重新加载预设后重试。");
            await ReloadProfilesAsync();
            var cascaded = false;
            // Keyless rules resolve their owning identity through the named profile (KeyOfRule);
            // with same-named twins that resolution is inherently name-based, matching the resolver.
            var removedRules = AutomationRules.Where(rule =>
                string.Equals(rule.ProfileName, profileName, StringComparison.OrdinalIgnoreCase) &&
                SameMonitorIdentity(KeyOfRule(rule), deletedIdentity)).ToArray();
            foreach (var rule in removedRules) AutomationRules.Remove(rule);
            if (removedRules.Length > 0)
            {
                cascaded = true;
                if (_selectedAutomationRule is not null && removedRules.Contains(_selectedAutomationRule)) SelectedAutomationRule = null;
            }
            var keptDefaults = _automationDefaults
                .Where(entry => !(string.Equals(entry.ProfileName, profileName, StringComparison.OrdinalIgnoreCase) &&
                                  SameMonitorIdentity(entry.MonitorKey, deletedIdentity)))
                .ToList();
            if (keptDefaults.Count != _automationDefaults.Count)
            {
                _automationDefaults = keptDefaults;
                cascaded = true;
            }
            if (legacyBelongsToDeleted)
            {
                _legacyDefaultProfileName = null;
                cascaded = true;
            }
            if (cascaded) await SaveAutomationRulesAsync();
            SetSelectedProfileCore(null);
            RefreshProfilesPageState();
            ProfileStatus = $"已删除预设“{profileName}”。";
        }
        catch (Exception exception) { ProfileStatus = $"删除预设失败：{exception.Message}"; }
    }

    /// <summary>
    /// Asks the owning window to show a modal confirmation, then deletes the preset.
    /// Cancelling or closing the dialog leaves the profile, its rules, the default preset,
    /// and the current selection untouched.
    /// </summary>
    private async Task RequestDeleteProfileAsync()
    {
        if (SelectedProfile is not { } profile) return;
        // Deleting is destructive, so a missing dialog callback means "not confirmed".
        if (ConfirmProfileDeletionAsync is null)
        {
            ProfileStatus = "删除确认对话框不可用，未删除预设。";
            return;
        }
        if (!await ConfirmProfileDeletionAsync(profile.Name)) return;
        await DeleteProfileAsync(profile.Name);
    }

    private async Task ApplyProfileAsync()
    {
        var monitor = SelectedMonitor;
        var profile = SelectedProfile;
        if (monitor is null || profile is null) return;
        await ApplyProfileValuesAsync(monitor, profile, skipInputSource: false);
    }

    /// <summary>
    /// 应用一份预设。两种触发方式语义完全不同：
    /// <paramref name="skipInputSource"/> 为 true 时是<strong>前台应用自动化</strong>（优先级 1），
    /// 值作为候选交给仲裁器；为 false 时是用户在预设页点击<strong>显式应用</strong>，整组设置
    /// 走一次性手动命令，不登记候选、不参与仲裁、不撤销任何字段。
    /// </summary>
    private async Task ApplyProfileValuesAsync(MonitorDescriptor monitor, MonitorProfile profile, bool skipInputSource)
    {
        // 只有前台应用自动化能登记候选；显式应用预设是手动一次性写入。
        var automated = skipInputSource;
        var source = SettingSource.ApplicationAutomation;
        var controls = ContinuousControls.Concat(DiscreteControls).ToDictionary(control => control.Code);
        // One ownership decision for every field kind: a profile captured on another monitor
        // must not partially land here (previously VCP values slipped through ungated).
        var identityMatches = ProfileMonitorMatching.Matches(profile, monitor);
        // Re-evaluated at each use rather than captured once: the display-mode trial and the
        // writes below await, and the user may switch monitors meanwhile — completion
        // feedback must never land on the newly selected monitor's UI state.
        bool IsTargetSelected() => SelectedMonitor?.Id == monitor.Id;
        var issues = new List<string>();
        var applied = 0;

        // 显示模式单独提交：试用/确认最长 15 秒，不能和 DDC 写入挤在同一个门禁批次里。
        // 自动化来源只有试用确认成功后才会留下候选；取消、超时回滚、试用失败都由运行器删除候选。
        // 手动来源只下发一次，不会留下任何候选。
        SettingCandidate? displayModeCandidate = null;
        if (profile.DisplayMode is { } displayMode)
        {
            if (!identityMatches)
                issues.Add("显示模式预设属于另一台显示器，已跳过以避免误应用。");
            else if (automated && !profile.ApplyDisplayModeAutomatically)
                DiagnosticLog.Write("INFO", "profile.display-mode.apply.skipped", $"profile={profile.Name}; reason=automatic-display-mode-switching-disabled");
            else
            {
                var modeResult = automated
                    ? await SubmitAutomatedDisplayModeAsync(monitor, source, displayMode).ConfigureAwait(true)
                    : await SubmitManualDisplayModeAsync(monitor, displayMode).ConfigureAwait(true);
                if (modeResult.Succeeded)
                {
                    applied++;
                    // 只有自动化候选需要回填到下面的“来源替换”列表；手动命令没有候选。
                    if (automated)
                        displayModeCandidate = new SettingCandidate(
                            new SettingKey(monitor.Id, SettingId.DisplayMode),
                            SettingValue.DisplayMode(displayMode));
                }
                else
                {
                    issues.Add($"显示模式：{modeResult.Message}");
                    if (automated)
                    {
                        var modeKey = new SettingKey(monitor.Id, SettingId.DisplayMode);
                        // 试用失败会恢复该来源此前已确认的值；把它带回下面的来源替换，
                        // 避免被当成“本次省略的字段”而撤销。
                        if (_settings.TryGetCandidate(modeKey, source, out var restoredMode))
                            displayModeCandidate = new SettingCandidate(modeKey, restoredMode);
                    }
                }
            }
        }

        // 自动化来源：HDR / VCP / ICC / RGB 合并成一次“来源替换”，列表中没有的旧字段会被撤销，
        // 因此前台应用切换不会把上一份设置留在设备上。
        // 手动来源：整组逐条一次性下发，不撤销、不登记、不缓存“已应用”。
        var candidates = new List<SettingCandidate>();
        var labels = new Dictionary<SettingKey, string>();
        SettingKey? rgbKey = null;
        if (displayModeCandidate is not null)
        {
            // 已确认成功的显示模式候选要保留，否则下面的替换会把它当成旧字段撤销。
            candidates.Add(displayModeCandidate);
            labels[displayModeCandidate.Key] = "显示模式";
        }
        if (profile.HdrEnabled is { } hdrEnabled)
        {
            if (!profile.HdrApplyEnabled)
            {
                DiagnosticLog.Write("INFO", "profile.hdr.apply.skipped", $"profile={profile.Name}; reason=setting-disabled");
            }
            else if (!identityMatches)
            {
                issues.Add("HDR 预设属于另一台显示器，已跳过以避免误应用。");
            }
            else
            {
                // HDR support is per monitor: IsHdrSupported describes the selected monitor
                // only, so a background target is queried through the backend for its own
                // monitor. The probe runs only when HDR will actually be applied, and a
                // failing probe (asleep/disconnected display) degrades to "unsupported"
                // instead of aborting the whole apply.
                bool hdrSupportedForTarget;
                try
                {
                    hdrSupportedForTarget = _displaySettingsBackend is not null &&
                        (IsTargetSelected()
                            ? IsHdrSupported
                            : (await _displaySettingsBackend.GetHdrStateAsync(monitor.Id).ConfigureAwait(true)).IsSupported);
                }
                catch (Exception exception)
                {
                    hdrSupportedForTarget = false;
                    DiagnosticLog.Write("WARN", "profile.hdr.probe.failed", $"profile={profile.Name}; monitor={monitor.Id.Value}; error={exception.Message}");
                }
                if (!hdrSupportedForTarget)
                {
                    issues.Add("当前平台不支持 HDR 控制，已跳过预设中的 HDR 设置。");
                }
                else
                {
                    var key = new SettingKey(monitor.Id, SettingId.Hdr);
                    candidates.Add(new SettingCandidate(key, SettingValue.Toggle(hdrEnabled)));
                    labels[key] = "HDR";
                    DiagnosticLog.Write("INFO", "profile.hdr.apply.started", $"profile={profile.Name}; hdr={hdrEnabled}; automation={skipInputSource}");
                }
            }
        }
        if (!identityMatches)
        {
            issues.Add("预设属于另一台显示器，已跳过 VCP 设置以避免误应用。");
        }
        else foreach (var entry in profile.VcpValues.OrderBy(pair => pair.Key))
        {
            if ((profile.DisabledVcpCodes ?? []).Contains(entry.Key)) continue;
            if (skipInputSource && entry.Key == 0x60)
            {
                DiagnosticLog.Write("INFO", "profile.vcp.apply.skipped", $"profile={profile.Name}; code=0x60; reason=automation-input-source-protected");
                continue;
            }
            // The bound control list describes the selected monitor. When the target is a
            // different monitor (foreground automation applying in the background), the gate
            // cannot be consulted here: emit the candidate by code and let the writer ask
            // the real backend for that monitor.
            var hasControl = controls.TryGetValue(entry.Key, out var control);
            if (IsTargetSelected() && !hasControl)
            {
                issues.Add($"VCP 0x{entry.Key:X2}: 当前显示器没有该控件。");
                continue;
            }

            // 候选交给协调器：写+读回、快照作废与曲线联动都在写入器里完成。
            var key = new SettingKey(monitor.Id, SettingId.Vcp(entry.Key));
            candidates.Add(new SettingCandidate(key, SettingValue.Raw(entry.Value)));
            labels[key] = hasControl && control is not null ? $"{control.Name} (0x{entry.Key:X2})" : $"VCP 0x{entry.Key:X2}";
        }

        if (profile.ColorProfilePath is { } colorProfilePath && profile.RgbGainAdjustment is null && profile.ColorProfileEnabled)
        {
            if (!identityMatches)
            {
                issues.Add("ICC 配置文件属于另一台显示器，已跳过以避免误应用。");
                DiagnosticLog.Write("WARN", "profile.icc.apply.skipped", $"profile={profile.Name}; monitor={monitor.Id.Value}; colorProfile={colorProfilePath}; reason=monitor-identity-mismatch; automation={skipInputSource}");
            }
            else if (_displayColorProfileService?.IsSupported != true)
            {
                issues.Add("当前平台不支持 ICC 配置文件应用。");
                DiagnosticLog.Write("WARN", "profile.icc.apply.skipped", $"profile={profile.Name}; monitor={monitor.Id.Value}; colorProfile={colorProfilePath}; reason=platform-unsupported; automation={skipInputSource}");
            }
            else if (GetSelectedDisplayName(monitor) is null)
            {
                // 名称无法确定：仍然登记候选，由写入器返回同一条错误文案。
                var key = new SettingKey(monitor.Id, SettingId.IccProfile);
                candidates.Add(new SettingCandidate(key, SettingValue.ProfilePath(colorProfilePath)));
                labels[key] = "ICC 配置文件";
            }
            else
            {
                var key = new SettingKey(monitor.Id, SettingId.IccProfile);
                candidates.Add(new SettingCandidate(key, SettingValue.ProfilePath(colorProfilePath)));
                labels[key] = "ICC 配置文件";
                DiagnosticLog.Write("INFO", "profile.icc.apply.started", $"profile={profile.Name}; display={GetSelectedDisplayName(monitor)}; colorProfile={colorProfilePath}; automation={skipInputSource}");
            }
        }
        else if (profile.ColorProfilePath is not null && profile.RgbGainAdjustment is not null)
        {
            DiagnosticLog.Write("WARN", "profile.color.settings.conflict", $"profile={profile.Name}; colorProfile={profile.ColorProfilePath}; rgb={profile.RgbGainAdjustment}; policy=rgb-adjustment-takes-precedence");
        }

        if (profile.RgbGainAdjustment is { } rgb && profile.RgbEnabled)
        {
            if (!identityMatches)
            {
                issues.Add("RGB 校准属于另一台显示器，已跳过以避免误应用。");
            }
            else if (_displayColorProfileService?.IsSupported != true)
            {
                issues.Add("当前平台不支持 RGB ICC 校准。");
            }
            else if (IsTargetSelected() && (!_supportsVcgtAdjustment || !_calibrationLoaderEnabled))
            {
                // Those flags describe the selected monitor; for a background target the
                // per-key writer validates VCGT support against the real backend instead.
                issues.Add("当前显示器或 Windows 校准加载器不支持 VCGT，已跳过 RGB 校准。");
            }
            else
            {
                var displayName = GetSelectedDisplayName(monitor);
                if (displayName is null)
                {
                    issues.Add("RGB 校准：无法确定显示器名称。");
                }
                else
                {
                    var hdrState = _displaySettingsBackend is null
                        ? null
                        : await _displaySettingsBackend.GetHdrStateAsync(monitor.Id).ConfigureAwait(true);
                    if (hdrState?.IsEnabled == true)
                    {
                        DiagnosticLog.Write("WARN", "profile.rgb.apply.skipped", $"profile={profile.Name}; display={displayName}; reason=hdr-enabled");
                        issues.Add("当前 HDR 已开启，已跳过 SDR RGB 校准。");
                    }
                    else if (!IsTargetSelected())
                    {
                        // 基底文件下拉只描述当前选中的显示器；后台目标无法取得其选择。
                        issues.Add("RGB 校准：后台显示器没有可用的基底文件选择，已跳过。");
                        DiagnosticLog.Write("WARN", "profile.rgb.apply.skipped", $"profile={profile.Name}; monitor={monitor.Id.Value}; reason=background-target-no-base-selection; automation={skipInputSource}");
                    }
                    else if (_selectedRgbBaseProfile is not { } pickedBase)
                    {
                        // 没有自动基底选择：RGB 生成只使用色彩管理页下拉选中的基底文件。
                        issues.Add("RGB 校准：未选择基底文件，已跳过。");
                        DiagnosticLog.Write("WARN", "profile.rgb.apply.skipped", $"profile={profile.Name}; monitor={monitor.Id.Value}; reason=no-base-selected; automation={skipInputSource}");
                    }
                    else
                    {
                        // RGB 增益是一个原子设置：三通道合成一个候选，绝不拆成三次设备写入。
                        var key = new SettingKey(monitor.Id, SettingId.RgbGain);
                        candidates.Add(new SettingCandidate(
                            key,
                            SettingValue.Rgb(rgb.RedPercent, rgb.GreenPercent, rgb.BluePercent, null, pickedBase.Path)));
                        labels[key] = "RGB 校准";
                        rgbKey = key;
                    }
                }
            }
        }

        // 自动化来源一次替换整组候选：撤销旧字段与写入新字段在同一次仲裁里完成；
        // 候选列表为空也必须调用，空列表会把该来源在这台显示器上的旧字段全部撤销。
        // 手动来源逐条一次性下发：空列表什么也不做，绝不撤销任何字段。
        IReadOnlyDictionary<SettingKey, SettingWriteResult> results;
        try
        {
            results = automated
                ? await ReplaceSourceCandidatesAsync(monitor.Id, source, candidates).ConfigureAwait(true)
                : await SubmitManualCandidatesAsync(monitor.Id, candidates).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // 自动化替换途中被取消：已确认成功的显示模式候选必须一并撤销，
            // 否则会留下一个没有来源兜底的残留候选继续压制手动设置。
            if (automated && displayModeCandidate is { } canceledMode)
                await RemoveCandidateAsync(canceledMode.Key, source, CancellationToken.None).ConfigureAwait(true);
            throw;
        }
        catch (Exception exception)
        {
            DiagnosticLog.Write("ERROR", "profile.candidates.replace_failed", $"profile={profile.Name}; display={monitor.Id.Value}; automated={automated}; error={exception}");
            if (automated && displayModeCandidate is { } failedMode)
                await RemoveCandidateAsync(failedMode.Key, source, CancellationToken.None).ConfigureAwait(true);
            throw;
        }

        if (results is not null)
        {
            foreach (var candidate in candidates)
            {
                // RGB 增益单独汇报（它是一个原子设置）。
                if (candidate.Key.SettingId.Kind is SettingKind.RgbGain) continue;
                if (!results.TryGetValue(candidate.Key, out var result)) continue;

                var candidateKey = candidate.Key;
                var label = labels.TryGetValue(candidateKey, out var text) ? text : candidateKey.SettingId.ToString();
                if (result.Succeeded)
                {
                    applied++;
                    if (candidateKey.SettingId.Kind is SettingKind.Hdr)
                    {
                        // IsHdrEnabled describes the selected monitor only; a background target
                        // must not overwrite the value shown for the monitor being viewed.
                        if (IsTargetSelected() && result.AppliedValue is { } appliedHdr && appliedHdr.TryGetToggle(out var isEnabled))
                            AdoptHdrEnabled(isEnabled);
                        DiagnosticLog.Write("INFO", "profile.hdr.apply.completed", $"profile={profile.Name}; hdr={result.AppliedValue}; automation={skipInputSource}");
                    }
                    else if (candidateKey.SettingId.Kind is SettingKind.Vcp)
                    {
                        if (result.AppliedValue is { } appliedVcp && appliedVcp.TryGetRaw(out var raw))
                        {
                            if (IsTargetSelected() && controls.TryGetValue(candidateKey.SettingId.VcpCode, out var control))
                                control.SetReadValue(raw);
                            _curveScheduler?.NotifyExternalVcpWrite(monitor.Id, candidateKey.SettingId.VcpCode, raw, true);
                        }
                    }
                    else if (candidateKey.SettingId.Kind is SettingKind.IccProfile)
                    {
                        DiagnosticLog.Write("INFO", "profile.icc.apply.completed", $"profile={profile.Name}; activeProfile={result.AppliedValue}; automation={skipInputSource}");
                    }

                    continue;
                }

                // 被压住 / 失败 / 无候选：一律如实汇报，不能当成成功。
                issues.Add($"{label}: {result.Message}");
                if (candidateKey.SettingId.Kind is SettingKind.Hdr)
                {
                    if (result.Outcome == SettingWriteOutcome.Failed)
                        DiagnosticLog.Write("ERROR", "profile.hdr.apply.failed", $"profile={profile.Name}; error={result.Message}");
                    else
                        DiagnosticLog.Write("INFO", "profile.hdr.apply.skipped", $"profile={profile.Name}; reason={result.Outcome}; message={result.Message}");
                }
                else if (candidateKey.SettingId.Kind is SettingKind.Vcp)
                {
                    DiagnosticLog.Write("WARN", "profile.vcp.apply.skipped", $"profile={profile.Name}; code=0x{candidateKey.SettingId.VcpCode:X2}; outcome={result.Outcome}; message={result.Message}");
                    _curveScheduler?.NotifyExternalVcpWrite(monitor.Id, candidateKey.SettingId.VcpCode, null, false);
                }
                else if (candidateKey.SettingId.Kind is SettingKind.IccProfile)
                {
                    if (result.Outcome == SettingWriteOutcome.Failed)
                        DiagnosticLog.Write("ERROR", "profile.icc.apply.failed", $"profile={profile.Name}; monitor={monitor.Id.Value}; automation={skipInputSource}; error={result.Message}");
                    else
                        DiagnosticLog.Write("INFO", "profile.icc.apply.skipped", $"profile={profile.Name}; monitor={monitor.Id.Value}; reason={result.Outcome}; automation={skipInputSource}");
                }
            }

            if (rgbKey is { } key)
            {
                var result = results.TryGetValue(key, out var found)
                    ? found
                    : SettingWriteResult.Failed("没有生成候选。");
                if (!result.Succeeded)
                {
                    issues.Add($"RGB 校准：{result.Message}");
                    DiagnosticLog.Write("ERROR", "profile.rgb.apply.failed", $"profile={profile.Name}; monitor={monitor.Id.Value}; automation={skipInputSource}; error={result.Message}");
                }
                else if (profile.RgbGainAdjustment is { } gains)
                {
                    // The RGB percent fields are selected-monitor state; for a background target
                    // only the outcome is recorded.
                    if (IsTargetSelected())
                    {
                        // 单向采纳：已应用镜像与草稿经 Core setter 一起移动（不置脏、不经
                        // 公开 setter）。预览仅当增益与采纳前的草稿不同才显式调度一次——
                        // 与重构前“公开 setter 仅在值变化时调度”的可观察行为一致；重复应用
                        // 相同增益不再发无意义的预览并覆盖状态行（值变化时预览文案约 350ms
                        // 后覆盖状态行仍为既知怪癖）。
                        var previousDraft = new RgbGainAdjustment(_redRgbGainPercent, _greenRgbGainPercent, _blueRgbGainPercent);
                        AdoptAppliedRgbGains(gains);
                        if (gains != previousDraft) ScheduleRgbPreview();
                    }
                    DiagnosticLog.Write("INFO", "profile.rgb.apply.completed", $"profile={profile.Name}; red={gains.RedPercent}; green={gains.GreenPercent}; blue={gains.BluePercent}; automation={skipInputSource}");
                    applied++;
                }
            }
        }
        var summary = issues.Count == 0
            ? $"已应用预设“{profile.Name}”，共 {applied} 项。"
            : $"预设部分应用：成功 {applied} 项，失败 {issues.Count} 项。\n" + string.Join("\n", issues);
        if (skipInputSource) AutomationStatus = summary;
        else ProfileStatus = summary;
    }

    /// <summary>
    /// VCP red/green/blue gain values (0x16/0x18/0x1A) stay in the saved profile for
    /// compatibility, but they are deliberately not shown as individual rows here. RGB
    /// calibration is managed as a single design-defined setting and on the color page.
    /// </summary>
    private static readonly byte[] HiddenProfileSettingVcpCodes = [0x16, 0x18, 0x1A];

    private void RebuildProfileSettingItems(MonitorProfile? profile)
    {
        // A background capability/mode refresh must not discard edits that are already
        // in progress.
        if (IsEditingProfile) return;
        ProfileSettingItems.Clear();
        SelectedProfileSetting = null;
        AvailableProfileDisplayModes.Clear();
        foreach (var availableMode in _availableDisplayModes) AvailableProfileDisplayModes.Add(availableMode);
        if (profile is null)
        {
            return;
        }
        // When the selected monitor does not match the preset's monitor, the live controls
        // belong to a different device and their options/maximums cannot be trusted for editing.
        // Preserve saved values as read-only until the matching monitor is selected.
        var monitorMismatch = SelectedMonitor is { } monitor &&
            !ProfileMonitorMatching.Matches(profile, monitor);
        var editableForCurrentMonitor = !monitorMismatch;
        var disabledCodes = profile.DisabledVcpCodes ?? [];
        foreach (var item in profile.VcpValues.OrderBy(pair => pair.Key))
        {
            if (HiddenProfileSettingVcpCodes.Contains(item.Key)) continue;
            var control = ContinuousControls.Concat(DiscreteControls).FirstOrDefault(candidate => candidate.Code == item.Key);
            var name = item.Key == 0x14 ? "色温" : control?.DisplayName ?? $"VCP 0x{item.Key:X2}";
            // IsEnabled reflects the stored disabled state only; editability is separate.
            var isEnabled = !disabledCodes.Contains(item.Key);
            ProfileSettingItemViewModel setting;
            if (control is { IsContinuous: true })
            {
                // Brightness/contrast and similar continuous VCP values are edited with a
                // 0–100 slider per UI-DESIGN.md section 5, mapped to the hardware VCP range.
                // VcpControlViewModel.Maximum is a double that always holds a whole uint value
                // (it is computed from Math.Max(1u, maximum) in the constructor), so the cast is safe.
                var maximum = control?.Maximum is { } m ? (uint)m : 100u;
                setting = new ProfileSettingItemViewModel(
                    $"vcp:{item.Key:X2}", name, item.Value.ToString(), isEnabled, item.Key,
                    usesSlider: true, vcpMaximum: maximum,
                    canEditForCurrentMonitor: editableForCurrentMonitor);
            }
            else
            {
                setting = new ProfileSettingItemViewModel($"vcp:{item.Key:X2}", name, item.Value.ToString(), isEnabled, item.Key,
                    canEditForCurrentMonitor: editableForCurrentMonitor);
                if (control is { IsContinuous: false })
                {
                    // Use only the live options reported by the selected monitor. Never fall back to
                    // the static Describe(...) list, which can contain values the monitor does not support.
                    var options = control.Options.ToArray();
                    foreach (var option in options) setting.AddOption(option.Value.ToString(), option.LocalizedLabel);
                    if (options.All(option => option.Value != item.Value))
                        setting.AddOption(item.Value.ToString(), $"当前值 0x{item.Value:X2}（未映射，不可用）", isAvailable: false);
                }
            }
            ProfileSettingItems.Add(setting);
        }
        if (profile.RgbGainAdjustment is { } rgb)
            ProfileSettingItems.Add(new ProfileSettingItemViewModel("rgb", "RGB 校准", $"{rgb.RedPercent},{rgb.GreenPercent},{rgb.BluePercent}", profile.RgbEnabled,
                canEditForCurrentMonitor: editableForCurrentMonitor));
        if (profile.ColorProfilePath is { } path)
        {
            var setting = new ProfileSettingItemViewModel("icc", "ICC 配置文件", path, profile.ColorProfileEnabled,
                canEditForCurrentMonitor: editableForCurrentMonitor);
            AddIccOptions(setting);
            ProfileSettingItems.Add(setting);
        }
        if (profile.DisplayMode is { } savedDisplayMode)
        {
            var selectedMode = AvailableProfileDisplayModes.FirstOrDefault(mode =>
                mode.Width == savedDisplayMode.Width && mode.Height == savedDisplayMode.Height &&
                mode.BitsPerPixel == savedDisplayMode.BitsPerPixel && mode.RefreshRateNumerator == savedDisplayMode.RefreshRateNumerator &&
                mode.RefreshRateDenominator == savedDisplayMode.RefreshRateDenominator && mode.ScanLineOrdering == savedDisplayMode.ScanLineOrdering &&
                mode.Orientation == savedDisplayMode.Orientation);
            var savedLabel = $"{savedDisplayMode.Width} × {savedDisplayMode.Height} @ {savedDisplayMode.RefreshRateNumerator / (double)savedDisplayMode.RefreshRateDenominator:0.##} Hz";
            var setting = new ProfileSettingItemViewModel("display-mode", "分辨率与刷新率", selectedMode?.ModeId ?? "", profile.ApplyDisplayModeAutomatically,
                canEditForCurrentMonitor: editableForCurrentMonitor && CanAutomateSelectedProfileDisplayMode);
            AddDisplayModeOptions(setting);
            if (selectedMode is null)
                setting.AddOption("unsupported-saved-mode", $"{savedLabel}（当前不可用）");
            else
                setting.Value = selectedMode.ModeId;
            ProfileSettingItems.Add(setting);
        }
        if (profile.HdrEnabled is { } savedHdr && _displaySettingsBackend is not null && IsHdrSupported)
        {
            var hdrSetting = new ProfileSettingItemViewModel("hdr", "HDR", savedHdr ? "开启" : "关闭", profile.HdrApplyEnabled,
                canEditForCurrentMonitor: editableForCurrentMonitor);
            hdrSetting.AddOption("开启", "开启");
            hdrSetting.AddOption("关闭", "关闭");
            ProfileSettingItems.Add(hdrSetting);
        }
    }

    private bool SelectedMonitorIsMismatched(MonitorProfile profile) =>
        SelectedMonitor is { } monitor && !ProfileMonitorMatching.Matches(profile, monitor);

    private void AddIccOptions(ProfileSettingItemViewModel setting)
    {
        foreach (var colorProfile in DisplayColorProfiles)
            setting.AddOption(colorProfile.Path, colorProfile.IsDefault ? $"{colorProfile.Name}（默认）" : colorProfile.Name);
        if (!setting.Options.Any(option => string.Equals(option.Value, setting.Value, StringComparison.OrdinalIgnoreCase)))
            setting.AddOption(setting.Value, Path.GetFileName(setting.Value));
    }

    private void AddDisplayModeOptions(ProfileSettingItemViewModel setting)
    {
        foreach (var mode in AvailableProfileDisplayModes)
        {
            var label = $"{mode.Width} × {mode.Height} @ {mode.RefreshRateHz} Hz" + (mode.IsCurrent ? "（当前）" : "");
            setting.AddOption(mode.ModeId, label);
        }
    }

    private async Task BeginEditProfileAsync()
    {
        if (SelectedProfile is not { } profile) return;
        if (_displayColorProfileService?.IsSupported == true)
        {
            await LoadDisplayColorProfilesAsync();
            RebuildProfileSettingItems(profile);
        }
        _draftProfile = profile with
        {
            VcpValues = new Dictionary<byte, uint>(profile.VcpValues),
            DisabledVcpCodes = profile.DisabledVcpCodes?.ToArray()
        };
        DraftProfileName = profile.Name;
        // When the preset belongs to another monitor, editors stay read-only and no stored
        // value or enabled flag may be mutated. Allow renaming only while preserving everything else.
        var editingAllowedForProfile = !SelectedMonitorIsMismatched(profile);
        foreach (var item in ProfileSettingItems)
        {
            var editableByMode = item.Key != "display-mode" || CanAutomateSelectedProfileDisplayMode;
            item.CanEdit = editingAllowedForProfile && item.CanEditForCurrentMonitor && editableByMode;
        }
        if (!editingAllowedForProfile)
            ProfileStatus = $"所选预设属于另一台显示器（{profile.MonitorIdentity}），当前显示器不可编辑其设置；仅可重命名。";
        IsEditingProfile = true;
        NotifyProfilesPageDerivedState();
    }

    private async Task SaveProfileEditsAsync()
    {
        if (_draftProfile is not { } draft || string.IsNullOrWhiteSpace(DraftProfileName)) return;
        // The edit's original profile is the draft captured at BeginEdit, identified by name.
        // SelectedProfile is deliberately not consulted here: a monitor switch mid-edit may
        // have repointed the selection, and saving must still operate on this profile.
        var originalName = draft.Name;
        // When the selected monitor doesn't match the preset's monitor, live controls belong to
        // a different device; skip option/range validation and preserve saved values as-is.
        var monitorMismatch = SelectedMonitorIsMismatched(draft);
        var vcp = new Dictionary<byte, uint>();
        var disabled = new List<byte>();
        foreach (var item in ProfileSettingItems)
        {
            if (item.VcpCode is { } code)
            {
                if (!uint.TryParse(item.Value, out var value)) { ProfileStatus = $"{item.Name} 的值必须是非负整数。"; return; }
                if (!monitorMismatch)
                {
                    var control = ContinuousControls.Concat(DiscreteControls).FirstOrDefault(candidate => candidate.Code == code);
                    if (control is { IsContinuous: true } && value > control.Maximum)
                    { ProfileStatus = $"{item.Name} 的值不能超过 {control.Maximum:0}。"; return; }
                    if (control is { IsContinuous: false } && control.Options.All(option => option.Value != value))
                    { ProfileStatus = $"{item.Name} 的值不在当前显示器支持的选项中。"; return; }
                }
                vcp[code] = value;
                if (!item.IsEnabled) disabled.Add(code);
            }
        }
        // The RGB gain rows (0x16/0x18/0x1A) are intentionally hidden from the editor.
        // Carry their stored values and enabled flags through unchanged so editing or
        // removing other rows can never silently delete them from the profile.
        foreach (var code in HiddenProfileSettingVcpCodes)
        {
            if (!draft.VcpValues.TryGetValue(code, out var hiddenValue)) continue;
            vcp[code] = hiddenValue;
            if ((draft.DisabledVcpCodes ?? []).Contains(code)) disabled.Add(code);
        }
        try
        {
            draft = draft with
            {
                Name = DraftProfileName.Trim(), VcpValues = vcp, DisabledVcpCodes = disabled,
                HdrEnabled = GetEditedHdrEnabled(ProfileSettingItems),
                HdrApplyEnabled = ProfileSettingItems.FirstOrDefault(item => item.Key == "hdr")?.IsEnabled ?? draft.HdrApplyEnabled,
                RgbGainAdjustment = GetEditedRgb(ProfileSettingItems),
                ColorProfilePath = GetEditedColorProfilePath(ProfileSettingItems),
                DisplayMode = GetEditedDisplayMode(ProfileSettingItems, draft),
                RgbEnabled = ProfileSettingItems.FirstOrDefault(item => item.Key == "rgb")?.IsEnabled ?? draft.RgbEnabled,
                ColorProfileEnabled = ProfileSettingItems.FirstOrDefault(item => item.Key == "icc")?.IsEnabled ?? draft.ColorProfileEnabled,
                ApplyDisplayModeAutomatically = ProfileSettingItems.FirstOrDefault(item => item.Key == "display-mode")?.IsEnabled ?? draft.ApplyDisplayModeAutomatically
            };
            if (!string.Equals(draft.Name, originalName, StringComparison.OrdinalIgnoreCase) &&
                Profiles.Any(item => string.Equals(item.Name, draft.Name, StringComparison.OrdinalIgnoreCase) &&
                                     SameMonitorIdentity(item.MonitorIdentity, draft.MonitorIdentity)))
            { ProfileStatus = "已有同名预设，请更换名称。"; return; }
            await _profileStore.SaveAsync(draft);
            var cascaded = false;
            if (!string.Equals(originalName, draft.Name, StringComparison.OrdinalIgnoreCase))
            {
                // Names that sanitize to the same file share it: the save above already
                // rewrote that file, so deleting the "old" name would delete the new draft.
                if (!ProfileStore.ShareProfileFile(originalName, draft.Name) &&
                    !await _profileStore.DeleteAsync(originalName, draft.MonitorIdentity))
                    throw new FileNotFoundException($"已另存为“{draft.Name}”，但无法移除旧名称“{originalName}”的文件。");
                foreach (var oldRule in AutomationRules.Where(rule =>
                    string.Equals(rule.ProfileName, originalName, StringComparison.OrdinalIgnoreCase) &&
                    SameMonitorIdentity(KeyOfRule(rule), draft.MonitorIdentity)).ToArray())
                {
                    var ruleIndex = AutomationRules.IndexOf(oldRule);
                    AutomationRules[ruleIndex] = oldRule with { ProfileName = draft.Name };
                    if (ReferenceEquals(SelectedAutomationRule, oldRule)) SelectedAutomationRule = AutomationRules[ruleIndex];
                    cascaded = true;
                }
                // Per-monitor defaults and the legacy slot reference profiles by name too;
                // rename them in place (their monitor keys do not change with the name).
                var renamedDefaults = _automationDefaults
                    .Select(entry => string.Equals(entry.ProfileName, originalName, StringComparison.OrdinalIgnoreCase) &&
                                     SameMonitorIdentity(entry.MonitorKey, draft.MonitorIdentity)
                        ? entry with { ProfileName = draft.Name }
                        : entry)
                    .ToList();
                if (renamedDefaults.Zip(_automationDefaults).Any(pair => !ReferenceEquals(pair.First, pair.Second)))
                {
                    _automationDefaults = renamedDefaults;
                    cascaded = true;
                }
                if (string.Equals(_legacyDefaultProfileName, originalName, StringComparison.OrdinalIgnoreCase) &&
                    Profiles.Any(profile => string.Equals(profile.Name, _legacyDefaultProfileName, StringComparison.OrdinalIgnoreCase) &&
                                            SameMonitorIdentity(profile.MonitorIdentity, draft.MonitorIdentity)))
                {
                    _legacyDefaultProfileName = draft.Name;
                    cascaded = true;
                }
            }
            if (cascaded) await SaveAutomationRulesAsync();

            var oldProfile = Profiles.FirstOrDefault(item =>
                string.Equals(item.Name, originalName, StringComparison.OrdinalIgnoreCase) &&
                SameMonitorIdentity(item.MonitorIdentity, draft.MonitorIdentity));
            var oldIndex = oldProfile is not null ? Profiles.IndexOf(oldProfile) : -1;
            if (oldIndex >= 0) Profiles[oldIndex] = draft; else Profiles.Add(draft);
            foreach (var item in ProfileSettingItems) item.CanEdit = false;
            // Leave editing mode before the rebuild so the setting items are regenerated from
            // the saved draft (the rebuild early-returns while editing to protect the draft).
            IsEditingProfile = false;
            _draftProfile = null;
            RefreshProfilesPageState(draft);
            ProfileStatus = $"已保存预设“{draft.Name}”的修改。";
        }
        catch (Exception exception) { ProfileStatus = $"保存预设失败：{exception.Message}"; }
    }

    private static RgbGainAdjustment? GetEditedRgb(IEnumerable<ProfileSettingItemViewModel> items)
    {
        var item = items.FirstOrDefault(setting => setting.Key == "rgb");
        if (item is null) return null;
        var parts = item.Value.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != 3 || !int.TryParse(parts[0], out var red) || !int.TryParse(parts[1], out var green) || !int.TryParse(parts[2], out var blue) ||
            red is < 50 or > 150 || green is < 50 or > 150 || blue is < 50 or > 150)
            throw new InvalidOperationException("RGB 校准格式应为 R,G,B，且每项范围为 50–150，例如 100,100,100。");
        return new RgbGainAdjustment(red, green, blue);
    }

    private static bool? GetEditedHdrEnabled(IEnumerable<ProfileSettingItemViewModel> items)
    {
        var item = items.FirstOrDefault(setting => setting.Key == "hdr");
        if (item is null) return null;
        var value = item.Value.Trim();
        return value switch
        {
            "开启" or "On" or "true" or "1" => true,
            "关闭" or "Off" or "false" or "0" => false,
            _ => throw new InvalidOperationException("HDR 设置值应为开启或关闭。")
        };
    }

    private static string? GetEditedColorProfilePath(IEnumerable<ProfileSettingItemViewModel> items)
    {
        var item = items.FirstOrDefault(setting => setting.Key == "icc");
        if (item is null) return null;
        var path = item.Value.Trim();
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new InvalidOperationException("ICC 配置文件路径无效或文件不存在。");
        return path;
    }

    private DisplayModePreference? GetEditedDisplayMode(IEnumerable<ProfileSettingItemViewModel> items, MonitorProfile profile)
    {
        var item = items.FirstOrDefault(setting => setting.Key == "display-mode");
        if (item is null) return null;
        var mode = AvailableProfileDisplayModes.FirstOrDefault(candidate => string.Equals(candidate.ModeId, item.Value, StringComparison.Ordinal));
        if (mode is null)
        {
            if (profile.DisplayMode is not null) return profile.DisplayMode;
            throw new InvalidOperationException("请选择此预设要保存的分辨率和刷新率。");
        }
        return new DisplayModePreference(mode.Width, mode.Height, mode.BitsPerPixel, mode.RefreshRateNumerator,
            mode.RefreshRateDenominator, mode.ScanLineOrdering, mode.Orientation);
    }

    private async Task CancelProfileEditsAsync()
    {
        if (ConfirmDiscardProfileEditsAsync is not null && !await ConfirmDiscardProfileEditsAsync())
            return;
        await DiscardProfileEditsAsync();
    }

    private Task DiscardProfileEditsAsync()
    {
        IsEditingProfile = false;
        _draftProfile = null;
        if (SelectedProfile is { } profile) DraftProfileName = profile.Name;
        RefreshProfilesPageState();
        return Task.CompletedTask;
    }

    private async Task LoadAutomationRulesAsync()
    {
        try
        {
            _isLoadingAutomationSettings = true;
            var settings = await _automationRuleStore.LoadAsync();
            AutomationRules.Clear();
            foreach (var rule in settings.Rules) AutomationRules.Add(rule);
            _automationDefaults = settings.Defaults;
            _legacyDefaultProfileName = settings.LegacyDefaultProfileName;
            if (_selectedAutomationRule is not null && !AutomationRules.Contains(_selectedAutomationRule))
                _selectedAutomationRule = null;
            SetAutomationEnabledCore(settings.IsEnabled && IsAutomationSupported);
            RefreshProfilesPageState();
            AutomationStatus = IsAutomationSupported
                ? $"已加载 {AutomationRules.Count} 条应用规则。自动切换{(_isAutomationEnabled ? "已启用" : "已关闭")}。"
                : "此平台暂不支持前台应用监控。";
        }
        catch (Exception exception) { AutomationStatus = $"读取自动化规则失败：{exception.Message}"; }
        finally { _isLoadingAutomationSettings = false; }
    }

    private async Task AddAutomationRuleAsync()
    {
        if (AddAutomationRuleDialogAsync is null || VisibleProfiles.Count == 0) return;
        var selection = await AddAutomationRuleDialogAsync(VisibleProfiles.ToArray(), DefaultAutomationProfile?.Name);
        if (selection is null || string.IsNullOrWhiteSpace(selection.Value.ExecutablePath) || string.IsNullOrWhiteSpace(selection.Value.ProfileName)) return;
        var profile = FindProfileByName(selection.Value.ProfileName, SelectedMonitor);
        if (profile is null) return;
        ReplaceAutomationRule(selection.Value.ExecutablePath, profile);
        await SaveAutomationRulesAsync();
        AutomationStatus = $"已将 {Path.GetFileName(selection.Value.ExecutablePath)} 绑定到预设“{profile.Name}”。";
    }

    private void ReplaceAutomationRule(string path, MonitorProfile profile)
    {
        // One rule per executable *per monitor*: replacing touches only the rule addressing
        // this profile's monitor (a keyless legacy rule counts as addressing its profile's).
        // Stamp with the owning monitor's slot id (the dialog only offers the selected
        // monitor's profiles), so the rule addresses the monitor as currently identified.
        var monitorKey = SelectedMonitor is { } monitor && ProfileMonitorMatching.Matches(profile, monitor)
            ? ProfileMonitorMatching.KeyOf(monitor)
            : profile.MonitorIdentity;
        var existing = AutomationRules.FirstOrDefault(rule =>
            string.Equals(rule.ExecutablePath, path, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(KeyOfRule(rule), monitorKey, StringComparison.OrdinalIgnoreCase));
        if (existing is not null) AutomationRules.Remove(existing);
        var rule = new ApplicationProfileRule(path, profile.Name, MonitorKey: monitorKey);
        AutomationRules.Add(rule);
        SetSelectedAutomationRuleCore(rule);
        RefreshProfilesPageState();
    }

    // Known limitation (accepted, see plan.md TODO): a keyless rule whose named profile is
    // deleted is not cascade-removed. Resolution is by name through Profiles, so after the
    // reload it either resolves to nothing or to a same-named survivor twin. Keyed rules
    // always cascade correctly by their stamped MonitorKey.
    private string? KeyOfRule(ApplicationProfileRule rule)
    {
        if (!string.IsNullOrWhiteSpace(rule.MonitorKey)) return rule.MonitorKey;
        var profile = Profiles.FirstOrDefault(item => string.Equals(item.Name, rule.ProfileName, StringComparison.Ordinal)) ??
                      Profiles.FirstOrDefault(item => string.Equals(item.Name, rule.ProfileName, StringComparison.OrdinalIgnoreCase));
        return profile?.MonitorIdentity;
    }

    private async Task RemoveAutomationRuleAsync()
    {
        if (SelectedAutomationRule is not { } rule) return;
        AutomationRules.Remove(rule);
        await SaveAutomationRulesAsync();
        RefreshProfilesPageState();
        AutomationStatus = $"已删除应用规则“{rule.ExecutablePath}”。";
    }

    private async Task SaveAutomationRulesAsync()
    {
        if (_isLoadingAutomationSettings) return;
        try { await _automationRuleStore.SaveAsync(new ApplicationAutomationSettings(AutomationRules.ToArray(), _automationDefaults, IsAutomationEnabled, _legacyDefaultProfileName)); }
        catch (Exception exception) { AutomationStatus = $"保存自动化规则失败：{exception.Message}"; }
    }

    private bool CanAddAutomationRule() => IsAutomationSupported && VisibleProfiles.Count > 0;

    private void RaiseAutomationCommands()
    {
        if (AddAutomationRuleCommand is AsyncCommand command) command.RaiseCanExecuteChanged();
    }

    private async Task StartForegroundTrackingAsync()
    {
        try { await _foregroundApplicationMonitor!.StartAsync(); }
        catch (Exception exception) { AutomationStatus = $"无法监听前台程序：{exception.Message}"; }
    }

    private async Task SetAutomationEnabledAsync(bool enabled)
    {
        if (_foregroundApplicationMonitor is null)
        {
            AutomationStatus = "此平台暂不支持前台应用监控。";
            _isAutomationEnabled = false;
            OnPropertyChanged(nameof(IsAutomationEnabled));
            await RevokeAutomationCandidatesAsync("platform-unsupported");
            return;
        }
        if (enabled)
        {
            AutomationStatus = "前台应用自动切换已启用；优先使用应用规则，未命中时应用默认预设。";
            // 打开开关后不能等到下一次前台切换：立即按当前前台程序应用一次，
            // 复用前台切换的同一处理路径（规则/默认预设、去重、撤销与日志都一致）。
            await ApplyCurrentForegroundAutomationAsync();
            return;
        }
        _lastAutomationKeys.Clear();
        AutomationStatus = "前台应用自动切换已关闭。";
        // 关闭自动化必须撤销它在这台/这些显示器上的候选，否则它会继续压住手动设置与曲线。
        // 与打开时的立即刷新共用应用门：等待正在进行的应用结束后再撤销，避免撤销先发生、
        // 随后旧应用又把候选写回来；若期间又被重新打开，则保留新启用流程的结果。
        await _automationApplyGate.WaitAsync();
        try
        {
            if (!IsAutomationEnabled)
                await RevokeAutomationCandidatesAsync("automation-disabled");
        }
        finally { _automationApplyGate.Release(); }
    }

    /// <summary>
    /// Reads the current foreground executable and feeds it through the same automation path as a
    /// real foreground switch. The apply gate serializes this with pending switch events, and the
    /// shared key check makes the second of two identical requests a no-op.
    /// </summary>
    private async Task ApplyCurrentForegroundAutomationAsync()
    {
        // Read the foreground inside the gate: a switch event that is already applying must
        // finish first, otherwise this refresh could apply a stale app after a newer one.
        await _automationApplyGate.WaitAsync();
        try
        {
            string? executablePath;
            try
            {
                executablePath = await _foregroundApplicationMonitor!.GetCurrentForegroundExecutablePathAsync();
            }
            catch (Exception exception)
            {
                DiagnosticLog.Write("ERROR", "automation.foreground.current.failed", $"error={exception.Message}");
                return;
            }
            if (string.IsNullOrWhiteSpace(executablePath))
            {
                DiagnosticLog.Write("INFO", "automation.foreground.current-ignored", "reason=no-foreground-window");
                return;
            }
            await ApplyForegroundAutomationCoreAsync(executablePath);
        }
        finally { _automationApplyGate.Release(); }
    }

    /// <summary>
    /// 撤销前台应用自动化在全部显示器上的候选，并让每个键重新仲裁到下一个有效来源。
    /// 关闭自动化、规则不再命中且没有默认预设、目标预设不存在时都必须调用。
    /// </summary>
    private async Task RevokeAutomationCandidatesAsync(string reason, IReadOnlyCollection<MonitorId>? onlyMonitors = null)
    {
        // 逐台显示器取门禁并在完成回退后立即释放；不跨显示器同时持锁，
        // 且按 MonitorId 排序，避免与其它批量操作形成相反锁序。
        // 目标解析只撤销未命中的显示器（onlyMonitors），其余情况仍全量撤销。
        var monitorIds = Monitors.Select(monitor => monitor.Id)
            .Concat(_monitorGates.Keys)
            .Concat(_settings.ResolvedSnapshot.Keys.Select(key => key.MonitorId))
            .Distinct()
            .Where(id => onlyMonitors is null || onlyMonitors.Contains(id))
            .OrderBy(id => id.Value, StringComparer.Ordinal)
            .ToArray();
        var removedCount = 0;
        foreach (var monitorId in monitorIds)
        {
            var gate = MonitorGate(monitorId);
            await gate.WaitAsync(CancellationToken.None).ConfigureAwait(true);
            try
            {
                var removed = await _settings
                    .RemoveSourceCandidatesAsync(monitorId, SettingSource.ApplicationAutomation, CancellationToken.None)
                    .ConfigureAwait(true);
                removedCount += removed.Count;
            }
            catch (Exception exception)
            {
                DiagnosticLog.Write("ERROR", "automation.candidates.revoked.failed",
                    $"reason={reason}; monitor={monitorId.Value}; error={exception.Message}");
            }
            finally
            {
                gate.Release();
            }
        }

        if (removedCount > 0)
        {
            AutomationStatus = $"已撤销前台自动化设置（{removedCount} 项），恢复下一有效来源。";
            DiagnosticLog.Write("INFO", "automation.candidates.revoked", $"reason={reason}; keys={removedCount}");
        }
    }

    private void OnForegroundApplicationChanged(object? sender, ForegroundApplicationChangedEventArgs eventArgs)
    {
        Dispatcher.UIThread.Post(() => _ = ApplyForegroundAutomationAsync(eventArgs.ExecutablePath));
    }

    /// <summary>
    /// Applies the automation settings for one foreground executable. Real foreground switches and
    /// the immediate refresh after enabling automation share this path, so rule matching, default
    /// fallback, dedupe, candidate revocation and logging stay identical. The gate serializes both
    /// callers, and the key check turns a duplicate request into a no-op.
    /// </summary>
    private async Task ApplyForegroundAutomationAsync(string executablePath)
    {
        await _automationApplyGate.WaitAsync();
        try { await ApplyForegroundAutomationCoreAsync(executablePath); }
        finally { _automationApplyGate.Release(); }
    }

    /// <summary>
    /// Applies one foreground executable. Callers must hold <see cref="_automationApplyGate"/>;
    /// both the switch event and the enable-time refresh go through that gate, and the key check
    /// turns a duplicate request into a no-op.
    /// </summary>
    private async Task ApplyForegroundAutomationCoreAsync(string executablePath)
    {
        if (!IsAutomationEnabled)
        {
            // 自动化已关闭：不能留下任何自动化候选继续压住其它来源。
            _lastAutomationKeys.Clear();
            await RevokeAutomationCandidatesAsync("automation-disabled").ConfigureAwait(true);
            return;
        }

        // Targets come from the profiles' owning monitors, not from the UI selection: the
        // foreground event carries no display, so resolving by ownership is what keeps one
        // monitor's preset from landing on another just because it is selected here.
        var settings = new ApplicationAutomationSettings(
            AutomationRules.ToArray(), _automationDefaults, true, _legacyDefaultProfileName);
        var targets = AutomationTargetResolver.Resolve(
            executablePath, settings, Profiles.ToArray(), Monitors.ToArray());
        if (targets.Count == 0)
        {
            // 规则不再命中、默认预设也不属于任何在场显示器：撤销旧候选，恢复下一有效来源。
            DiagnosticLog.Write("INFO", "automation.foreground.ignored", $"executable={executablePath}; reason=no-target-profile");
            _lastAutomationKeys.Clear();
            await RevokeAutomationCandidatesAsync("no-target-profile").ConfigureAwait(true);
            return;
        }

        // Monitors that held automation candidates but are not targets of this event must
        // fall back instead of keeping last event's preset.
        var targetIds = targets.Select(target => target.Monitor.Id).ToHashSet();
        // Same monitor universe the revoke itself enumerates, so a monitor removed from the
        // discovered list (unplugged) still gets its stale automation candidates revoked.
        var staleIds = Monitors.Select(monitor => monitor.Id)
            .Concat(_monitorGates.Keys)
            .Concat(_settings.ResolvedSnapshot.Keys.Select(key => key.MonitorId))
            .Distinct()
            .Where(id => !targetIds.Contains(id))
            .ToArray();
        if (staleIds.Length > 0)
        {
            await RevokeAutomationCandidatesAsync("automation-retargeted", staleIds).ConfigureAwait(true);
            foreach (var staleId in staleIds) ForgetAutomationKeysFor(staleId);
        }

        foreach (var (monitor, profile) in targets)
        {
        var key = $"{executablePath}|{profile.Name}|{monitor.Id.Value}";
        DiagnosticLog.Write("INFO", "automation.foreground.profile-selected", $"executable={executablePath}; profile={profile.Name}; monitor={monitor.Id.Value}; rgb={profile.RgbGainAdjustment}; colorProfile={profile.ColorProfilePath}");
        if (_lastAutomationKeys.Contains(key))
        {
            DiagnosticLog.Write("INFO", "automation.foreground.apply-skipped", $"executable={executablePath}; profile={profile.Name}; monitor={monitor.Id.Value}; reason=already-applied");
            continue;
        }
        // A different target is about to change monitor state. Invalidate every prior
        // success key for this monitor before starting, so returning to a previously
        // applied app/profile/monitor combination later is not suppressed forever.
        ForgetAutomationKeysFor(monitor.Id);
        AutomationStatus = $"检测到 {Path.GetFileName(executablePath)}，正在应用“{profile.Name}”（{monitor.Name}）…";
        try
        {
            await ApplyProfileValuesAsync(monitor, profile, skipInputSource: true);
            // Only suppress repeated foreground notifications after a complete apply.
            // A partial failure must remain retryable the next time this app is activated.
            if (_automationStatus.StartsWith("已应用预设", StringComparison.Ordinal) ||
                _automationStatus.StartsWith("预设部分应用：成功", StringComparison.Ordinal) &&
                _automationStatus.EndsWith("失败 0 项。", StringComparison.Ordinal))
                _lastAutomationKeys.Add(key);
            DiagnosticLog.Write(_automationStatus.EndsWith("失败 0 项。", StringComparison.Ordinal) || _automationStatus.StartsWith("已应用预设", StringComparison.Ordinal) ? "INFO" : "WARN",
                "automation.foreground.apply.completed", $"executable={executablePath}; profile={profile.Name}; monitor={monitor.Id.Value}; result={_automationStatus}");
        }
        catch (Exception exception)
        {
            AutomationStatus = $"自动应用预设“{profile.Name}”失败：{exception.Message}";
            DiagnosticLog.Write("ERROR", "automation.profile.apply.failed", $"profile={profile.Name}; monitor={monitor.Id.Value}; error={exception}");
        }
        }
    }

    /// <summary>Drops every cached automation success key belonging to one monitor.</summary>
    private void ForgetAutomationKeysFor(MonitorId monitorId)
    {
        var suffix = $"|{monitorId.Value}";
        _lastAutomationKeys.RemoveWhere(key => key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
    }

    private void RaiseProfileCommands()
    {
        if (SaveProfileCommand is AsyncCommand save) save.RaiseCanExecuteChanged();
        if (ApplyProfileCommand is AsyncCommand apply) apply.RaiseCanExecuteChanged();
        if (DeleteProfileCommand is AsyncCommand delete) delete.RaiseCanExecuteChanged();
        if (EditProfileCommand is AsyncCommand edit) edit.RaiseCanExecuteChanged();
    }

}
