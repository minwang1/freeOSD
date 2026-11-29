using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using MonitorControl.Core.Models;

namespace MonitorControl.App.Services;

/// <summary>
/// Shows the transient monitor number in the middle of every display for a few seconds. Each
/// window is placed with the same <see cref="NumberedMonitor"/> bounds the picker used, so the
/// overlay and the picker can never disagree. Mirrored (clone) outputs report the same desktop
/// rectangle and therefore collapse into a single overlay for that area.
/// </summary>
public sealed class DisplayIdentifyOverlay
{
    private static readonly TimeSpan DisplayDuration = TimeSpan.FromSeconds(5);

    private readonly List<Window> _windows = [];
    private DispatcherTimer? _timer;

    public bool IsShowing => _windows.Count > 0;

    public void Show(IReadOnlyList<NumberedMonitor> numbering)
    {
        Close();
        if (numbering is null || numbering.Count == 0) return;

        var coveredAreas = new HashSet<(int Left, int Top, int Width, int Height)>();
        foreach (var display in numbering)
        {
            // Without a desktop rectangle the window cannot be placed; the picker still numbers
            // the display, but there is nothing sensible to draw on screen.
            if (display.Width <= 0 || display.Height <= 0) continue;
            if (!coveredAreas.Add((display.Left, display.Top, display.Width, display.Height))) continue;
            _windows.Add(CreateWindow(display));
        }

        if (_windows.Count == 0) return;

        _timer = new DispatcherTimer { Interval = DisplayDuration };
        _timer.Tick += (_, _) => Close();
        _timer.Start();
        foreach (var window in _windows) window.Show();
    }

    /// <summary>Closes every overlay and stops the timer; safe to call on app/window shutdown.</summary>
    public void Close()
    {
        _timer?.Stop();
        _timer = null;

        foreach (var window in _windows)
        {
            try { window.Close(); }
            catch { /* A window that was never shown cannot be closed; there is nothing to release. */ }
        }

        _windows.Clear();
    }

    private static Window CreateWindow(NumberedMonitor display)
    {
        var window = new Window
        {
            Title = $"freeOSD display {display.Number}",
            Width = Math.Max(1, display.Width),
            Height = Math.Max(1, display.Height),
            Position = new PixelPoint(display.Left, display.Top),
            WindowDecorations = WindowDecorations.None,
            ShowInTaskbar = false,
            ShowActivated = false,
            Topmost = true,
            CanResize = false,
            Background = new SolidColorBrush(Color.FromArgb(0x66, 0x00, 0x00, 0x00)),
            TransparencyLevelHint = [WindowTransparencyLevel.Transparent],
            Content = new TextBlock
            {
                Text = display.Number.ToString(CultureInfo.InvariantCulture),
                FontSize = 160,
                FontWeight = FontWeight.Bold,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };

        // The placement is in physical pixels while Width/Height are device-independent units, so
        // the window is fitted once the platform reports the display's scaling factor.
        window.Opened += (_, _) => FitToPlacement(window, display);
        window.ScalingChanged += (_, _) => FitToPlacement(window, display);
        return window;
    }

    private static void FitToPlacement(Window window, NumberedMonitor display)
    {
        var scaling = window.DesktopScaling > 0 ? window.DesktopScaling : 1.0;
        window.Width = Math.Max(1, display.Width / scaling);
        window.Height = Math.Max(1, display.Height / scaling);
    }
}
