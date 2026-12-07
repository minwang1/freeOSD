using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using MonitorControl.Core.Abstractions;
using MonitorControl.Core.Models;
using MonitorControl.Core.Services;

namespace MonitorControl.Platform.Windows;

/// <summary>
/// Windows pointer capability for the inactive-monitor dim policy. It reads the global cursor
/// position with <c>GetCursorPos</c> and maps it onto the current desktop layout, so the policy only
/// ever sees a <see cref="MonitorId"/>.
///
/// The class also implements <see cref="IMonitorLayoutProvider"/> as a caching decorator. Enumerating
/// the layout means opening every GDI display and every DXVA2 physical monitor handle, which is far
/// too expensive for a 250 ms poll, while the pointer must be mapped against a layout that is at most
/// a couple of seconds old. The host should therefore pass this one instance as both
/// <see cref="IPointerMonitor"/> and <see cref="IMonitorLayoutProvider"/> so the layout is enumerated
/// once and shared.
///
/// A failed read or a failed refresh yields <c>null</c> / an empty layout rather than an exception:
/// the caller must keep the previous state and skip new dim writes, which is the safe answer when the
/// platform cannot be trusted for this poll.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsPointerMonitor : IPointerMonitor, IMonitorLayoutProvider
{
    /// <summary>How long a layout snapshot is reused before the desktop is re-enumerated.</summary>
    public static TimeSpan DefaultLayoutRefreshInterval { get; } = TimeSpan.FromSeconds(2);

    private readonly IMonitorLayoutProvider _inner;
    private readonly TimeSpan _layoutRefreshInterval;
    private readonly TimeProvider _timeProvider;
    private readonly object _sync = new();

    private IReadOnlyList<MonitorPlacement> _placements = Array.Empty<MonitorPlacement>();
    private DateTimeOffset _refreshedAt = DateTimeOffset.MinValue;
    private Task<IReadOnlyList<MonitorPlacement>>? _refresh;

    public WindowsPointerMonitor(
        IMonitorLayoutProvider inner,
        TimeSpan? layoutRefreshInterval = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(inner);

        _inner = inner;
        _layoutRefreshInterval = layoutRefreshInterval ?? DefaultLayoutRefreshInterval;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public async ValueTask<MonitorId?> GetActiveMonitorIdAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Both the cursor position and the placement rectangles are desktop coordinates in physical
        // pixels, so they can be compared directly. A process that is not DPI-aware would have to
        // scale one of them first; the App project does not opt out of DPI awareness.
        if (!Native.GetCursorPos(out var point)) return null;

        var placements = await GetPlacementsAsync(cancellationToken).ConfigureAwait(false);
        if (placements.Count == 0) return null;

        return MonitorLayoutMap.TryGetMonitorId(placements, point.X, point.Y);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<MonitorPlacement>> GetPlacementsAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_sync)
        {
            if (_refreshedAt != DateTimeOffset.MinValue &&
                _timeProvider.GetUtcNow() - _refreshedAt < _layoutRefreshInterval)
            {
                return _placements;
            }
        }

        return await RefreshAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Re-enumerates the desktop layout, reusing an in-flight refresh so a burst of callers produces
    /// one enumeration instead of one per caller.
    /// </summary>
    private async Task<IReadOnlyList<MonitorPlacement>> RefreshAsync(CancellationToken cancellationToken)
    {
        Task<IReadOnlyList<MonitorPlacement>>? pending;
        lock (_sync)
        {
            pending = _refresh;
            if (pending is null)
            {
                pending = LoadAsync(cancellationToken);
                _refresh = pending;
            }
        }

        try
        {
            return await pending.ConfigureAwait(false);
        }
        finally
        {
            lock (_sync)
            {
                if (_refresh == pending) _refresh = null;
            }
        }
    }

    private async Task<IReadOnlyList<MonitorPlacement>> LoadAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<MonitorPlacement> loaded;
        try
        {
            loaded = await _inner.GetPlacementsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // No reliable layout this time. An empty snapshot stops new dim writes rather than
            // mapping the pointer onto a stale rectangle that may no longer exist.
            loaded = Array.Empty<MonitorPlacement>();
        }

        lock (_sync)
        {
            _placements = loaded;
            _refreshedAt = _timeProvider.GetUtcNow();
        }

        return loaded;
    }

    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        internal readonly struct Point
        {
            public readonly int X;
            public readonly int Y;

            public Point(int x, int y)
            {
                X = x;
                Y = y;
            }
        }

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetCursorPos(out Point lpPoint);
    }
}