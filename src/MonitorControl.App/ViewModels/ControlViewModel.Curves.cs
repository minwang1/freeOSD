using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using MonitorControl.App.Diagnostics;
using MonitorControl.App.Services;
using MonitorControl.Core.Abstractions;
using MonitorControl.Core.Models;
using MonitorControl.Core.Services;

namespace MonitorControl.App.ViewModels;

public sealed partial class ControlViewModel : ObservableObject
{
    private static readonly TimeSpan CurveSaveDelay = TimeSpan.FromMilliseconds(400);

    /// <summary>
    /// Resolves the display label for one color-temperature code: the monitor's own description
    /// wins, then the standard Kelvin mapping, then a localized "custom color temperature" label.
    /// The VCP value is never changed, only the text the user reads.
    /// </summary>
    private static Func<uint, string> CreateColorTemperatureLabelResolver(VcpControlViewModel? temperatureControl)
    {
        var deviceLabels = new Dictionary<uint, string>();
        if (temperatureControl is not null)
        {
            foreach (var option in temperatureControl.Options)
            {
                if (CurveDisplayLabels.IsReadable(option.Label)) deviceLabels[option.Value] = option.Label;
            }
        }

        return value => CurveDisplayLabels.DescribeColorTemperature(value, deviceLabels);
    }

    private readonly CurveChartViewModel _brightnessCurve = new(CurveControlKind.Brightness);
    private readonly CurveChartViewModel _colorTemperatureCurve = new(CurveControlKind.ColorTemperature);
    private CancellationTokenSource? _curveSaveDebounce;
    private MonitorId? _curveMonitorId;
    private bool _isLoadingCurves;
    private bool _isCurveTab;
    private string _curvePageStatus = "";
    private string _curveScheduleStatus = "";

    /// <summary>由 UI 线程发布的不可变调度快照；后台调度器只读此引用，不直接枚举 UI 集合。</summary>
    private CurveScheduleSnapshot? _publishedSnapshot;
    private readonly object _snapshotLock = new();

    /// <summary>Brightness curve editor for the selected monitor.</summary>
    public CurveChartViewModel BrightnessCurve => _brightnessCurve;

    /// <summary>Color-temperature curve editor for the selected monitor.</summary>
    public CurveChartViewModel ColorTemperatureCurve => _colorTemperatureCurve;

    public string CurvePageStatus { get => Localize(_curvePageStatus); private set => SetField(ref _curvePageStatus, value); }

    /// <summary>Most recent scheduler result, shown on the Curve page.</summary>
    public string CurveScheduleStatus { get => Localize(_curveScheduleStatus); private set => SetField(ref _curveScheduleStatus, value); }

    public bool IsCurveTab
    {
        get => _isCurveTab;
        set
        {
            if (!SetField(ref _isCurveTab, value)) return;
            if (value) { _isProfilesTab = false; _isSettingsTab = false; _isColorManagementTab = false; }
            OnPropertyChanged(nameof(IsControlTab));
            OnPropertyChanged(nameof(IsProfilesTab));
            OnPropertyChanged(nameof(IsSettingsTab));
            OnPropertyChanged(nameof(IsColorManagementTab));
        }
    }

    /// <summary>Formats one device value for chart labels and status text.</summary>
    public string FormatCurveValue(CurveControlKind kind, double value) =>
        kind == CurveControlKind.Brightness
            ? Math.Round(value, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.CurrentCulture)
            : DescribeTemperatureOption((uint)Math.Round(Math.Clamp(value, 0, uint.MaxValue), MidpointRounding.AwayFromZero));

    /// <summary>
    /// Label for a color-temperature code, using the shared display formatter. Without a device
    /// description (background scheduler thread) the same Kelvin table and fallback apply.
    /// </summary>
    private static string DescribeTemperatureOption(uint value) =>
        CurveDisplayLabels.DescribeColorTemperature(value);

    /// <summary>Snapshot for the background scheduler, or null while no monitor curve is loaded.
    /// Returns the immutable snapshot published on the UI thread; safe to call from background threads.</summary>
    public CurveScheduleSnapshot? GetCurveScheduleSnapshot()
    {
        lock (_snapshotLock)
        {
            return _publishedSnapshot;
        }
    }

    /// <summary>在 UI 线程上生成并发布不可变的调度快照，供后台调度器读取。</summary>
    private void RebuildAndPublishSnapshot()
    {
        // 必须验证当前 SelectedMonitor.Id 与 _curveMonitorId 匹配，避免切换期间
        // 旧 CurveViewModel 事件把旧设置构造为新 monitor.Id 的混合快照并重新发布。
        if (_curveMonitorId is not { } monitorId || SelectedMonitor is not { } monitor ||
            !Equals(monitor.Id, monitorId) ||
            !_brightnessCurve.IsReady || !_colorTemperatureCurve.IsReady)
        {
            PublishSnapshot(null);
            return;
        }

        var snapshot = new CurveScheduleSnapshot(
            monitor.Id,
            new MonitorCurveSettings(monitor.Id.Value, _brightnessCurve.Capture(), _colorTemperatureCurve.Capture()),
            _brightnessCurve.Range,
            _colorTemperatureCurve.Range,
            ReadConfirmedValue(CurveCapabilityMapper.BrightnessVcpCode),
            ReadConfirmedValue(CurveCapabilityMapper.ColorTemperatureVcpCode));
        PublishSnapshot(snapshot);
    }

    private void PublishSnapshot(CurveScheduleSnapshot? snapshot)
    {
        lock (_snapshotLock)
        {
            _publishedSnapshot = snapshot;
        }
    }

    /// <summary>
    /// Writes one sampled curve value through the same serialized DDC/CI gate and backend that
    /// the control page uses. Called from the background scheduler, never from the UI thread's
    /// own device path.
    /// </summary>
    public async Task<CurveWriteResult> WriteCurveOutputAsync(
        CurveControlKind kind,
        uint value,
        CancellationToken cancellationToken)
    {
        var monitor = SelectedMonitor;
        if (monitor is null)
        {
            return CurveWriteResult.Failed(CurveText("未选择显示器。", "No display is selected."));
        }

        var control = kind == CurveControlKind.Brightness
            ? ContinuousControls.FirstOrDefault(item => item.Code == CurveCapabilityMapper.BrightnessVcpCode)
            : DiscreteControls.FirstOrDefault(item => item.Code == CurveCapabilityMapper.ColorTemperatureVcpCode);
        if (control is null)
        {
            return CurveWriteResult.Failed(CurveText("当前显示器没有该控件。", "This display does not expose that control."));
        }

        try
        {
            await _deviceGate.WaitAsync(cancellationToken);
            try
            {
                if (!ReferenceEquals(SelectedMonitor, monitor))
                {
                    return CurveWriteResult.Failed(CurveText(
                        "显示器选择已变化，已跳过本次写入。",
                        "The selected display changed; this write was skipped."));
                }

                await _backend.WriteVcpAsync(monitor.Id, control.Code, value, cancellationToken);
                // Keep the control page readback in sync so the next sample can be compared
                // against what the device already shows.
                control.SetReadValue(value);
                DiagnosticLog.Write("INFO", "curve.vcp.write.completed",
                    $"monitor={monitor.Id.Value}; kind={kind}; code=0x{control.Code:X2}; value={value}");
                return CurveWriteResult.Applied();
            }
            finally
            {
                _deviceGate.Release();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            DiagnosticLog.Write("WARN", "curve.vcp.write.failed",
                $"monitor={monitor.Id.Value}; kind={kind}; code=0x{control.Code:X2}; value={value}; errorType={exception.GetType().Name}; message={exception.Message}");
            return CurveWriteResult.Failed(exception.Message);
        }
    }

    /// <summary>Receives scheduler outcomes from the background service and shows them on the UI thread.</summary>
    public void OnCurveScheduleDiagnostic(CurveScheduleDiagnostic diagnostic)
    {
        var message = DescribeScheduleDiagnostic(diagnostic);
        Dispatcher.UIThread.Post(() =>
        {
            if (diagnostic.Kind == CurveControlKind.Brightness) _brightnessCurve.SetScheduleText(message);
            else _colorTemperatureCurve.SetScheduleText(message);
            CurveScheduleStatus = message;
        });
    }

    private async Task InitializeCurvesAsync(MonitorDescriptor monitor, MonitorCapabilities capabilities, long loadVersion)
    {
        _isLoadingCurves = true;
        try
        {
            var brightnessControl = ContinuousControls.FirstOrDefault(item => item.Code == CurveCapabilityMapper.BrightnessVcpCode);
            var temperatureControl = DiscreteControls.FirstOrDefault(item => item.Code == CurveCapabilityMapper.ColorTemperatureVcpCode);

            uint? brightnessCurrent = brightnessControl is not null && brightnessControl.TryGetConfirmedValue(out var brightness)
                ? brightness
                : null;
            var brightnessMaximum = brightnessControl is { } brightnessRangeControl && brightnessRangeControl.Maximum > 0
                ? (uint)brightnessRangeControl.Maximum
                : (uint?)null;
            uint? temperatureCurrent = temperatureControl is not null && temperatureControl.TryGetConfirmedValue(out var temperature)
                ? temperature
                : null;

            var brightnessRange = CurveCapabilityMapper.Brightness(capabilities, brightnessCurrent, brightnessMaximum);
            var temperatureRange = CurveCapabilityMapper.ColorTemperature(capabilities, temperatureCurrent);

            MonitorCurveSettings? stored = null;
            try
            {
                stored = await _curveStore.LoadAsync(monitor.Id);
            }
            catch (Exception exception)
            {
                DiagnosticLog.Write("WARN", "curve.settings.load.failed",
                    $"monitor={monitor.Id.Value}; errorType={exception.GetType().Name}; message={exception.Message}");
            }

            if (loadVersion != Volatile.Read(ref _loadVersion) || SelectedMonitor?.Id != monitor.Id) return;

            _curveMonitorId = monitor.Id;
            // 色温显示统一走同一 formatter：y 轴、锚点列表与拖动提示都用它。
            _colorTemperatureCurve.OptionLabel = CreateColorTemperatureLabelResolver(temperatureControl);
            _brightnessCurve.Load(stored?.Brightness ?? CurveSettings.Create(false, brightnessRange.CurrentValue), brightnessRange);
            _colorTemperatureCurve.Load(stored?.ColorTemperature ?? CurveSettings.Create(false, temperatureRange.CurrentValue), temperatureRange);

            // 订阅曲线编辑事件，便于防抖持久化。先取消旧订阅，避免切换显示器后残留。
            _brightnessCurve.SettingsChanged -= OnCurveSettingsChanged;
            _colorTemperatureCurve.SettingsChanged -= OnCurveSettingsChanged;
            _brightnessCurve.SettingsChanged += OnCurveSettingsChanged;
            _colorTemperatureCurve.SettingsChanged += OnCurveSettingsChanged;

            // 发布首次不可变调度快照，供后台调度器读取。
            RebuildAndPublishSnapshot();

            CurvePageStatus = stored is null
                ? CurveText("已按当前显示器数值创建曲线。", "Curves were created from the display's current values.")
                : CurveText("已加载此显示器保存的曲线设置。", "Loaded the saved curves for this display.");
            CurveScheduleStatus = _brightnessCurve.IsEnabled || _colorTemperatureCurve.IsEnabled
                ? CurveText("正在按本地时间应用曲线。", "Applying curves by local time.")
                : CurveText("两条曲线均已禁用，调度不写入。", "Both curves are disabled; the scheduler writes nothing.");
            DiagnosticLog.Write("INFO", "curve.settings.loaded",
                $"monitor={monitor.Id.Value}; stored={stored is not null}; brightnessEnabled={_brightnessCurve.IsEnabled}; temperatureEnabled={_colorTemperatureCurve.IsEnabled}; brightnessSupported={brightnessRange.IsSupported}; temperatureSupported={temperatureRange.IsSupported}; brightnessCapabilityKnown={brightnessRange.HasCapabilityData}; temperatureCapabilityKnown={temperatureRange.HasCapabilityData}; brightnessAnchors={_brightnessCurve.Points.Count}; temperatureAnchors={_colorTemperatureCurve.Points.Count}");

            // Persist the sanitized document so the next launch restores exactly this state.
            await SaveCurvesNowAsync();
        }
        catch (Exception exception)
        {
            DiagnosticLog.Write("WARN", "curve.initialize.failed",
                $"monitor={monitor.Id.Value}; errorType={exception.GetType().Name}; message={exception.Message}");
            CurvePageStatus = CurveText($"读取曲线设置失败：{exception.Message}", $"Failed to read curve settings: {exception.Message}");
        }
        finally
        {
            _isLoadingCurves = false;
        }
    }

    private void ClearCurves(string reason)
    {
        _curveMonitorId = null;
        _brightnessCurve.Clear(reason);
        _colorTemperatureCurve.Clear(reason);
        // 发布空快照，使后台调度器进入 Paused 状态并停止为该显示器写入。
        RebuildAndPublishSnapshot();
        CurvePageStatus = reason;
        CurveScheduleStatus = CurveText("未选择显示器，曲线调度已暂停。", "No display selected; curve scheduling is paused.");
        DiagnosticLog.Write("INFO", "curve.state.cleared", $"reason={reason}");
    }

    private uint? ReadConfirmedValue(byte code)
    {
        var control = ContinuousControls.Concat(DiscreteControls).FirstOrDefault(item => item.Code == code);
        return control is not null && control.TryGetConfirmedValue(out var value) ? value : null;
    }

    private void OnCurveSettingsChanged(object? sender, EventArgs e)
    {
        // 曲线被用户编辑后，在 UI 线程重新发布不可变快照，使后台调度器能及时读取新的锚点/启用状态。
        RebuildAndPublishSnapshot();
        ScheduleCurveSave();
    }

    private void ScheduleCurveSave()
    {
        if (_isLoadingCurves || _curveMonitorId is null) return;

        _curveSaveDebounce?.Cancel();
        _curveSaveDebounce?.Dispose();
        _curveSaveDebounce = new CancellationTokenSource();
        var token = _curveSaveDebounce.Token;
        _ = SaveCurvesAfterDelayAsync(token);
    }

    /// <summary>取消防抖并立即落盘当前监视器的曲线设置，用于切换显示器前防止锚点/开关丢失。</summary>
    private async Task FlushCurvesAsync()
    {
        _curveSaveDebounce?.Cancel();
        _curveSaveDebounce?.Dispose();
        _curveSaveDebounce = null;
        // 先 capture 当前 monitor id，避免 flush 期间 ID 被改变导致保存到错误文件。
        var identity = _curveMonitorId?.Value;
        if (identity is not null)
        {
            await SaveCurvesForMonitorAsync(identity);
        }
    }

    private async Task SaveCurvesForMonitorAsync(string monitorId)
    {
        var settings = new MonitorCurveSettings(
            monitorId,
            _brightnessCurve.Capture(),
            _colorTemperatureCurve.Capture());
        try
        {
            await _curveStore.SaveAsync(settings);
        }
        catch (Exception exception)
        {
            DiagnosticLog.Write("WARN", "curve.settings.save.failed",
                $"monitor={monitorId}; errorType={exception.GetType().Name}; message={exception.Message}");
            CurvePageStatus = CurveText($"保存曲线失败：{exception.Message}", $"Failed to save curves: {exception.Message}");
        }
    }

    /// <summary>先落盘旧监视器曲线设置，再清空曲线状态并发布 null 快照，避免旧显示器快照残留。</summary>
    private async Task FlushCurvesThenClearCurvesAsync(string reason)
    {
        await FlushCurvesAsync();
        ClearCurves(reason);
    }

    private async Task SaveCurvesAfterDelayAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(CurveSaveDelay, cancellationToken);
            if (cancellationToken.IsCancellationRequested) return;
            await SaveCurvesNowAsync();
        }
        catch (OperationCanceledException)
        {
            // A newer edit superseded this pending save.
        }
    }

    private async Task SaveCurvesNowAsync()
    {
        if (_curveMonitorId is not { } monitorId) return;

        var settings = new MonitorCurveSettings(
            monitorId.Value,
            _brightnessCurve.Capture(),
            _colorTemperatureCurve.Capture());
        try
        {
            await _curveStore.SaveAsync(settings);
        }
        catch (Exception exception)
        {
            DiagnosticLog.Write("WARN", "curve.settings.save.failed",
                $"monitor={monitorId.Value}; errorType={exception.GetType().Name}; message={exception.Message}");
            CurvePageStatus = CurveText($"保存曲线失败：{exception.Message}", $"Failed to save curves: {exception.Message}");
        }
    }

    private string DescribeScheduleDiagnostic(CurveScheduleDiagnostic diagnostic)
    {
        var isBrightness = diagnostic.Kind == CurveControlKind.Brightness;
        var subjectChinese = isBrightness ? "亮度" : "色温";
        var subjectEnglish = isBrightness ? "brightness" : "color temperature";
        var clock = CurveEvaluator.FormatClock(diagnostic.TimeMinutes);
        var value = diagnostic.Value is { } sampled
            ? isBrightness
                ? sampled.ToString("0", CultureInfo.CurrentCulture)
                : DescribeTemperatureOption((uint)sampled)
            : string.Empty;

        return diagnostic.Result switch
        {
            CurveScheduleDiagnosticKind.Applied => CurveText(
                $"已应用{subjectChinese} {value}（{clock}）。",
                $"Applied {subjectEnglish} {value} at {clock}."),
            CurveScheduleDiagnosticKind.Unchanged => CurveText(
                $"输出未变化，跳过写入（{clock}）。",
                $"Output unchanged; no write was needed ({clock})."),
            CurveScheduleDiagnosticKind.Disabled => CurveText(
                "曲线已禁用，未写入。",
                "The curve is disabled; nothing was written."),
            CurveScheduleDiagnosticKind.Unsupported => CurveText(
                "此曲线在当前显示器上不可用，未写入。",
                "This curve is unavailable on the current display; nothing was written."),
            CurveScheduleDiagnosticKind.Paused => CurveText(
                "未选择显示器，曲线调度已暂停。",
                "No display selected; curve scheduling is paused."),
            _ => CurveText(
                $"写入失败：{diagnostic.Detail}",
                $"Write failed: {diagnostic.Detail}")
        };
    }

    private static string CurveText(string chinese, string english) =>
        LocalizationService.Instance.Language == UiLanguage.Chinese ? chinese : english;
}
