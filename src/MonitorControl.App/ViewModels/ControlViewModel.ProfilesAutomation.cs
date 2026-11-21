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

namespace MonitorControl.App.ViewModels;

public sealed partial class ControlViewModel : ObservableObject
{
    private async Task LoadProfilesAsync()
    {
        IsLoadingProfiles = true;
        try
        {
            var profiles = await _profileStore.LoadAllAsync();
            Profiles.Clear();
            foreach (var profile in profiles) Profiles.Add(profile);
            if (SelectedProfile is null && Profiles.Count > 0) SelectedProfile = Profiles[0];
            OnPropertyChanged(nameof(HasProfiles));
            OnPropertyChanged(nameof(HasNoProfiles));
            OnPropertyChanged(nameof(HasProfilesOrEditing));
            if (DefaultAutomationProfile is null && _pendingDefaultProfileName is not null)
                DefaultAutomationProfile = Profiles.FirstOrDefault(item => string.Equals(item.Name, _pendingDefaultProfileName, StringComparison.OrdinalIgnoreCase));
            RaiseAutomationCommands();
            ProfileStatus = $"已加载 {Profiles.Count} 个预设。";
        }
        catch (Exception exception) { ProfileStatus = $"读取预设失败：{exception.Message}"; }
        finally { IsLoadingProfiles = false; RaiseProfileCommands(); }
    }

    private async Task SaveProfileAsync()
    {
        var monitor = SelectedMonitor;
        if (monitor is null || string.IsNullOrWhiteSpace(ProfileName)) return;
        if (Profiles.Any(profile => string.Equals(profile.Name, ProfileName.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            ProfileStatus = $"预设“{ProfileName.Trim()}”已存在，请选择它并使用“修改预设”。";
            return;
        }
        var values = new Dictionary<byte, uint>();
        foreach (var control in ContinuousControls.Concat(DiscreteControls))
            if (control.TryGetConfirmedValue(out var value)) values[control.Code] = value;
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
            bool? hdrEnabled = null;
            if (_displaySettingsBackend is not null && IsHdrSupported)
            {
                var hdrState = await _displaySettingsBackend.GetHdrStateAsync(monitor.Id);
                hdrEnabled = hdrState.IsSupported ? hdrState.IsEnabled : null;
            }
            if (_displayColorProfileService?.IsSupported == true && GetSelectedDisplayName(monitor) is { } displayName)
            {
                var activePath = await _displayColorProfileService.GetActiveProfilePathAsync(displayName);
                if (!string.IsNullOrWhiteSpace(activePath) && File.Exists(activePath))
                {
                    try
                    {
                        var inspection = await Task.Run(() => IccProfileInspector.Inspect(activePath));
                        if (inspection.RgbGainAdjustment is { } appliedRgb) rgb = appliedRgb;
                        else colorProfilePath = activePath;
                    }
                    catch (Exception inspectionException)
                    {
                        colorProfilePath = activePath;
                        DiagnosticLog.Write("WARN", "profile.capture.icc-inspection-failed", $"profile={ProfileName.Trim()}; colorProfile={activePath}; action=save-active-profile-path; error={inspectionException.Message}");
                    }
                }
            }
            else if (_hasKnownAppliedRgbGains)
            {
                rgb = new RgbGainAdjustment(_appliedRedRgbGainPercent, _appliedGreenRgbGainPercent, _appliedBlueRgbGainPercent);
            }
            if (values.Count == 0 && rgb is null && colorProfilePath is null && displayModePreference is null)
            {
                ProfileStatus = "没有可保存的已确认控件值或当前活动 ICC/RGB 设置。";
                return;
            }

            var profile = new MonitorProfile(ProfileStore.CurrentSchemaVersion, ProfileName.Trim(), DateTimeOffset.UtcNow,
                monitor.Id.Value, values, new Dictionary<string, IdentifiedControlMetadata>(),
                HdrEnabled: hdrEnabled, RgbGainAdjustment: rgb, ColorProfilePath: colorProfilePath, DisplayMode: displayModePreference);
            await _profileStore.SaveAsync(profile);
            ProfileName = "";
            await LoadProfilesAsync();
            SelectedProfile = Profiles.FirstOrDefault(item => string.Equals(item.Name, profile.Name, StringComparison.OrdinalIgnoreCase));
            ProfileStatus = $"已保存预设“{profile.Name}”，包含 {values.Count} 项 VCP 控件" +
                (profile.HdrEnabled is { } savedHdr ? $"及 HDR（{(savedHdr ? "开启" : "关闭")}）" : "") +
                (profile.RgbGainAdjustment is { } savedRgb ? $"及 RGB（{savedRgb.RedPercent}/{savedRgb.GreenPercent}/{savedRgb.BluePercent}%）" : "") +
                (profile.ColorProfilePath is { } savedColorPath ? $"及 ICC（{Path.GetFileName(savedColorPath)}）" : "") +
                (displayModePreference is { } savedMode ? $"及显示模式（{savedMode.Width}×{savedMode.Height} @ {savedMode.RefreshRateNumerator / (double)savedMode.RefreshRateDenominator:0.##} Hz）" : "") + ".";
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
        try
        {
            if (!await _profileStore.DeleteAsync(profileName))
                throw new FileNotFoundException($"找不到预设“{profileName}”对应的文件。请重新加载预设后重试。");
            SelectedProfile = null;
            await LoadProfilesAsync();
            var removedRules = AutomationRules.Where(rule => string.Equals(rule.ProfileName, profileName, StringComparison.OrdinalIgnoreCase)).ToArray();
            foreach (var rule in removedRules) AutomationRules.Remove(rule);
            if (_selectedAutomationRule is not null && removedRules.Contains(_selectedAutomationRule)) SelectedAutomationRule = null;
            if (removedRules.Length > 0) await SaveAutomationRulesAsync();
            if (string.Equals(DefaultAutomationProfile?.Name, profileName, StringComparison.OrdinalIgnoreCase))
                DefaultAutomationProfile = null;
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

    private async Task ApplyProfileValuesAsync(MonitorDescriptor monitor, MonitorProfile profile, bool skipInputSource)
    {
        var controls = ContinuousControls.Concat(DiscreteControls).ToDictionary(control => control.Code);
        var issues = new List<string>();
        var applied = 0;
        if (profile.DisplayMode is { } displayMode)
        {
            if (!string.Equals(profile.MonitorIdentity, monitor.Id.Value, StringComparison.OrdinalIgnoreCase))
                issues.Add("显示模式预设属于另一台显示器，已跳过以避免误应用。");
            else if (skipInputSource && !profile.ApplyDisplayModeAutomatically)
                DiagnosticLog.Write("INFO", "profile.display-mode.apply.skipped", $"profile={profile.Name}; reason=automatic-display-mode-switching-disabled");
            else
            {
                var modeResult = await ApplyProfileDisplayModeAsync(monitor, displayMode, autoConfirm: skipInputSource);
                if (modeResult is null) applied++;
                else issues.Add($"显示模式：{modeResult}");
            }
        }
        if (profile.HdrEnabled is { } hdrEnabled)
        {
            if (!profile.HdrApplyEnabled)
            {
                DiagnosticLog.Write("INFO", "profile.hdr.apply.skipped", $"profile={profile.Name}; reason=setting-disabled");
            }
            else if (!string.Equals(profile.MonitorIdentity, monitor.Id.Value, StringComparison.OrdinalIgnoreCase))
            {
                issues.Add("HDR 预设属于另一台显示器，已跳过以避免误应用。");
            }
            else if (_displaySettingsBackend is null || !IsHdrSupported)
            {
                issues.Add("当前平台不支持 HDR 控制，已跳过预设中的 HDR 设置。");
            }
            else
            {
                try
                {
                    DiagnosticLog.Write("INFO", "profile.hdr.apply.started", $"profile={profile.Name}; hdr={hdrEnabled}");
                    await _displaySettingsBackend.SetHdrStateAsync(monitor.Id, hdrEnabled);
                    var actual = await _displaySettingsBackend.GetHdrStateAsync(monitor.Id);
                    if (actual.IsSupported && actual.IsEnabled != hdrEnabled)
                        throw new InvalidOperationException($"HDR 读回不匹配：期望 {hdrEnabled}，实际 {actual.IsEnabled}。");
                    IsHdrEnabled = actual.IsEnabled;
                    applied++;
                    DiagnosticLog.Write("INFO", "profile.hdr.apply.completed", $"profile={profile.Name}; hdr={IsHdrEnabled}");
                }
                catch (Exception exception)
                {
                    DiagnosticLog.Write("ERROR", "profile.hdr.apply.failed", $"profile={profile.Name}; error={exception}");
                    issues.Add($"HDR：{Localize("HDR 设置失败：")}{exception.Message}");
                }
            }
        }
        foreach (var entry in profile.VcpValues.OrderBy(pair => pair.Key))
        {
            if ((profile.DisabledVcpCodes ?? []).Contains(entry.Key)) continue;
            if (skipInputSource && entry.Key == 0x60)
            {
                DiagnosticLog.Write("INFO", "profile.vcp.apply.skipped", $"profile={profile.Name}; code=0x60; reason=automation-input-source-protected");
                continue;
            }
            if (!controls.TryGetValue(entry.Key, out var control))
            {
                issues.Add($"VCP 0x{entry.Key:X2}: 当前显示器没有该控件。");
                continue;
            }
            try
            {
                await _deviceGate.WaitAsync();
                try
                {
                    await _backend.WriteVcpAsync(monitor.Id, entry.Key, entry.Value);
                    var actual = await _backend.ReadVcpAsync(monitor.Id, entry.Key);
                    if (actual.Current != entry.Value) throw new InvalidOperationException($"读回值为 {actual.Current}，目标值为 {entry.Value}。");
                    control.SetReadValue(actual.Current);
                    if (entry.Key is CurveCapabilityMapper.BrightnessVcpCode or CurveCapabilityMapper.ColorTemperatureVcpCode)
                        _curveScheduler?.NotifyExternalVcpWrite(monitor.Id, entry.Key, actual.Current, verified: true);
                    applied++;
                }
                finally { _deviceGate.Release(); }
            }
            catch (Exception exception)
            {
                issues.Add($"{control.Name} (0x{entry.Key:X2}): {exception.Message}");
                if (entry.Key is CurveCapabilityMapper.BrightnessVcpCode or CurveCapabilityMapper.ColorTemperatureVcpCode)
                    _curveScheduler?.NotifyExternalVcpWrite(monitor.Id, entry.Key, null, verified: false);
            }
        }

        if (profile.ColorProfilePath is { } colorProfilePath && profile.RgbGainAdjustment is null && profile.ColorProfileEnabled)
        {
            if (!string.Equals(profile.MonitorIdentity, monitor.Id.Value, StringComparison.OrdinalIgnoreCase))
            {
                issues.Add("ICC 配置文件属于另一台显示器，已跳过以避免误应用。");
                DiagnosticLog.Write("WARN", "profile.icc.apply.skipped", $"profile={profile.Name}; monitor={monitor.Id.Value}; colorProfile={colorProfilePath}; reason=monitor-identity-mismatch; automation={skipInputSource}");
            }
            else if (_displayColorProfileService?.IsSupported != true)
            {
                issues.Add("当前平台不支持 ICC 配置文件应用。");
                DiagnosticLog.Write("WARN", "profile.icc.apply.skipped", $"profile={profile.Name}; monitor={monitor.Id.Value}; colorProfile={colorProfilePath}; reason=platform-unsupported; automation={skipInputSource}");
            }
            else
            {
                try
                {
                    var displayName = GetSelectedDisplayName(monitor)
                        ?? throw new InvalidOperationException("无法确定显示器名称。");
                    DiagnosticLog.Write("INFO", "profile.icc.apply.started", $"profile={profile.Name}; display={displayName}; colorProfile={colorProfilePath}; automation={skipInputSource}");
                    await _displayColorProfileService.ApplyProfileAsync(displayName, colorProfilePath);
                    var activeProfilePath = await _displayColorProfileService.GetActiveProfilePathAsync(displayName);
                    if (!string.Equals(Path.GetFullPath(activeProfilePath ?? ""), Path.GetFullPath(colorProfilePath), StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException($"Windows 活动 ICC profile 读回不匹配：期望 {colorProfilePath}，实际 {activeProfilePath ?? "<none>"}。");
                    DiagnosticLog.Write("INFO", "profile.icc.apply.completed", $"profile={profile.Name}; display={displayName}; activeProfile={activeProfilePath}; automation={skipInputSource}");
                    applied++;
                }
                catch (Exception exception)
                {
                    DiagnosticLog.Write("ERROR", "profile.icc.apply.failed", $"profile={profile.Name}; monitor={monitor.Id.Value}; colorProfile={colorProfilePath}; automation={skipInputSource}; error={exception}");
                    issues.Add($"ICC 配置文件：{exception.Message}");
                }
            }
        }
        else if (profile.ColorProfilePath is not null && profile.RgbGainAdjustment is not null)
        {
            DiagnosticLog.Write("WARN", "profile.color.settings.conflict", $"profile={profile.Name}; colorProfile={profile.ColorProfilePath}; rgb={profile.RgbGainAdjustment}; policy=rgb-adjustment-takes-precedence");
        }

        if (profile.RgbGainAdjustment is { } rgb && profile.RgbEnabled)
        {
            if (!string.Equals(profile.MonitorIdentity, monitor.Id.Value, StringComparison.OrdinalIgnoreCase))
            {
                issues.Add("RGB 校准属于另一台显示器，已跳过以避免误应用。");
            }
            else if (_displayColorProfileService?.IsSupported != true)
            {
                issues.Add("当前平台不支持 RGB ICC 校准。");
            }
            else if (!_supportsVcgtAdjustment || !_calibrationLoaderEnabled)
            {
                issues.Add("当前显示器或 Windows 校准加载器不支持 VCGT，已跳过 RGB 校准。");
            }
            else
            {
                try
                {
                    var displayName = GetSelectedDisplayName(monitor)
                        ?? throw new InvalidOperationException("无法确定显示器名称。");
                    var hdrState = _displaySettingsBackend is null
                        ? null
                        : await _displaySettingsBackend.GetHdrStateAsync(monitor.Id);
                    if (hdrState?.IsEnabled == true)
                    {
                        DiagnosticLog.Write("WARN", "profile.rgb.apply.skipped", $"profile={profile.Name}; display={displayName}; reason=hdr-enabled");
                        issues.Add("当前 HDR 已开启，已跳过 SDR RGB 校准。");
                    }
                    else
                    {
                        DiagnosticLog.Write("INFO", "profile.rgb.apply.started", $"profile={profile.Name}; display={displayName}; red={rgb.RedPercent}; green={rgb.GreenPercent}; blue={rgb.BluePercent}; automation={skipInputSource}");
                        var activeProfilePath = await _displayColorProfileService.ApplyRgbAdjustmentAsync(displayName, rgb);
                        _appliedRedRgbGainPercent = rgb.RedPercent;
                        _appliedGreenRgbGainPercent = rgb.GreenPercent;
                        _appliedBlueRgbGainPercent = rgb.BluePercent;
                        _hasKnownAppliedRgbGains = true;
                        RedRgbGainPercent = rgb.RedPercent;
                        GreenRgbGainPercent = rgb.GreenPercent;
                        BlueRgbGainPercent = rgb.BluePercent;
                        OnPropertyChanged(nameof(IsRgbAdjustmentPending));
                        OnPropertyChanged(nameof(RgbGainPendingStatus));
                        RgbGainStatus = $"已通过预设应用 RGB 校准：R {rgb.RedPercent}% / G {rgb.GreenPercent}% / B {rgb.BluePercent}%。";
                        DiagnosticLog.Write("INFO", "profile.rgb.apply.completed", $"profile={profile.Name}; display={displayName}; activeProfile={activeProfilePath}; red={rgb.RedPercent}; green={rgb.GreenPercent}; blue={rgb.BluePercent}; automation={skipInputSource}");
                        applied++;
                    }
                }
                catch (Exception exception)
                {
                    DiagnosticLog.Write("ERROR", "profile.rgb.apply.failed", $"profile={profile.Name}; monitor={monitor.Id.Value}; automation={skipInputSource}; error={exception}");
                    issues.Add($"RGB 校准：{exception.Message}");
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
            OnPropertyChanged(nameof(HasSelectedProfileDisplayMode));
            return;
        }
        // When the selected monitor does not match the preset's monitor, the live controls
        // belong to a different device and their options/maximums cannot be trusted for editing.
        // Preserve saved values as read-only until the matching monitor is selected.
        var monitorMismatch = SelectedMonitor is { } monitor &&
            !string.Equals(monitor.Id.Value, profile.MonitorIdentity, StringComparison.OrdinalIgnoreCase);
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
        OnPropertyChanged(nameof(HasSelectedProfileDisplayMode));
    }

    private bool SelectedMonitorIsMismatched(MonitorProfile profile) =>
        SelectedMonitor is { } monitor &&
        !string.Equals(monitor.Id.Value, profile.MonitorIdentity, StringComparison.OrdinalIgnoreCase);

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
        RaiseProfileCommands();
    }

    private async Task SaveProfileEditsAsync()
    {
        if (_draftProfile is not { } draft || string.IsNullOrWhiteSpace(DraftProfileName)) return;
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
            if (!string.Equals(draft.Name, SelectedProfile?.Name, StringComparison.OrdinalIgnoreCase) && Profiles.Any(item => string.Equals(item.Name, draft.Name, StringComparison.OrdinalIgnoreCase)))
            { ProfileStatus = "已有同名预设，请更换名称。"; return; }
            await _profileStore.SaveAsync(draft);
            if (SelectedProfile is { } original)
            {
                if (!string.Equals(original.Name, draft.Name, StringComparison.OrdinalIgnoreCase))
                {
                    if (!await _profileStore.DeleteAsync(original.Name))
                        throw new FileNotFoundException($"预设已另存为“{draft.Name}”，但无法移除旧名称“{original.Name}”的文件。");
                    foreach (var oldRule in AutomationRules.Where(rule => string.Equals(rule.ProfileName, original.Name, StringComparison.OrdinalIgnoreCase)).ToArray())
                    {
                        var ruleIndex = AutomationRules.IndexOf(oldRule);
                        AutomationRules[ruleIndex] = oldRule with { ProfileName = draft.Name };
                        if (ReferenceEquals(SelectedAutomationRule, oldRule)) SelectedAutomationRule = AutomationRules[ruleIndex];
                    }
                    if (AutomationRules.Any(rule => string.Equals(rule.ProfileName, draft.Name, StringComparison.OrdinalIgnoreCase)))
                        await SaveAutomationRulesAsync();
                }
                // Whether renamed or replaced in place, keep the fallback picker selection valid:
                // if DefaultAutomationProfile referred to the original record, point it at the replacement.
                if (string.Equals(DefaultAutomationProfile?.Name, original.Name, StringComparison.OrdinalIgnoreCase))
                    DefaultAutomationProfile = draft;
            }
            var oldIndex = SelectedProfile is { } old ? Profiles.IndexOf(old) : -1;
            if (oldIndex >= 0) Profiles[oldIndex] = draft; else Profiles.Add(draft);
            OnPropertyChanged(nameof(HasProfiles));
            OnPropertyChanged(nameof(HasNoProfiles));
            OnPropertyChanged(nameof(HasProfilesOrEditing));
            foreach (var item in ProfileSettingItems) item.CanEdit = false;
            IsEditingProfile = false;
            _draftProfile = null;
            SelectedProfile = draft;
            ProfileStatus = $"已保存预设“{draft.Name}”的修改。";
            RaiseProfileCommands();
            RaiseAutomationCommands();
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
        OnPropertyChanged(nameof(CanAutomateSelectedProfileDisplayMode));
        if (SelectedProfile is { } profile) DraftProfileName = profile.Name;
        RebuildProfileSettingItems(SelectedProfile);
        RaiseProfileCommands();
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
            _pendingDefaultProfileName = settings.DefaultProfileName;
            DefaultAutomationProfile = Profiles.FirstOrDefault(item => string.Equals(item.Name, settings.DefaultProfileName, StringComparison.OrdinalIgnoreCase));
            _isAutomationEnabled = settings.IsEnabled && IsAutomationSupported;
            OnPropertyChanged(nameof(IsAutomationEnabled));
            OnPropertyChanged(nameof(CanAutomateSelectedProfileDisplayMode));
            AutomationStatus = IsAutomationSupported
                ? $"已加载 {AutomationRules.Count} 条应用规则。自动切换{(_isAutomationEnabled ? "已启用" : "已关闭")}。"
                : "此平台暂不支持前台应用监控。";
        }
        catch (Exception exception) { AutomationStatus = $"读取自动化规则失败：{exception.Message}"; }
        finally { _isLoadingAutomationSettings = false; }
    }

    private async Task AddAutomationRuleAsync()
    {
        if (AddAutomationRuleDialogAsync is null || Profiles.Count == 0) return;
        var selection = await AddAutomationRuleDialogAsync(Profiles.ToArray(), DefaultAutomationProfile?.Name);
        if (selection is null || string.IsNullOrWhiteSpace(selection.Value.ExecutablePath) || string.IsNullOrWhiteSpace(selection.Value.ProfileName)) return;
        var profile = Profiles.FirstOrDefault(item => string.Equals(item.Name, selection.Value.ProfileName, StringComparison.OrdinalIgnoreCase));
        if (profile is null) return;
        ReplaceAutomationRule(selection.Value.ExecutablePath, profile);
        await SaveAutomationRulesAsync();
        AutomationStatus = $"已将 {Path.GetFileName(selection.Value.ExecutablePath)} 绑定到预设“{profile.Name}”。";
    }

    private void ReplaceAutomationRule(string path, MonitorProfile profile)
    {
        var existing = AutomationRules.FirstOrDefault(rule => string.Equals(rule.ExecutablePath, path, StringComparison.OrdinalIgnoreCase));
        if (existing is not null) AutomationRules.Remove(existing);
        var rule = new ApplicationProfileRule(path, profile.Name);
        AutomationRules.Add(rule);
        SelectedAutomationRule = rule;
    }

    private async Task RemoveAutomationRuleAsync()
    {
        if (SelectedAutomationRule is not { } rule) return;
        AutomationRules.Remove(rule);
        SelectedAutomationRule = null;
        await SaveAutomationRulesAsync();
        AutomationStatus = $"已删除应用规则“{rule.ExecutablePath}”。";
    }

    private async Task SaveAutomationRulesAsync()
    {
        if (_isLoadingAutomationSettings) return;
        try { await _automationRuleStore.SaveAsync(new ApplicationAutomationSettings(AutomationRules.ToArray(), DefaultAutomationProfile?.Name, IsAutomationEnabled)); }
        catch (Exception exception) { AutomationStatus = $"保存自动化规则失败：{exception.Message}"; }
    }

    private string? _pendingDefaultProfileName;
    private bool CanAddAutomationRule() => IsAutomationSupported && Profiles.Count > 0;

    private void RaiseAutomationCommands()
    {
        if (AddAutomationRuleCommand is AsyncCommand command) command.RaiseCanExecuteChanged();
    }

    private async Task StartForegroundTrackingAsync()
    {
        try { await _foregroundApplicationMonitor!.StartAsync(); }
        catch (Exception exception) { AutomationStatus = $"无法监听前台程序：{exception.Message}"; }
    }

    private Task SetAutomationEnabledAsync(bool enabled)
    {
        if (_foregroundApplicationMonitor is null)
        {
            AutomationStatus = "此平台暂不支持前台应用监控。";
            _isAutomationEnabled = false;
            OnPropertyChanged(nameof(IsAutomationEnabled));
            return Task.CompletedTask;
        }
        if (enabled)
            AutomationStatus = "前台应用自动切换已启用；优先使用应用规则，未命中时应用默认预设。";
        else
        {
            _lastAutomationKey = null;
            AutomationStatus = "前台应用自动切换已关闭。";
        }
        return Task.CompletedTask;
    }

    private void OnForegroundApplicationChanged(object? sender, ForegroundApplicationChangedEventArgs eventArgs)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            await _automationApplyGate.WaitAsync();
            try
            {
            if (!IsAutomationEnabled) return;
            var rule = AutomationRules.FirstOrDefault(candidate => candidate.IsEnabled &&
                string.Equals(candidate.ExecutablePath, eventArgs.ExecutablePath, StringComparison.OrdinalIgnoreCase));
            if (SelectedMonitor is not { } monitor)
            {
                DiagnosticLog.Write("WARN", "automation.foreground.ignored", $"executable={eventArgs.ExecutablePath}; reason=no-selected-monitor");
                return;
            }
            var profileName = rule?.ProfileName ?? DefaultAutomationProfile?.Name;
            if (profileName is null)
            {
                DiagnosticLog.Write("INFO", "automation.foreground.ignored", $"executable={eventArgs.ExecutablePath}; matchedRule={rule is not null}; reason=no-fallback-profile");
                return;
            }
            var profile = Profiles.FirstOrDefault(candidate => string.Equals(candidate.Name, profileName, StringComparison.OrdinalIgnoreCase));
            if (profile is null)
            {
                AutomationStatus = $"自动化预设“{profileName}”不存在。";
                DiagnosticLog.Write("ERROR", "automation.foreground.profile-missing", $"executable={eventArgs.ExecutablePath}; matchedRule={rule is not null}; profile={profileName}");
                return;
            }
            // Unmatched apps share the same fallback rule; changing between them must not reapply it.
            var ruleIdentity = rule?.ExecutablePath ?? $"default:{profile.Name}";
            var key = $"{ruleIdentity}|{profile.Name}|{monitor.Id.Value}";
            DiagnosticLog.Write("INFO", "automation.foreground.profile-selected", $"executable={eventArgs.ExecutablePath}; matchedRule={rule is not null}; source={(rule is null ? "default" : "application-rule")}; profile={profile.Name}; monitor={monitor.Id.Value}; rgb={profile.RgbGainAdjustment}; colorProfile={profile.ColorProfilePath}");
            if (string.Equals(_lastAutomationKey, key, StringComparison.OrdinalIgnoreCase))
            {
                DiagnosticLog.Write("INFO", "automation.foreground.apply-skipped", $"executable={eventArgs.ExecutablePath}; source={(rule is null ? "default" : "application-rule")}; profile={profile.Name}; reason=selection-unchanged");
                return;
            }
            // A different target is about to change monitor state. Invalidate the prior
            // success before starting so a partial failure cannot leave a stale key that
            // causes a later return to that prior preset to be skipped.
            _lastAutomationKey = null;
            AutomationStatus = $"检测到 {Path.GetFileName(eventArgs.ExecutablePath)}，正在应用“{profile.Name}”…";
            try
            {
                await ApplyProfileValuesAsync(monitor, profile, skipInputSource: true);
                // Only suppress repeated foreground notifications after a complete apply.
                // A partial failure must remain retryable the next time this app is activated.
                if (_automationStatus.StartsWith("已应用预设", StringComparison.Ordinal) ||
                    _automationStatus.StartsWith("预设部分应用：成功", StringComparison.Ordinal) &&
                    _automationStatus.EndsWith("失败 0 项。", StringComparison.Ordinal))
                    _lastAutomationKey = key;
                DiagnosticLog.Write(_automationStatus.EndsWith("失败 0 项。", StringComparison.Ordinal) || _automationStatus.StartsWith("已应用预设", StringComparison.Ordinal) ? "INFO" : "WARN",
                    "automation.foreground.apply.completed", $"executable={eventArgs.ExecutablePath}; source={(rule is null ? "default" : "application-rule")}; profile={profile.Name}; result={_automationStatus}");
            }
            catch (Exception exception)
            {
                AutomationStatus = $"自动应用预设“{profile.Name}”失败：{exception.Message}";
                DiagnosticLog.Write("ERROR", "automation.profile.apply.failed", $"profile={profile.Name}; monitor={monitor.Id.Value}; error={exception}");
            }
            }
            finally { _automationApplyGate.Release(); }
        });
    }

    private async Task<string?> ApplyProfileDisplayModeAsync(MonitorDescriptor monitor, DisplayModePreference preference, bool autoConfirm)
    {
        if (_displaySettingsBackend is null || _refreshRateTrialCoordinator is null || !CanSetResolution || !CanSetRefreshRate)
            return "当前平台不支持自动设置分辨率和刷新率。";
        await _displayModeApplyGate.WaitAsync();
        if (_activeRefreshRateTrialId is not null)
        {
            _displayModeApplyGate.Release();
            return "已有显示模式试用正在进行，请完成或等待回滚后再应用预设。";
        }
        if (_restoreFailureTrialId is not null)
        {
            _displayModeApplyGate.Release();
            return "原显示模式尚未恢复，请先在控制页重试恢复。";
        }
        try
        {
            var supportedModes = await _displaySettingsBackend.GetAvailableModesAsync(monitor.Id);
            var currentMode = supportedModes.FirstOrDefault(mode => mode.IsCurrent);
            var target = supportedModes.FirstOrDefault(mode => mode.Width == preference.Width && mode.Height == preference.Height &&
                mode.BitsPerPixel == preference.BitsPerPixel && mode.RefreshRateNumerator == preference.RefreshRateNumerator &&
                mode.RefreshRateDenominator == preference.RefreshRateDenominator && mode.ScanLineOrdering == preference.ScanLineOrdering &&
                mode.Orientation == preference.Orientation);
            if (target is null) return $"当前显示器不支持 {preference.Width}×{preference.Height} @ {preference.RefreshRateNumerator / (double)preference.RefreshRateDenominator:0.##} Hz。";
            if (target.IsCurrent) return null;

            var changeKind = currentMode is null || target.Width != currentMode.Width || target.Height != currentMode.Height
                ? DisplayModeChangeKind.Resolution
                : DisplayModeChangeKind.RefreshRate;
            var trial = await _refreshRateTrialCoordinator.StartTrialAsync(monitor.Id, target, TimeSpan.FromSeconds(15), changeKind);
            _activeRefreshRateTrialId = trial.Trial.TrialId;
            RaiseRefreshRateCommandState();
            RefreshRateTrialState result;
            if (autoConfirm)
            {
                var readbackModes = await _displaySettingsBackend.GetAvailableModesAsync(monitor.Id);
                var targetIsActive = readbackModes.Any(mode => mode.IsCurrent && mode.Width == preference.Width && mode.Height == preference.Height &&
                    mode.BitsPerPixel == preference.BitsPerPixel && mode.RefreshRateNumerator == preference.RefreshRateNumerator &&
                    mode.RefreshRateDenominator == preference.RefreshRateDenominator && mode.ScanLineOrdering == preference.ScanLineOrdering &&
                    mode.Orientation == preference.Orientation);
                result = targetIsActive
                    ? await _refreshRateTrialCoordinator.ConfirmAsync(trial.Trial.TrialId)
                    : await _refreshRateTrialCoordinator.CancelAsync(trial.Trial.TrialId);
            }
            else
            {
                var keep = ConfirmDisplayModeTrialAsync is not null && await ConfirmDisplayModeTrialAsync(trial);
                result = keep
                    ? await _refreshRateTrialCoordinator.ConfirmAsync(trial.Trial.TrialId)
                    : await _refreshRateTrialCoordinator.CancelAsync(trial.Trial.TrialId);
            }

            if (result.Status == RefreshRateTrialStatus.RestoreFailed)
            {
                _restoreFailureTrialId = result.Trial.TrialId;
                OnPropertyChanged(nameof(HasRefreshRateRestoreFailure));
                return result.LastError ?? "恢复原显示模式失败，可在控制页重试恢复。";
            }
            if (autoConfirm && result.Status == RefreshRateTrialStatus.Restored)
                return "模式切换后读回不匹配，已恢复原模式。";
            if (!autoConfirm && result.Status == RefreshRateTrialStatus.Restored)
                return "已取消显示模式更改，恢复原模式。";
            if (result.Status != RefreshRateTrialStatus.Confirmed) return "显示模式试用未能确认，已恢复原模式。";
            await ReloadCurrentDisplayModesAsync(monitor);
            return null;
        }
        catch (Exception exception)
        {
            return exception.Message;
        }
        finally
        {
            _activeRefreshRateTrialId = null;
            RaiseRefreshRateCommandState();
            _displayModeApplyGate.Release();
        }
    }

    private void RaiseProfileCommands()
    {
        if (SaveProfileCommand is AsyncCommand save) save.RaiseCanExecuteChanged();
        if (ApplyProfileCommand is AsyncCommand apply) apply.RaiseCanExecuteChanged();
        if (DeleteProfileCommand is AsyncCommand delete) delete.RaiseCanExecuteChanged();
        if (EditProfileCommand is AsyncCommand edit) edit.RaiseCanExecuteChanged();
    }

}
