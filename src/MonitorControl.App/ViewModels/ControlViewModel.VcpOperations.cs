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
using MonitorControl.Core.Settings;
using MonitorControl.App.Diagnostics;
using MonitorControl.App.Services;

namespace MonitorControl.App.ViewModels;

public sealed partial class ControlViewModel : ObservableObject
{
    private async Task WriteAndVerifyAsync(MonitorDescriptor monitor, VcpControlViewModel control, uint value)
    {
        StatusText = $"正在写入 {control.Name}…";
        DiagnosticLog.Write("INFO", "control.vcp.apply.started", $"code=0x{control.Code:X2} target={value}");
        control.IsWriting = true;
        try
        {
            if (SelectedMonitor?.Id != monitor.Id) return;

            // 手动控件是一次性命令：直接写设备，不登记候选、不参与仲裁。
            var result = await SubmitVcpAsync(
                monitor,
                control,
                control.Code,
                value).ConfigureAwait(true);

            if (SelectedMonitor?.Id != monitor.Id) return;

            switch (result.Outcome)
            {
                case SettingWriteOutcome.Applied:
                    DiagnosticLog.Write("INFO", "control.vcp.apply.completed", $"code=0x{control.Code:X2} target={value}");
                    control.ErrorText = null;
                    StatusText = $"{control.Name} 已写入并读回确认。";
                    break;
                case SettingWriteOutcome.Unchanged:
                    control.ErrorText = null;
                    StatusText = $"{control.Name} 已是目标值，未重复写入。";
                    break;
                case SettingWriteOutcome.Masked:
                    // 被更高优先级来源压住：界面回到确认值，并说明当前是谁在生效。
                    DiagnosticLog.Write("INFO", "control.vcp.apply.masked",
                        $"code=0x{control.Code:X2} target={value} message={result.Message}");
                    control.ErrorText = null;
                    StatusText = result.Message ?? $"{control.Name} 已被更高优先级的设置来源接管。";
                    break;
                case SettingWriteOutcome.NoCandidate:
                    control.ErrorText = null;
                    StatusText = result.Message ?? $"{control.Name} 没有可用的设置候选。";
                    break;
                default:
                    DiagnosticLog.Write("WARN", "control.vcp.apply.failed",
                        $"code=0x{control.Code:X2} target={value} message={result.Message}");
                    control.ErrorText = result.Message;
                    StatusText = $"写入 {control.Name} 失败：{result.Message}";
                    break;
            }
        }
        catch (Exception exception)
        {
            DiagnosticLog.Write("ERROR", "control.vcp.apply.failed", $"code=0x{control.Code:X2} target={value} errorType={exception.GetType().Name} message={exception.Message}");
            if (SelectedMonitor?.Id == monitor.Id && control.IsSelectionCurrent(value))
            {
                control.RestoreConfirmedValue();
                _curveScheduler?.NotifyExternalVcpWrite(monitor.Id, control.Code, null, verified: false);
                control.ErrorText = exception.Message;
                StatusText = $"写入 {control.Name} 失败：{exception.Message}";
            }
        }
        finally
        {
            control.IsWriting = false;
        }
    }

    private void ClearControls()
    {
        ContinuousControls.Clear();
        DiscreteControls.Clear();
        NotifyControlSummaryChanged();
    }

    private void NotifyControlSummaryChanged()
    {
        OnPropertyChanged(nameof(HasContinuousControls));
        OnPropertyChanged(nameof(ControlPanelContinuousControls));
        OnPropertyChanged(nameof(HasNoContinuousControls));
        OnPropertyChanged(nameof(HasInputSource));
    }

    private void RaiseSelectionProperties()
    {
        OnPropertyChanged(nameof(HasMonitors));
        OnPropertyChanged(nameof(HasNoMonitors));
        OnPropertyChanged(nameof(ConnectionStatus));
        OnPropertyChanged(nameof(IsConnected));
        OnPropertyChanged(nameof(HasNoContinuousControls));
        if (RefreshDisplayColorProfilesCommand is AsyncCommand refresh) refresh.RaiseCanExecuteChanged();
        if (ImportDisplayColorProfileCommand is AsyncCommand import) import.RaiseCanExecuteChanged();
        if (DeleteGeneratedRgbProfileCommand is AsyncCommand delete) delete.RaiseCanExecuteChanged();
        if (ApplyDisplayColorProfileCommand is AsyncCommand apply) apply.RaiseCanExecuteChanged();
        if (RestoreDisplayColorProfileCommand is AsyncCommand restore) restore.RaiseCanExecuteChanged();
    }

    private static (string Name, uint Minimum, VcpValueOption[] Options) Describe(byte code) => code switch
    {
        0x10 => ("亮度", 0, []),
        0x12 => ("对比度", 0, []),
        0x16 => ("红色增益", 0, []),
        0x18 => ("绿色增益", 0, []),
        0x1A => ("蓝色增益", 0, []),
        0x14 => ("色温", 0,
        [
            new(0x04, "5000 K"), new(0x05, "6500 K"), new(0x06, "7500 K"), new(0x08, "9300 K")
        ]),
        0x60 => ("输入源", 0,
        [
            new(0x0F, "DisplayPort 1"), new(0x10, "DisplayPort 2 / DP"),
            new(0x11, "HDMI 1"), new(0x12, "DVI"), new(0x1B, "HDMI 2")
        ]),
        _ => ($"VCP 0x{code:X2}", 0, [])
    };

    private void SetContinuousValue(VcpControlViewModel control, double value) =>
        _ = WriteContinuousAfterDelayAsync(control, value);

    private static readonly TimeSpan SliderWriteDelay = TimeSpan.FromMilliseconds(350);

    private async Task WriteContinuousAfterDelayAsync(VcpControlViewModel control, double value)
    {
        var token = control.RestartDebounce();
        try
        {
            await Task.Delay(SliderWriteDelay, token);
            if (token.IsCancellationRequested || control.Value != value) return;
            await ApplyContinuousAsync(control, (uint)Math.Round(value, MidpointRounding.AwayFromZero));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // A newer slider value superseded this pending write.
        }
    }

    internal void OnContinuousValueChanged(VcpControlViewModel control, double value) => SetContinuousValue(control, value);
}
