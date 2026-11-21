using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Windows.Input;
using MonitorControl.App.Services;
using MonitorControl.Core.Models;
using MonitorControl.Core.Services;

namespace MonitorControl.App.ViewModels;

/// <summary>
/// View model for one editable daily curve (brightness or color temperature). It owns the
/// anchors, the shared anchor selection, the per-row display models of the anchor list, the
/// reported device range, and the localized capability/schedule text; the chart control only
/// turns pointer input into anchor edits and renders the result. Every mutation raises
/// <see cref="SettingsChanged"/> so the owner can persist the per-monitor document.
/// </summary>
public sealed class CurveChartViewModel : ObservableObject
{
    private readonly CurveControlKind _kind;
    private readonly List<CurvePoint> _points = [];
    private readonly ObservableCollection<CurveAnchorRowViewModel> _anchorRows = [];
    private CurveDeviceRange _range;
    private double _baseValue;
    private bool _isEnabled;
    private bool _isReady;
    private int _selectedPointIndex = -1;
    private string _anchorCountText = "";
    private string _scheduleText = "";

    public CurveChartViewModel(CurveControlKind kind)
    {
        _kind = kind;
        _range = new CurveDeviceRange(kind, false, 0, 100, 0, Array.Empty<uint>(),
            "Curve capabilities have not been read for a monitor yet.", HasCapabilityData: false);
        _anchorCountText = DescribeAnchorCount();
        _scheduleText = Localize2("等待显示器数据。", "Waiting for display data.");
    }

    public CurveControlKind Kind => _kind;

    /// <summary>Localized card title, for example 亮度 / 色温.</summary>
    public string Title => _kind == CurveControlKind.Brightness
        ? Localize("亮度")
        : Localize("色温");

    /// <summary>Maps a reported discrete option to its display label; set by the owner.</summary>
    public Func<uint, string>? OptionLabel { get; set; }

    public CurveDeviceRange Range
    {
        get => _range;
        private set
        {
            if (ReferenceEquals(_range, value)) return;
            _range = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsSupported));
            OnPropertyChanged(nameof(IsReady));
            OnPropertyChanged(nameof(CanEdit));
            OnPropertyChanged(nameof(HasCapabilityData));
            OnPropertyChanged(nameof(IsCapabilityUnknown));
            OnPropertyChanged(nameof(CanToggleEnabled));
            OnPropertyChanged(nameof(CapabilityText));
        }
    }

    public bool IsReady => _isReady;

    public bool IsSupported => _range.IsSupported;

    /// <summary>True when the monitor's capability data was read; false means "unknown".</summary>
    public bool HasCapabilityData => _range.HasCapabilityData;

    /// <summary>
    /// True when the channel is unavailable *and* the capability query failed, so the UI must say
    /// "unknown" instead of claiming the monitor cannot do it.
    /// </summary>
    public bool IsCapabilityUnknown => IsReady && _range.IsCapabilityUnknown;

    /// <summary>When false the curve is not sampled and the chart cannot be edited.</summary>
    public bool CanEdit => IsReady && IsSupported;

    /// <summary>
    /// Whether the local enable switch accepts input. The switch only stores a per-monitor
    /// preference, and the scheduler already refuses to write any channel whose range is not
    /// supported, so it stays usable while capabilities are unknown (a failed capability read must
    /// not produce a dead switch). It is disabled when the monitor is known not to offer the
    /// control, which keeps that channel safely off.
    /// </summary>
    public bool CanToggleEnabled => IsReady && (IsSupported || IsCapabilityUnknown);

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (_isEnabled == value) return;
            _isEnabled = value;
            OnPropertyChanged();
            SettingsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public double BaseValue
    {
        get => _baseValue;
        private set
        {
            if (Math.Abs(_baseValue - value) <= double.Epsilon) return;
            _baseValue = value;
            OnPropertyChanged();
        }
    }

    public IReadOnlyList<CurvePoint> Points => _points;

    /// <summary>
    /// Rows of the anchor list beside the chart. Rows are rebuilt whenever anchors are added or
    /// removed and updated in place while an anchor is dragged, so the list mirrors the chart.
    /// </summary>
    public ObservableCollection<CurveAnchorRowViewModel> AnchorRows => _anchorRows;

    /// <summary>True when the anchor list has at least one row; drives the list's visibility.</summary>
    public bool HasAnchorRows => _anchorRows.Count > 0;

    /// <summary>True when the anchor list is empty; drives the empty-state placeholder.</summary>
    public bool IsAnchorListEmpty => !HasAnchorRows;

    /// <summary>
    /// Shared anchor selection for the chart and the anchor list (-1 when nothing is selected).
    /// Both views read and write this property, so a selection can never drift apart.
    /// </summary>
    public int SelectedPointIndex
    {
        get => _selectedPointIndex;
        set
        {
            var candidate = value >= 0 && value < _points.Count ? value : -1;
            if (_selectedPointIndex == candidate) return;
            _selectedPointIndex = candidate;
            OnPropertyChanged();
        }
    }

    /// <summary>Human readable statement of what the monitor reported as writable.</summary>
    public string CapabilityText => DescribeCapability();

    /// <summary>Anchor count / curve summary shown above the anchor list.</summary>
    public string AnchorCountText
    {
        get => _anchorCountText;
        private set => SetField(ref _anchorCountText, value);
    }

    /// <summary>Last scheduler result for this curve, or why it is not running.</summary>
    public string ScheduleText
    {
        get => _scheduleText;
        private set => SetField(ref _scheduleText, value);
    }

    /// <summary>Raised after any user edit so the owner can persist the curve.</summary>
    public event EventHandler? SettingsChanged;

    /// <summary>Loads saved settings against the monitor's current reported range.</summary>
    public void Load(CurveSettings settings, CurveDeviceRange range)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(range);

        var sanitized = CurveEvaluator.Sanitize(settings, range, range.CurrentValue);
        _isReady = true;
        Range = range;
        _isEnabled = sanitized.IsEnabled;
        BaseValue = sanitized.BaseValue;
        _points.Clear();
        _points.AddRange(sanitized.Points);
        _selectedPointIndex = -1;
        RebuildAnchorRows();
        OnPropertyChanged(nameof(SelectedPointIndex));
        RaiseCurveChanged();
        ScheduleText = Localize2("曲线已加载。", "Curve loaded.");
    }

    /// <summary>Clears the loaded range, for example when no monitor is selected.</summary>
    public void Clear(string reason)
    {
        _isReady = false;
        _isEnabled = false;
        _points.Clear();
        _selectedPointIndex = -1;
        RebuildAnchorRows();
        _range = new CurveDeviceRange(_kind, false, 0, 100, 0, Array.Empty<uint>(), reason, HasCapabilityData: false);
        OnPropertyChanged(nameof(Range));
        OnPropertyChanged(nameof(IsSupported));
        OnPropertyChanged(nameof(IsReady));
        OnPropertyChanged(nameof(CanEdit));
        OnPropertyChanged(nameof(HasCapabilityData));
        OnPropertyChanged(nameof(IsCapabilityUnknown));
        OnPropertyChanged(nameof(CanToggleEnabled));
        OnPropertyChanged(nameof(CapabilityText));
        OnPropertyChanged(nameof(SelectedPointIndex));
        BaseValue = 0;
        RaiseCurveChanged();
        ScheduleText = reason;
    }

    public CurveSettings Capture() => new(_isEnabled, _baseValue, CurveEvaluator.Normalize(_points));

    /// <summary>Resets the curve to a horizontal line at the monitor's current value.</summary>
    public void Reset()
    {
        if (!CanEdit) return;
        _points.Clear();
        BaseValue = CurveEvaluator.ClampToRange(_range.CurrentValue, _range);
        _selectedPointIndex = -1;
        RebuildAnchorRows();
        OnPropertyChanged(nameof(SelectedPointIndex));
        RaiseCurveChanged();
    }

    /// <summary>Constrains a raw value to what the monitor reported (device units).</summary>
    public double Quantize(double value) =>
        _range.IsSupported ? CurveEvaluator.ClampToRange(value, _range) : value;

    /// <summary>Adds an anchor, selects it and returns its index in <see cref="Points"/>.</summary>
    public int AddPoint(double timeMinutes, double value)
    {
        if (!CanEdit) return -1;
        var point = new CurvePoint(CurveEvaluator.NormalizeTime(timeMinutes), Quantize(value));
        var candidates = new List<CurvePoint>(_points.Count + 1) { point };
        candidates.AddRange(_points);
        var normalized = CurveEvaluator.Normalize(candidates);
        ReplacePoints(normalized);
        var index = IndexOfTime(normalized, point.TimeMinutes);
        RebuildAnchorRows();
        SelectedPointIndex = index;
        RaiseCurveChanged();
        return index;
    }

    /// <summary>
    /// Moves one anchor. The time is clamped between its neighbours so anchor order (and the
    /// index used while dragging) stays stable, and the value is quantized for the device. The
    /// anchor row for that index is refreshed in place so the list follows the drag.
    /// </summary>
    public void MovePoint(int index, double timeMinutes, double value)
    {
        if (!CanEdit || index < 0 || index >= _points.Count) return;

        const double minimumGap = 0.5;
        var lower = index > 0 ? _points[index - 1].TimeMinutes + minimumGap : 0;
        var upper = index < _points.Count - 1
            ? _points[index + 1].TimeMinutes - minimumGap
            : CurveEvaluator.MinutesPerDay - 0.001;
        var requested = double.IsFinite(timeMinutes) ? timeMinutes : 0;
        var time = Math.Clamp(requested, lower, Math.Max(lower, upper));
        _points[index] = new CurvePoint(time, Quantize(value));
        UpdateAnchorRow(index);
        OnPropertyChanged(nameof(Points));
        OnPropertyChanged(nameof(AnchorCountText));
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Removes one anchor; returns false when there was nothing to remove. The selection is
    /// repaired so it keeps pointing at the same anchor (its index shifted) or at a neighbour
    /// when the selected anchor itself was removed.
    /// </summary>
    /// <remarks>
    /// Deleting an anchor only edits this local curve document and never touches hardware, so it
    /// stays available whenever the curve is loaded — including when the monitor is not known to
    /// support the channel or the capability query failed. Only adding or dragging needs a known
    /// writable range, because those values are quantized against the device range.
    /// </remarks>
    public bool RemovePoint(int index)
    {
        if (!_isReady || index < 0 || index >= _points.Count) return false;

        var previousSelection = _selectedPointIndex;
        _points.RemoveAt(index);
        RebuildAnchorRows();

        var nextSelection = previousSelection;
        if (nextSelection > index) nextSelection -= 1;
        else if (nextSelection == index) nextSelection = Math.Min(index, _points.Count - 1);
        SelectedPointIndex = nextSelection;

        RaiseCurveChanged();
        return true;
    }

    /// <summary>Formats a device value for chart axis labels and anchor rows.</summary>
    public string FormatValue(double value)
    {
        if (_kind == CurveControlKind.ColorTemperature)
            return DescribeOption((uint)Math.Round(Math.Clamp(value, 0, uint.MaxValue), MidpointRounding.AwayFromZero));
        return Math.Round(value, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.CurrentCulture);
    }

    /// <summary>供图表绑定的垂直轴格式化器（亮度显示数值，色温显示设备选项标签）。</summary>
    public Func<double, string>? ValueFormatter => FormatValue;

    /// <summary>
    /// Label for one color-temperature code: the owner-supplied device description first, then the
    /// shared Kelvin table, then a localized "custom color temperature" label that keeps the code.
    /// A bare hex code is never used as the only readable name.
    /// </summary>
    public string DescribeOption(uint value)
    {
        if (_kind != CurveControlKind.ColorTemperature) return value.ToString(CultureInfo.InvariantCulture);
        var label = OptionLabel?.Invoke(value);
        if (!string.IsNullOrWhiteSpace(label) && CurveDisplayLabels.IsReadable(label)) return label;
        return CurveDisplayLabels.DescribeColorTemperature(value);
    }

    /// <summary>Raises the "not running" text without touching curve data.</summary>
    public void SetScheduleText(string text)
    {
        ScheduleText = text;
    }

    private void ReplacePoints(IReadOnlyList<CurvePoint> points)
    {
        _points.Clear();
        _points.AddRange(points);
        OnPropertyChanged(nameof(Points));
    }

    /// <summary>Rebuilds the anchor rows from the current anchor list, in time order.</summary>
    private void RebuildAnchorRows()
    {
        _anchorRows.Clear();
        for (var index = 0; index < _points.Count; index++)
        {
            var point = _points[index];
            // A for-loop variable is shared by all iterations, so each row keeps its own copy.
            var rowIndex = index;
            _anchorRows.Add(new CurveAnchorRowViewModel(
                rowIndex,
                CurveEvaluator.FormatClock(point.TimeMinutes),
                FormatValue(point.Value),
                () => RemovePoint(rowIndex)));
        }

        OnPropertyChanged(nameof(HasAnchorRows));
        OnPropertyChanged(nameof(IsAnchorListEmpty));
    }

    /// <summary>Refreshes one row's time and value text after its anchor moved.</summary>
    private void UpdateAnchorRow(int index)
    {
        if (index < 0 || index >= _anchorRows.Count || index >= _points.Count) return;
        var point = _points[index];
        _anchorRows[index].Update(CurveEvaluator.FormatClock(point.TimeMinutes), FormatValue(point.Value));
    }

    private void RaiseCurveChanged()
    {
        OnPropertyChanged(nameof(Points));
        OnPropertyChanged(nameof(BaseValue));
        OnPropertyChanged(nameof(IsEnabled));
        AnchorCountText = DescribeAnchorCount();
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    private string DescribeAnchorCount()
    {
        var count = _points.Count;
        return count == 0
            ? Localize2("暂无锚点，曲线为水平线。", "No anchors; the curve is a horizontal line.")
            : Localize2($"锚点 {count} 个。", $"{count} anchor(s).");
    }

    private string DescribeCapability()
    {
        if (!_isReady)
            return Localize2("尚未读取显示器能力。", "Display capabilities have not been read yet.");

        if (!_range.IsSupported)
        {
            // A failed capability read is reported as unknown, not as a missing feature: the
            // persisted anchors stay visible and deletable, and no hardware write happens.
            if (!_range.HasCapabilityData)
            {
                return _kind == CurveControlKind.Brightness
                    ? Localize2(
                        "无法读取显示器的 DDC/CI 能力列表（可能暂时失败），亮度可写范围未知。已保存的锚点仍然显示，但曲线不会写入硬件；请重新扫描显示器后再试。",
                        "The display's DDC/CI capability list could not be read, so the writable brightness range is unknown. Saved anchors are still shown, but the curve writes nothing; rescan the display and try again.")
                    : Localize2(
                        "无法读取显示器的 DDC/CI 能力列表（可能暂时失败），色温可写选项未知。已保存的锚点仍然显示，但曲线不会写入硬件；请重新扫描显示器后再试。",
                        "The display's DDC/CI capability list could not be read, so the writable color-temperature options are unknown. Saved anchors are still shown, but the curve writes nothing; rescan the display and try again.");
            }

            return _kind == CurveControlKind.Brightness
                ? Localize2("此显示器未报告可写的亮度控制，曲线不可用。", "This display does not report a writable brightness control; the curve is unavailable.")
                : Localize2("此显示器未报告可写的色温选项，曲线不可用。", "This display does not report writable color-temperature options; the curve is unavailable.");
        }

        if (_kind == CurveControlKind.Brightness)
        {
            return Localize2(
                $"设备报告的亮度范围：{_range.Minimum:0}–{_range.Maximum:0}。",
                $"Reported brightness range: {_range.Minimum:0}–{_range.Maximum:0}.");
        }

        var labels = string.Join(
            LocalizationService.Instance.Language == UiLanguage.Chinese ? "、" : ", ",
            _range.DiscreteValues.Select(DescribeOption));
        return Localize2(
            $"设备报告的可写色温：{labels}。",
            $"Writable color temperatures reported by the display: {labels}.");
    }

    private static int IndexOfTime(IReadOnlyList<CurvePoint> points, double timeMinutes)
    {
        for (var index = 0; index < points.Count; index++)
        {
            if (Math.Abs(points[index].TimeMinutes - timeMinutes) <= 0.0001) return index;
        }

        return points.Count == 0 ? -1 : 0;
    }

    private static string Localize2(string chinese, string english) =>
        LocalizationService.Instance.Language == UiLanguage.Chinese ? chinese : english;
}

/// <summary>
/// One row of the anchor list beside a curve chart. The row keeps the local clock text and the
/// device value text of its anchor, and exposes the delete command for that exact anchor.
/// </summary>
public sealed class CurveAnchorRowViewModel : ObservableObject
{
    private string _timeText;
    private string _valueText;

    public CurveAnchorRowViewModel(int index, string timeText, string valueText, Action deleteAnchor)
    {
        Index = index;
        _timeText = timeText;
        _valueText = valueText;
        DeleteCommand = new RelayCommand(deleteAnchor);
    }

    /// <summary>Index of this anchor in the owning curve's point list.</summary>
    public int Index { get; }

    /// <summary>Local clock position of the anchor, formatted HH:mm.</summary>
    public string TimeText
    {
        get => _timeText;
        private set => SetField(ref _timeText, value);
    }

    /// <summary>Device value of the anchor, in the unit the monitor reports.</summary>
    public string ValueText
    {
        get => _valueText;
        private set => SetField(ref _valueText, value);
    }

    /// <summary>Removes exactly this anchor from the owning curve.</summary>
    public ICommand DeleteCommand { get; }

    /// <summary>Refreshes the row text after its anchor moved.</summary>
    public void Update(string timeText, string valueText)
    {
        TimeText = timeText;
        ValueText = valueText;
    }
}