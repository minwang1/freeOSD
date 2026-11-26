using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using MonitorControl.App.Services;
using MonitorControl.App.ViewModels;
using MonitorControl.Core.Models;
using MonitorControl.Core.Services;

namespace MonitorControl.App.Controls;

/// <summary>
/// Editable daily time-series chart drawn with native Avalonia drawing primitives (no chart
/// package). The x axis is the local clock and can be zoomed with the wheel; middle/right drags
/// pan the time window, and a horizontal left drag on empty plot space pans it as well. Anchors
/// are created by clicking empty plot space and dragged with the left button; while an anchor is
/// dragged a translucent readout shows its local time and device value. The curve is sampled from
/// the shared <see cref="CurveEvaluator"/>, so what is drawn is exactly what the scheduler writes.
/// Visual positions are spring-eased toward the stored (device-quantized) values, so dragging and
/// snapping feel elastic while the sampled value itself stays strictly quantized. The selected
/// anchor is owned by <see cref="CurveChartViewModel.SelectedPointIndex"/>, so the anchor list
/// next to the chart highlights the same anchor.
/// </summary>
public sealed class CurveChart : Control
{
    private const double LeftInset = 46;
    private const double RightInset = 14;
    private const double TopInset = 12;
    private const double BottomInset = 24;
    private const double MinSpanMinutes = 60;
    private const double AnchorRadius = 5;
    private const double AnchorHitRadius = 10;
    private const double DragSwell = 1.28;
    private const double CurveThickness = 2;
    private const double ValueEpsilon = 0.01;

    /// <summary>Upper bound for y-axis labels on discrete ranges; denser lists are thinned out.</summary>
    private const int MaxDiscreteLabels = 5;

    /// <summary>Minimum vertical distance (DIP) between two discrete y-axis labels.</summary>
    private const double MinDiscreteLabelGap = 14;
    private const double Stiffness = 260;
    private const double Damping = 0.72;

    /// <summary>Pointer travel (DIP) before a press on empty plot space is read as a drag.</summary>
    private const double DragThreshold = 6;

    public static readonly StyledProperty<IBrush?> PlotBackgroundProperty =
        AvaloniaProperty.Register<CurveChart, IBrush?>(nameof(PlotBackground), defaultValue: Brushes.Transparent);

    public static readonly StyledProperty<IBrush?> GridLineBrushProperty =
        AvaloniaProperty.Register<CurveChart, IBrush?>(nameof(GridLineBrush), defaultValue: Brushes.Transparent);

    public static readonly StyledProperty<IBrush?> CurveLineBrushProperty =
        AvaloniaProperty.Register<CurveChart, IBrush?>(nameof(CurveLineBrush));

    public static readonly StyledProperty<IBrush?> AnchorBrushProperty =
        AvaloniaProperty.Register<CurveChart, IBrush?>(nameof(AnchorBrush));

    public static readonly StyledProperty<IBrush?> AnchorBorderBrushProperty =
        AvaloniaProperty.Register<CurveChart, IBrush?>(nameof(AnchorBorderBrush));

    public static readonly StyledProperty<IBrush?> TextBrushProperty =
        AvaloniaProperty.Register<CurveChart, IBrush?>(nameof(TextBrush), defaultValue: Brushes.Transparent);

    public static readonly StyledProperty<IBrush?> NowBrushProperty =
        AvaloniaProperty.Register<CurveChart, IBrush?>(nameof(NowBrush));

    public static readonly StyledProperty<double> LabelFontSizeProperty =
        AvaloniaProperty.Register<CurveChart, double>(nameof(LabelFontSize), defaultValue: 11);

    public static readonly StyledProperty<Func<double, string>?> ValueFormatterProperty =
        AvaloniaProperty.Register<CurveChart, Func<double, string>?>(nameof(ValueFormatter));

    public static readonly StyledProperty<CurveChartViewModel?> ViewModelProperty =
        AvaloniaProperty.Register<CurveChart, CurveChartViewModel?>(nameof(ViewModel));

    public static readonly StyledProperty<bool> IsCurveEnabledProperty =
        AvaloniaProperty.Register<CurveChart, bool>(nameof(IsCurveEnabled));

    public static readonly StyledProperty<IBrush?> AccentBrushProperty =
        AvaloniaProperty.Register<CurveChart, IBrush?>(nameof(AccentBrush));

    /// <summary>Background of the drag coordinate tooltip; falls back to the plot background.</summary>
    public static readonly StyledProperty<IBrush?> TooltipBackgroundProperty =
        AvaloniaProperty.Register<CurveChart, IBrush?>(nameof(TooltipBackground));

    /// <summary>Text colour of the drag coordinate tooltip; falls back to the chart text brush.</summary>
    public static readonly StyledProperty<IBrush?> TooltipForegroundProperty =
        AvaloniaProperty.Register<CurveChart, IBrush?>(nameof(TooltipForeground));

    private double[] _visualValues = Array.Empty<double>();
    private double[] _visualVelocities = Array.Empty<double>();
    private double _displayMinimum;
    private double _displayMaximum = 100;
    private int? _dragIndex;
    private double _dragOffsetPixels;
    private double _dragSwell = 1;
    private bool _panning;
    private double _panStartX;
    private double _panStartMinutes;

    /// <summary>Set between a left press on empty plot space and the first pointer movement.</summary>
    private bool _pendingLeftPress;

    /// <summary>Position of the left press that is still waiting for the drag threshold.</summary>
    private Avalonia.Point _pressPoint;

    private DispatcherTimer? _animationTimer;

    /// <summary>
    /// Ticks once per second while the chart is attached, purely to advance the "now" marker. The 16 ms
    /// animation timer cannot be reused: it stops as soon as the spring settles, so a marker that must
    /// follow the clock would freeze. This timer only invalidates when the displayed minute actually
    /// changes, so the idle cost is one comparison per second.
    /// </summary>
    private DispatcherTimer? _clockTimer;

    /// <summary>Last minute drawn for the "now" marker; a change here is the only reason to repaint.</summary>
    private int _clockMinute = -1;

    /// <summary>Zone id the "now" marker is resolved in; changes when the view model's zone changes.</summary>
    private string? _markerZoneId;

    private TimeZoneInfo? _markerZone;

    public CurveChart()
    {
        Focusable = true;
        ClipToBounds = true;
        // Re-render when the curve-enabled state toggles so accent/secondary brushes switch.
        IsCurveEnabledProperty.Changed.AddClassHandler<CurveChart>((s, _) => s.InvalidateVisual());
        AccentBrushProperty.Changed.AddClassHandler<CurveChart>((s, _) => s.InvalidateVisual());
        TooltipBackgroundProperty.Changed.AddClassHandler<CurveChart>((s, _) => s.InvalidateVisual());
        TooltipForegroundProperty.Changed.AddClassHandler<CurveChart>((s, _) => s.InvalidateVisual());
        ViewModelProperty.Changed.AddClassHandler<CurveChart>((sender, args) =>
        {
            var chart = sender;
            var oldValue = args.OldValue as CurveChartViewModel;
            var newValue = args.NewValue as CurveChartViewModel;
            if (ReferenceEquals(oldValue, newValue)) return;
            if (oldValue is not null) oldValue.PropertyChanged -= chart.OnViewModelPropertyChanged;
            chart._viewModel = newValue;
            if (newValue is not null)
            {
                newValue.PropertyChanged += chart.OnViewModelPropertyChanged;
                newValue.SelectedPointIndex = -1;
            }

            chart.ResetZoom();
            chart.ResetVisualState();
            chart.InvalidateVisual();
        });
    }

    public IBrush? PlotBackground
    {
        get => GetValue(PlotBackgroundProperty);
        set => SetValue(PlotBackgroundProperty, value);
    }

    public IBrush? GridLineBrush
    {
        get => GetValue(GridLineBrushProperty);
        set => SetValue(GridLineBrushProperty, value);
    }

    public IBrush? CurveLineBrush
    {
        get => GetValue(CurveLineBrushProperty);
        set => SetValue(CurveLineBrushProperty, value);
    }

    public IBrush? AnchorBrush
    {
        get => GetValue(AnchorBrushProperty);
        set => SetValue(AnchorBrushProperty, value);
    }

    public IBrush? AnchorBorderBrush
    {
        get => GetValue(AnchorBorderBrushProperty);
        set => SetValue(AnchorBorderBrushProperty, value);
    }

    public IBrush? TextBrush
    {
        get => GetValue(TextBrushProperty);
        set => SetValue(TextBrushProperty, value);
    }

    public IBrush? NowBrush
    {
        get => GetValue(NowBrushProperty);
        set => SetValue(NowBrushProperty, value);
    }

    public IBrush? AccentBrush
    {
        get => GetValue(AccentBrushProperty);
        set => SetValue(AccentBrushProperty, value);
    }

    /// <summary>Tooltip surface for the drag coordinate readout; falls back to the plot background.</summary>
    public IBrush? TooltipBackground
    {
        get => GetValue(TooltipBackgroundProperty);
        set => SetValue(TooltipBackgroundProperty, value);
    }

    /// <summary>Tooltip text colour; falls back to the chart text brush.</summary>
    public IBrush? TooltipForeground
    {
        get => GetValue(TooltipForegroundProperty);
        set => SetValue(TooltipForegroundProperty, value);
    }

    public bool IsCurveEnabled
    {
        get => GetValue(IsCurveEnabledProperty);
        set => SetValue(IsCurveEnabledProperty, value);
    }

    public double LabelFontSize
    {
        get => GetValue(LabelFontSizeProperty);
        set => SetValue(LabelFontSizeProperty, value);
    }

    /// <summary>Curve data source. Setting it resets the zoom and the visual (eased) state.</summary>
    public CurveChartViewModel? ViewModel
    {
        get => GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    private CurveChartViewModel? _viewModel;

    /// <summary>
    /// Runs when the user presses Ctrl+S over the chart. The owner (not the control) decides what
    /// "save" means for the current draft, so the control stays free of persistence knowledge.
    /// </summary>
    public static readonly StyledProperty<ICommand?> SaveCommandProperty =
        AvaloniaProperty.Register<CurveChart, ICommand?>(nameof(SaveCommand));

    /// <summary>Command bound to Ctrl+S; the chart raises it only while a draft is open.</summary>
    public ICommand? SaveCommand
    {
        get => GetValue(SaveCommandProperty);
        set => SetValue(SaveCommandProperty, value);
    }

    /// <summary>
    /// Runs when the user presses Esc over the chart while a draft is open, which the unsaved bar
    /// presents as discarding that draft. Without a draft, Esc only clears the selection.
    /// </summary>
    public static readonly StyledProperty<ICommand?> CancelCommandProperty =
        AvaloniaProperty.Register<CurveChart, ICommand?>(nameof(CancelCommand));

    /// <summary>Command bound to Esc; the chart raises it only while a draft is open.</summary>
    public ICommand? CancelCommand
    {
        get => GetValue(CancelCommandProperty);
        set => SetValue(CancelCommandProperty, value);
    }

    /// <summary>Formats a device value for the vertical axis labels.</summary>
    public Func<double, string>? ValueFormatter
    {
        get => GetValue(ValueFormatterProperty);
        set => SetValue(ValueFormatterProperty, value);
    }

    /// <summary>Left edge of the visible time window, in local minutes from midnight.</summary>
    public double StartMinutes { get; private set; }

    /// <summary>Width of the visible time window, in minutes (max 1440 = full day).</summary>
    public double SpanMinutes { get; private set; } = CurveEvaluator.MinutesPerDay;

    public bool IsZoomed => SpanMinutes < CurveEvaluator.MinutesPerDay - 0.5;

    public void ResetZoom()
    {
        StartMinutes = 0;
        SpanMinutes = CurveEvaluator.MinutesPerDay;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var bounds = Bounds;
        if (bounds.Width <= 0 || bounds.Height <= 0) return;

        var plot = PlotRect;
        if (plot.Width <= 20 || plot.Height <= 20) return;

        var background = PlotBackground ?? Brushes.Transparent;
        context.FillRectangle(background, new Rect(bounds.Size), 0);

        var gridPen = new Pen(GridLineBrush ?? Brushes.Transparent, 1);
        var textBrush = EffectiveTextBrush;
        var vm = _viewModel;

        // Sync the display range and the spring state first: the axis labels and the curve must
        // agree on the same value range within one frame.
        EnsureVisualState();

        DrawHorizontalGrid(context, plot, gridPen, textBrush);
        DrawVerticalGrid(context, plot, gridPen, textBrush);
        DrawNowMarker(context, plot);

        if (vm is null || !vm.IsReady) return;

        // The curve and its anchors are always drawn once a curve is loaded: they are the user's
        // saved data, so a monitor that is not (or not yet) known to be writable must not hide
        // them. Without a loaded curve (no display selected) the plot stays empty.
        DrawCurve(context, plot, vm);
        DrawAnchors(context, plot, vm);
        DrawDragTooltip(context, plot, vm);

        context.DrawLine(gridPen, plot.BottomLeft, plot.BottomRight);
        context.DrawLine(gridPen, plot.TopLeft, plot.BottomLeft);
    }

    /// <summary>Text/grid brush with a visible fallback, so labels never render transparent.</summary>
    private IBrush EffectiveTextBrush => Visible(TextBrush, Brushes.DimGray);

    /// <summary>Drag tooltip text colour; keeps the chart's text brush when no override is set.</summary>
    private IBrush EffectiveTooltipForeground => Visible(TooltipForeground, EffectiveTextBrush);

    /// <summary>Effective curve line brush: explicit override, then accent when curve enabled, then text brush.</summary>
    private IBrush EffectiveCurveBrush =>
        Visible(CurveLineBrush ?? (IsCurveEnabled ? AccentBrush : TextBrush), EffectiveTextBrush);

    /// <summary>Effective anchor fill brush: explicit override, then accent when curve enabled, then text brush.</summary>
    private IBrush EffectiveAnchorBrush =>
        Visible(AnchorBrush ?? (IsCurveEnabled ? AccentBrush : TextBrush), EffectiveTextBrush);

    /// <summary>Effective anchor border brush: explicit override, then accent when curve enabled, then text brush.</summary>
    private IBrush EffectiveAnchorBorderBrush =>
        Visible(AnchorBorderBrush ?? (IsCurveEnabled ? AccentBrush : TextBrush), EffectiveTextBrush);

    /// <summary>Effective now-marker brush: explicit override, then accent when curve enabled, then text brush.</summary>
    private IBrush EffectiveNowBrush =>
        Visible(NowBrush ?? (IsCurveEnabled ? AccentBrush : TextBrush), EffectiveTextBrush);

    /// <summary>
    /// Replaces a null or fully transparent brush with a visible fallback. Curve and anchor
    /// brushes are optional properties, so a missing or transparent token must never make the
    /// user's curve data disappear.
    /// </summary>
    private static IBrush Visible(IBrush? brush, IBrush fallback)
    {
        if (brush is null) return fallback;
        if (brush is ISolidColorBrush { Color.A: 0 }) return fallback;
        return brush;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var vm = _viewModel;
        if (vm is null) return;

        var point = e.GetPosition(this);
        var properties = e.Properties;

        if (properties.IsRightButtonPressed || properties.IsMiddleButtonPressed)
        {
            _pendingLeftPress = false;
            _dragIndex = null;
            _dragOffsetPixels = 0;
            BeginPan(point.X);
            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }

        if (!properties.IsLeftButtonPressed) return;

        var plot = PlotRect;
        if (!plot.Contains(point))
        {
            vm.SelectedPointIndex = -1;
            InvalidateVisual();
            return;
        }

        Focus();
        e.Handled = true;

        var hitIndex = HitTest(point, plot);
        if (hitIndex >= 0)
        {
            // Pressing an existing anchor always selects it so the anchor list mirrors the chart,
            // even when the channel is not writable. Only dragging needs a known device range.
            vm.SelectedPointIndex = hitIndex;
            if (vm.CanEdit)
            {
                _dragIndex = hitIndex;
                _dragOffsetPixels = point.Y - ValueToY(vm.Points[hitIndex].Value, plot);
                EnsureVisualState();
                if (hitIndex < _visualValues.Length)
                {
                    // The anchor sits under the pointer; the spring then settles it into place.
                    _visualValues[hitIndex] = vm.Points[hitIndex].Value;
                    _visualVelocities[hitIndex] = 0;
                }

                e.Pointer.Capture(this);
                EnsureAnimation();
            }
            else
            {
                InvalidateVisual();
            }

            return;
        }

        // Empty plot space: wait for the drag threshold or the release before deciding whether
        // this press pans the time window (horizontal drag) or adds a new anchor (a click).
        _pendingLeftPress = true;
        _pressPoint = point;
        e.Pointer.Capture(this);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var point = e.GetPosition(this);

        if (_panning)
        {
            ApplyPan(point.X);
            e.Handled = true;
            return;
        }

        if (_pendingLeftPress)
        {
            var deltaX = point.X - _pressPoint.X;
            var deltaY = point.Y - _pressPoint.Y;
            var horizontal = Math.Abs(deltaX);
            var vertical = Math.Abs(deltaY);

            if (horizontal >= DragThreshold && horizontal >= vertical)
            {
                // Horizontal dominance turns the press into a time-window pan; no anchor is touched.
                _pendingLeftPress = false;
                BeginPan(_pressPoint.X);
                ApplyPan(point.X);
            }
            else if (vertical >= DragThreshold && vertical > horizontal)
            {
                // A clear vertical drag is a cancelled click: the user did not mean to add an anchor.
                _pendingLeftPress = false;
            }

            e.Handled = true;
            return;
        }

        var vm = _viewModel;
        if (vm is null || _dragIndex is not { } index || index >= vm.Points.Count) return;

        var plotRect = PlotRect;
        if (plotRect.Width <= 0) return;

        var time = XToTime(Math.Clamp(point.X, plotRect.Left, plotRect.Right), plotRect);
        var value = YToValue(point.Y - _dragOffsetPixels, plotRect);
        vm.MovePoint(index, time, value);
        e.Handled = true;
        EnsureAnimation();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);

        if (_panning)
        {
            _panning = false;
            e.Pointer.Capture(null);
            e.Handled = true;
            return;
        }

        if (_pendingLeftPress)
        {
            // Released without a horizontal pan: a plain click on empty plot space adds an anchor.
            _pendingLeftPress = false;
            e.Pointer.Capture(null);
            AddAnchorAt(_pressPoint);
            e.Handled = true;
            return;
        }

        if (_dragIndex is null)
        {
            // A clearly vertical gesture cancels click-to-add but still captured the pointer.
            // Release it here so the next interaction can target other controls normally.
            e.Pointer.Capture(null);
            return;
        }

        _dragIndex = null;
        _dragOffsetPixels = 0;
        e.Pointer.Capture(null);
        e.Handled = true;
        EnsureAnimation();
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        // Capture can be lost without a release (window switch, another control taking it).
        var wasDragging = _dragIndex is not null;
        _pendingLeftPress = false;
        _panning = false;
        _dragIndex = null;
        _dragOffsetPixels = 0;
        // Drop the drag coordinate tooltip even when the gesture ends without a release.
        if (wasDragging) InvalidateVisual();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        var delta = e.Delta.Y;
        if (Math.Abs(delta) < double.Epsilon) delta = e.Delta.X;
        if (Math.Abs(delta) < double.Epsilon) return;

        ZoomAt(e.GetPosition(this).X, delta > 0 ? 0.8 : 1.25);
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        var vm = _viewModel;
        if (vm is null) return;

        if (e.Key is Key.Delete or Key.Back)
        {
            if (vm.SelectedPointIndex >= 0)
            {
                _dragIndex = null;
                _pendingLeftPress = false;
                _dragOffsetPixels = 0;
                vm.RemovePoint(vm.SelectedPointIndex);
                ResetVisualState();
                EnsureAnimation();
            }

            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            // 清掉拖拽/待按状态对两个分支都成立：Esc 之前指针可能正按着某个锚点，若"无草稿"这一支
            // 直接返回，_dragIndex 会留下来，下一次按下会从一个已经不在指针下的锚点开始拖。
            _dragIndex = null;
            _pendingLeftPress = false;
            _dragOffsetPixels = 0;

            // Esc discards an open draft (the unsaved bar advertises exactly that) and otherwise just
            // clears the selection, so the two gestures never fight each other.
            if (vm.HasDraft)
            {
                ResetVisualState();
                if (CancelCommand is { } cancel && cancel.CanExecute(this)) cancel.Execute(this);
            }
            else
            {
                vm.SelectedPointIndex = -1;
                ResetVisualState();
                InvalidateVisual();
            }

            e.Handled = true;
            return;
        }

        if (e.Key == Key.S && e.KeyModifiers.HasFlag(KeyModifiers.Control) && vm.HasDraft)
        {
            _dragIndex = null;
            _pendingLeftPress = false;
            _dragOffsetPixels = 0;
            ResetVisualState();
            if (SaveCommand is { } save && save.CanExecute(this)) save.Execute(this);
            e.Handled = true;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        var vm = _viewModel;
        if (vm is not null && _dragIndex is { } dragIndex && dragIndex >= vm.Points.Count)
        {
            // The anchor list (or a reset) removed the anchor that was being dragged.
            _dragIndex = null;
            _dragOffsetPixels = 0;
        }

        InvalidateVisual();
        EnsureAnimation();
    }

    /// <summary>Adds one anchor at the released position; the view model selects the new row.</summary>
    private void AddAnchorAt(Avalonia.Point point)
    {
        var vm = _viewModel;
        if (vm is null || !vm.CanEdit) return;

        var plot = PlotRect;
        if (!plot.Contains(point)) return;

        var created = vm.AddPoint(XToTime(point.X, plot), YToValue(point.Y, plot));
        if (created < 0) return;

        EnsureVisualState();
        if (created < _visualValues.Length)
        {
            _visualValues[created] = vm.Points[created].Value;
            _visualVelocities[created] = 0;
        }

        EnsureAnimation();
    }

    private void BeginPan(double originX)
    {
        _panning = true;
        _panStartX = originX;
        _panStartMinutes = StartMinutes;
    }

    /// <summary>Slides the visible time window; the anchors themselves are never modified.</summary>
    private void ApplyPan(double currentX)
    {
        var plot = PlotRect;
        if (plot.Width <= 0) return;

        var deltaMinutes = ((_panStartX - currentX) / plot.Width) * SpanMinutes;
        var maxStart = Math.Max(0, CurveEvaluator.MinutesPerDay - SpanMinutes);
        StartMinutes = Math.Clamp(_panStartMinutes + deltaMinutes, 0, maxStart);
        InvalidateVisual();
    }

    private Rect PlotRect
    {
        get
        {
            var width = Math.Max(0, Bounds.Width - LeftInset - RightInset);
            var height = Math.Max(0, Bounds.Height - TopInset - BottomInset);
            return new Rect(LeftInset, TopInset, width, height);
        }
    }

    private void DrawHorizontalGrid(DrawingContext context, Rect plot, Pen gridPen, IBrush textBrush)
    {
        Func<double, string> formatter = ValueFormatter ?? DefaultValueFormatter;

        // Discrete controls (color temperature) have no meaningful in-between value, so the grid and
        // the labels sit on the real options at their true positions instead of on evenly spaced
        // ticks or a rounded midpoint. This needs the real code range; a fallback range would place
        // them wrongly.
        if (_viewModel?.Range is { IsSupported: true, HasDiscreteValues: true } range)
        {
            DrawDiscreteAxis(context, plot, gridPen, textBrush, formatter, range.DiscreteValues);
            return;
        }

        for (var step = 0; step <= 4; step++)
        {
            var ratio = step / 4d;
            var y = plot.Bottom - (ratio * plot.Height);
            context.DrawLine(gridPen, new Point(plot.Left, y), new Point(plot.Right, y));
        }

        var minimum = _displayMinimum;
        var maximum = _displayMaximum;
        DrawLabel(context, formatter(maximum), new Point(4, plot.Top - 2), textBrush);
        DrawLabel(context, formatter((minimum + maximum) / 2), new Point(4, plot.Top + (plot.Height / 2) - 8), textBrush);
        DrawLabel(context, formatter(minimum), new Point(4, plot.Bottom - 12), textBrush);
    }

    /// <summary>
    /// Draws a grid line and one label per real discrete option, at that option's own y position.
    /// An option whose color temperature cannot be stated — a code the panel defines itself (0x0B
    /// on the affected monitor) or a description that merely names the preset — gets no tick and no
    /// label at all, because a made-up temperature is worse than a missing one; a channel where no
    /// option can be named gets no horizontal grid. Dense lists are thinned to
    /// <see cref="MaxDiscreteLabels"/> entries so the labels stay readable, and the highest readable
    /// option is always attempted so the scale still reaches the top of the reported range.
    /// </summary>
    private void DrawDiscreteAxis(
        DrawingContext context,
        Rect plot,
        Pen gridPen,
        IBrush textBrush,
        Func<double, string> formatter,
        IReadOnlyList<uint> values)
    {
        if (values.Count == 0) return;

        var lastReadable = -1;
        for (var index = values.Count - 1; index >= 0; index--)
        {
            if (!CurveDisplayLabels.IsKelvinReading(formatter(values[index]))) continue;
            lastReadable = index;
            break;
        }

        // Nothing on this channel can be read as a real temperature: leave the axis unlabeled
        // rather than printing codes or invented kelvin values.
        if (lastReadable < 0) return;

        var step = Math.Max(1, (int)Math.Ceiling(values.Count / (double)MaxDiscreteLabels));
        var previousY = double.NaN;
        for (var index = 0; index <= lastReadable; index++)
        {
            if (index % step != 0 && index != lastReadable) continue;

            var label = formatter(values[index]);
            if (!CurveDisplayLabels.IsKelvinReading(label)) continue;

            var y = ValueToY(values[index], plot);
            if (!double.IsNaN(previousY) && Math.Abs(y - previousY) < MinDiscreteLabelGap) continue;

            previousY = y;
            context.DrawLine(gridPen, new Point(plot.Left, y), new Point(plot.Right, y));
            DrawLabel(context, label, new Point(4, y - 8), textBrush);
        }
    }

    private void DrawVerticalGrid(DrawingContext context, Rect plot, Pen gridPen, IBrush textBrush)
    {
        var step = TickStep(SpanMinutes);
        var first = Math.Ceiling(StartMinutes / step) * step;
        for (var time = first; time <= StartMinutes + SpanMinutes + 0.001; time += step)
        {
            var x = TimeToX(time, plot);
            if (x < plot.Left - 0.5 || x > plot.Right + 0.5) continue;
            context.DrawLine(gridPen, new Point(x, plot.Top), new Point(x, plot.Bottom));
            DrawLabel(context, CurveEvaluator.FormatClock(time), new Point(x - 14, plot.Bottom + 6), textBrush);
        }
    }

    private void DrawNowMarker(DrawingContext context, Rect plot)
    {
        var brush = EffectiveNowBrush;
        if (brush is null) return;
        var now = NowMinutes();
        if (now < StartMinutes || now > StartMinutes + SpanMinutes) return;
        var pen = new Pen(Dim(brush, 0.5), 1);
        var x = TimeToX(now, plot);
        context.DrawLine(pen, new Point(x, plot.Top), new Point(x, plot.Bottom));
    }

    /// <summary>
    /// The zone the "now" marker is resolved in: the zone the anchors are expressed in, or the host's
    /// local zone when the curve is a hand-drawn chart with no recipe behind it. Resolved lazily and
    /// cached, so a per-frame marker draw does not hit the timezone database.
    /// </summary>
    private TimeZoneInfo? MarkerZone
    {
        get
        {
            var zoneId = _viewModel?.TimeZoneId;
            if (string.Equals(_markerZoneId, zoneId, StringComparison.Ordinal)) return _markerZone;

            _markerZoneId = zoneId;
            // A stale or unsupported zone id must not blank the marker; fall back to local time.
            _markerZone = CurveTimeZone.TryResolve(zoneId, out var zone) ? zone : null;
            return _markerZone;
        }
    }

    /// <summary>
    /// Minute of day used by the marker. Every call re-reads the clock, so a system-time change or a
    /// DST jump is reflected on the next repaint instead of being cached across ticks.
    /// </summary>
    private double NowMinutes()
    {
        var instant = DateTimeOffset.UtcNow;
        return MarkerZone is { } zone
            ? new CurveClock(zone, instant).LocalMinutes
            : TimeZoneInfo.ConvertTime(instant, TimeZoneInfo.Local).TimeOfDay.TotalMinutes;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        if (_clockTimer is not null) return;

        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += OnClockTick;
        _clockTimer.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_clockTimer is not null)
        {
            _clockTimer.Stop();
            _clockTimer.Tick -= OnClockTick;
            _clockTimer = null;
        }

        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>
    /// Repaints only when the marker's minute changed, which keeps an idle chart at one cheap comparison
    /// per second instead of a full redraw.
    /// </summary>
    private void OnClockTick(object? sender, EventArgs e)
    {
        var minute = (int)NowMinutes();
        if (minute == _clockMinute) return;
        _clockMinute = minute;
        InvalidateVisual();
    }

    private void DrawCurve(DrawingContext context, Rect plot, CurveChartViewModel vm)
    {
        var pen = new Pen(EffectiveCurveBrush, CurveThickness);
        var steps = Math.Max(1, (int)Math.Ceiling(plot.Width / 2));
        var hasPrevious = false;
        var previous = default(Point);

        for (var index = 0; index <= steps; index++)
        {
            var x = plot.Left + ((plot.Width * index) / steps);
            var value = CurveEvaluator.Sample(vm.Points, XToTime(x, plot), vm.BaseValue);
            var y = Math.Clamp(ValueToY(value, plot), plot.Top, plot.Bottom);
            var current = new Point(x, y);
            if (hasPrevious) context.DrawLine(pen, previous, current);
            previous = current;
            hasPrevious = true;
        }
    }

    private void DrawAnchors(DrawingContext context, Rect plot, CurveChartViewModel vm)
    {
        var fill = EffectiveAnchorBrush;
        var border = EffectiveAnchorBorderBrush;
        var window = StartMinutes + SpanMinutes;

        for (var index = 0; index < vm.Points.Count && index < _visualValues.Length; index++)
        {
            var point = vm.Points[index];
            if (point.TimeMinutes < StartMinutes - 1 || point.TimeMinutes > window + 1) continue;

            var x = TimeToX(point.TimeMinutes, plot);
            if (x < plot.Left - AnchorHitRadius || x > plot.Right + AnchorHitRadius) continue;

            var visualY = ValueToY(_visualValues[index], plot);
            var targetY = ValueToY(point.Value, plot);
            var dragging = _dragIndex == index;
            var selected = vm.SelectedPointIndex == index;
            var radius = dragging ? AnchorRadius * _dragSwell : selected ? AnchorRadius * 1.2 : AnchorRadius;
            var pen = new Pen(border, selected ? 2 : 1.5);

            if (selected)
            {
                // A soft halo keeps the anchor that the list highlights easy to spot.
                var haloRadius = AnchorRadius + 5;
                var halo = new Rect(new Point(x - haloRadius, visualY - haloRadius), new Size(haloRadius * 2, haloRadius * 2));
                context.DrawEllipse(Dim(fill, 0.24), null, halo);
            }

            if (dragging && Math.Abs(targetY - visualY) > 0.5)
            {
                // Elastic feedback: a faint marker shows the quantized value the anchor is easing to.
                var ghost = new Rect(new Point(x - radius, targetY - radius), new Size(radius * 2, radius * 2));
                context.DrawEllipse(Dim(fill, 0.28), pen, ghost);
            }

            var rect = new Rect(new Point(x - radius, visualY - radius), new Size(radius * 2, radius * 2));
            context.DrawEllipse(fill, pen, rect);
        }
    }

    /// <summary>
    /// Small translucent readout that follows the anchor being dragged and shows its real
    /// coordinates (local clock + the same device-value formatter used by the axis and the anchor
    /// list). It uses the quantized anchor value, not the spring-eased position, so the numbers
    /// never disagree with the stored point. The box is placed beside the anchor and flipped or
    /// clamped inside the plot so it is never clipped and never covers the anchor.
    /// </summary>
    private void DrawDragTooltip(DrawingContext context, Rect plot, CurveChartViewModel vm)
    {
        if (_dragIndex is not { } index) return;
        if (index < 0 || index >= vm.Points.Count || index >= _visualValues.Length) return;

        var anchor = vm.Points[index];
        var anchorX = TimeToX(anchor.TimeMinutes, plot);
        var anchorY = ValueToY(_visualValues[index], plot);

        var valueText = ValueFormatter?.Invoke(anchor.Value) ?? vm.FormatValue(anchor.Value);
        var timeText = CurveEvaluator.FormatClock(anchor.TimeMinutes);

        var timeFormat = MakeText(timeText, LabelFontSize, Dim(EffectiveTooltipForeground, 0.82));
        var valueFormat = MakeText(valueText, LabelFontSize + 1.5, EffectiveTooltipForeground);

        const double paddingX = 8;
        const double paddingY = 5;
        const double lineGap = 3;
        const double offset = 12;
        const float cornerRadius = 6f;

        var width = Math.Ceiling(Math.Max(timeFormat.Width, valueFormat.Width)) + (paddingX * 2);
        var height = timeFormat.Height + valueFormat.Height + lineGap + (paddingY * 2);

        // Prefer above-right of the anchor; flip to the left when it would leave the plot, and drop
        // below the anchor when there is not enough room above.
        var left = anchorX + offset;
        if (left + width > plot.Right) left = anchorX - offset - width;

        var top = anchorY - height - offset;
        if (top < plot.Top) top = anchorY + offset;

        left = Math.Clamp(left, plot.Left, Math.Max(plot.Left, plot.Right - width));
        top = Math.Clamp(top, plot.Top, Math.Max(plot.Top, plot.Bottom - height));

        var rect = new Rect(new Point(left, top), new Size(width, height));
        var background = Visible(TooltipBackground ?? PlotBackground, Brushes.GhostWhite);
        var border = Visible(GridLineBrush, Dim(EffectiveTooltipForeground, 0.35));

        // A slightly larger rounded rect in the border colour acts as a 1px outline.
        var outline = new Rect(rect.X - 1, rect.Y - 1, rect.Width + 2, rect.Height + 2);
        context.FillRectangle(Dim(border, 0.9), outline, cornerRadius + 1f);
        context.FillRectangle(Dim(background, 0.94), rect, cornerRadius);

        context.DrawText(timeFormat, new Point(left + paddingX, top + paddingY));
        context.DrawText(valueFormat, new Point(left + paddingX, top + paddingY + timeFormat.Height + lineGap));
    }

    /// <summary>Builds a text layout used for measuring and drawing the tooltip and axis labels.</summary>
    private FormattedText MakeText(string text, double fontSize, IBrush brush) =>
        new(
            text,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.Normal, FontStretch.Normal),
            fontSize,
            brush);

    private void DrawLabel(DrawingContext context, string text, Point origin, IBrush brush)
    {
        if (string.IsNullOrEmpty(text)) return;
        context.DrawText(MakeText(text, LabelFontSize, brush), origin);
    }

    private static string DefaultValueFormatter(double value) =>
        Math.Round(value).ToString("0", CultureInfo.CurrentCulture);

    private static double TickStep(double span)
    {
        double[] candidates = [30, 60, 120, 180, 360, 720, 1440];
        foreach (var candidate in candidates)
        {
            if (span / candidate <= 8) return candidate;
        }

        return 1440;
    }

    private void ZoomAt(double anchorX, double factor)
    {
        var plot = PlotRect;
        if (plot.Width <= 0) return;

        var ratio = Math.Clamp((anchorX - plot.Left) / plot.Width, 0, 1);
        var anchorTime = StartMinutes + (ratio * SpanMinutes);
        var newSpan = Math.Clamp(SpanMinutes * factor, MinSpanMinutes, CurveEvaluator.MinutesPerDay);
        var newStart = anchorTime - (ratio * newSpan);

        if (newSpan >= CurveEvaluator.MinutesPerDay - 0.5)
        {
            newSpan = CurveEvaluator.MinutesPerDay;
            newStart = 0;
        }
        else
        {
            newStart = Math.Clamp(newStart, 0, CurveEvaluator.MinutesPerDay - newSpan);
        }

        StartMinutes = newStart;
        SpanMinutes = newSpan;
        InvalidateVisual();
    }

    private double TimeToX(double timeMinutes, Rect plot) =>
        plot.Left + (((timeMinutes - StartMinutes) / SpanMinutes) * plot.Width);

    private double XToTime(double x, Rect plot) =>
        StartMinutes + (((x - plot.Left) / Math.Max(1, plot.Width)) * SpanMinutes);

    private double ValueToY(double value, Rect plot)
    {
        var minimum = _displayMinimum;
        var maximum = _displayMaximum;
        if (maximum <= minimum) maximum = minimum + 1;
        var ratio = (value - minimum) / (maximum - minimum);
        return plot.Bottom - (Math.Clamp(ratio, 0, 1) * plot.Height);
    }

    private double YToValue(double y, Rect plot)
    {
        var minimum = _displayMinimum;
        var maximum = _displayMaximum;
        if (maximum <= minimum) maximum = minimum + 1;
        var ratio = 1 - ((y - plot.Top) / Math.Max(1, plot.Height));
        return minimum + (Math.Clamp(ratio, 0, 1) * (maximum - minimum));
    }

    private int HitTest(Avalonia.Point point, Rect plot)
    {
        var vm = _viewModel;
        if (vm is null) return -1;

        EnsureVisualState();
        var best = -1;
        var bestDistance = double.MaxValue;
        for (var index = 0; index < vm.Points.Count && index < _visualValues.Length; index++)
        {
            var anchor = new Point(
                TimeToX(vm.Points[index].TimeMinutes, plot),
                ValueToY(_visualValues[index], plot));
            if (anchor.X < plot.Left - AnchorHitRadius || anchor.X > plot.Right + AnchorHitRadius) continue;

            var deltaX = anchor.X - point.X;
            var deltaY = anchor.Y - point.Y;
            var distance = Math.Sqrt((deltaX * deltaX) + (deltaY * deltaY));
            if (distance > AnchorHitRadius || distance >= bestDistance) continue;
            best = index;
            bestDistance = distance;
        }

        return best;
    }

    /// <summary>
    /// Value range used for drawing and hit testing. Normally the range the monitor reported;
    /// when the range is unknown (capability read failed) or the channel is not writable, the
    /// extent of the saved anchors is used instead so the user's data stays visible. This is a
    /// display-only range and is never used for device writes.
    /// </summary>
    private void UpdateDisplayRange(CurveChartViewModel vm)
    {
        if (vm.Range.IsSupported && vm.Range.Maximum > vm.Range.Minimum)
        {
            _displayMinimum = vm.Range.Minimum;
            _displayMaximum = vm.Range.Maximum;
            return;
        }

        double minimum = double.MaxValue;
        double maximum = double.MinValue;
        foreach (var point in vm.Points)
        {
            minimum = Math.Min(minimum, point.Value);
            maximum = Math.Max(maximum, point.Value);
        }

        if (minimum > maximum)
        {
            // No anchors and no known range: show a neutral 0–100 window.
            _displayMinimum = 0;
            _displayMaximum = 100;
            return;
        }

        var padding = Math.Max(1, (maximum - minimum) * 0.1);
        _displayMinimum = minimum - padding;
        _displayMaximum = maximum + padding;
    }

    private void EnsureVisualState()
    {
        var vm = _viewModel;
        if (vm is null)
        {
            _displayMinimum = 0;
            _displayMaximum = 100;
            return;
        }

        // The display range can change without the anchor count changing (a reload with the same
        // number of anchors), so it is recomputed on every call.
        UpdateDisplayRange(vm);

        var count = vm.Points.Count;
        if (_visualValues.Length == count) return;

        _visualValues = new double[count];
        _visualVelocities = new double[count];
        for (var index = 0; index < count; index++)
            _visualValues[index] = vm.Points[index].Value;
    }

    private void ResetVisualState()
    {
        _visualValues = Array.Empty<double>();
        _visualVelocities = Array.Empty<double>();
        _dragIndex = null;
        _dragSwell = 1;
        _panning = false;
        _pendingLeftPress = false;
        _dragOffsetPixels = 0;
    }

    private void EnsureAnimation()
    {
        if (_viewModel is null) return;
        if (_animationTimer is null)
        {
            _animationTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _animationTimer.Tick += OnAnimationTick;
        }

        if (!_animationTimer.IsEnabled) _animationTimer.Start();
    }

    private void OnAnimationTick(object? sender, EventArgs e)
    {
        var vm = _viewModel;
        if (vm is null)
        {
            StopAnimation();
            return;
        }

        EnsureVisualState();
        var points = vm.Points;
        const double deltaTime = 1d / 60d;
        var moving = false;

        for (var index = 0; index < points.Count; index++)
        {
            var target = points[index].Value;
            var velocity = _visualVelocities[index] + ((target - _visualValues[index]) * Stiffness * deltaTime);
            velocity *= Damping;
            _visualVelocities[index] = velocity;
            _visualValues[index] += velocity * deltaTime;

            if (Math.Abs(target - _visualValues[index]) > ValueEpsilon || Math.Abs(velocity) > ValueEpsilon)
            {
                moving = true;
                continue;
            }

            _visualValues[index] = target;
            _visualVelocities[index] = 0;
        }

        var targetSwell = _dragIndex.HasValue ? DragSwell : 1;
        _dragSwell += (targetSwell - _dragSwell) * 0.3;
        if (Math.Abs(targetSwell - _dragSwell) > 0.005) moving = true;
        else _dragSwell = targetSwell;

        InvalidateVisual();
        if (!moving) StopAnimation();
    }

    private void StopAnimation()
    {
        _animationTimer?.Stop();
    }

    private static IBrush Dim(IBrush? brush, double opacity)
    {
        if (brush is ISolidColorBrush solid) return new SolidColorBrush(solid.Color, opacity);
        return brush ?? Brushes.Transparent;
    }
}
