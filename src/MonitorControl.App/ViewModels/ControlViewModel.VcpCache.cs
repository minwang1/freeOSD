using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using MonitorControl.Core.Models;
using MonitorControl.App.Diagnostics;
using MonitorControl.App.Services;

namespace MonitorControl.App.ViewModels;

public sealed partial class ControlViewModel
{
    /// <summary>
    /// One monitor's fully read initial state: the capability response plus the values of every
    /// advertised initial VCP code. Only complete reads are stored, so a hit can rebuild the
    /// control list without touching hardware.
    /// </summary>
    private sealed record VcpSnapshot(
        MonitorCapabilities Capabilities,
        IReadOnlyDictionary<byte, VcpValue> Values,
        long CompletedAtTicks);

    /// <summary>Partial reads may inform per-channel curve support, but never rebuild control lists.</summary>
    private sealed record CurveVcpSnapshot(
        MonitorCapabilities Capabilities,
        IReadOnlyDictionary<byte, VcpValue> Values,
        long CompletedAtTicks);

    // 快照有效期：外部 OSD 改动能被这个 TTL 吸收，超过就重新读硬件。
    private const double VcpSnapshotTtlMilliseconds = 5000.0;

    private readonly object _vcpSnapshotLock = new();
    private readonly Dictionary<MonitorId, VcpSnapshot> _vcpSnapshots = new();
    private readonly Dictionary<MonitorId, CurveVcpSnapshot> _curveVcpSnapshots = new();
    // 每台显示器一个单调递增的 generation：读取前捕获，提交时校验。
    // invalidate/clear 都会推进它，因此在途读取不会把已被作废的快照写回。
    private readonly Dictionary<MonitorId, long> _vcpSnapshotGenerations = new();
    private long _vcpSnapshotGenerationSeed;
    private CancellationTokenSource? _prefetchCts;
    private int _prefetchRunning;
    // 预取请求：置 1 表示“希望预取”，但要等前台计数归零才真正启动（见 TryStartPrefetchIfIdle）。
    private int _prefetchRequested;
    // 前台 DDC/CI 工作（用户选择/扫描）计数：后台预取只在计数为 0 时发起新的设备请求。
    // 用计数而不是布尔，重叠的选择/扫描不会互相清掉对方的标记。
    private int _foregroundDdcPending;

    private static long VcpSnapshotAgeMilliseconds(VcpSnapshot snapshot)
    {
        var elapsed = Stopwatch.GetTimestamp() - snapshot.CompletedAtTicks;
        return elapsed * 1000L / Stopwatch.Frequency;
    }

    /// <summary>
    /// Returns an unexpired complete snapshot for the monitor. Expired entries are dropped so a
    /// stale snapshot can never be served twice.
    /// </summary>
    private bool TryGetVcpSnapshot(MonitorId id, out VcpSnapshot? snapshot)
    {
        snapshot = null;
        VcpSnapshot? found;
        lock (_vcpSnapshotLock)
        {
            if (!_vcpSnapshots.TryGetValue(id, out found) || found is null)
            {
                return false;
            }
        }

        var ageMs = VcpSnapshotAgeMilliseconds(found);
        if (ageMs > VcpSnapshotTtlMilliseconds)
        {
            lock (_vcpSnapshotLock)
            {
                // 只删除仍然是同一个实例的条目：并发写入的新快照不能被这次过期清理误删。
                if (_vcpSnapshots.TryGetValue(id, out var current) && ReferenceEquals(current, found))
                {
                    _vcpSnapshots.Remove(id);
                }
            }

            DiagnosticLog.Write("INFO", "control.vcp.snapshot.expired", $"monitor={id.Value}; ageMs={ageMs}; ttlMs={(long)VcpSnapshotTtlMilliseconds}");
            return false;
        }

        snapshot = found;
        DiagnosticLog.Write("INFO", "control.vcp.snapshot.hit",
            $"monitor={id.Value}; ageMs={ageMs}; valueCount={found.Values.Count}; featureCount={found.Capabilities.VcpFeatures.Count}");
        return true;
    }

    /// <summary>
    /// Captures the monitor's snapshot generation before a read sequence starts. The matching
    /// <see cref="StoreVcpSnapshot"/> is accepted only while this generation is still current.
    /// </summary>
    private long BeginVcpSnapshotRead(MonitorId id)
    {
        lock (_vcpSnapshotLock)
        {
            var generation = ++_vcpSnapshotGenerationSeed;
            _vcpSnapshotGenerations[id] = generation;
            return generation;
        }
    }

    /// <summary>
    /// Stores a complete snapshot; the timestamp is taken only after every read finished. Returns
    /// false when an invalidate/clear advanced the generation while the reads were running, in which
    /// case the snapshot is dropped instead of resurrecting values the caller already discarded.
    /// </summary>
    private bool StoreVcpSnapshot(MonitorId id, long generation, MonitorCapabilities capabilities, IReadOnlyDictionary<byte, VcpValue> values)
    {
        var advertisedCodes = GetAdvertisedFeatures(capabilities).Keys;
        var requiredCodes = InitialVcpCodes.Where(advertisedCodes.Contains).ToArray();
        if (!VcpSnapshotPolicy.HasAllRequiredValues(requiredCodes, values))
        {
            DiagnosticLog.Write("WARN", "control.vcp.snapshot.skip",
                $"monitor={id.Value}; reason=incomplete-values; requiredCount={requiredCodes.Length}; valueCount={values.Count}");
            return false;
        }

        var completedAtTicks = Stopwatch.GetTimestamp();
        var snapshot = new VcpSnapshot(capabilities, values, completedAtTicks);
        lock (_vcpSnapshotLock)
        {
            if (!_vcpSnapshotGenerations.TryGetValue(id, out var current) || current != generation)
            {
                return false;
            }

            _vcpSnapshots[id] = snapshot;
            _curveVcpSnapshots[id] = new CurveVcpSnapshot(capabilities, values, completedAtTicks);
        }

        DiagnosticLog.Write("INFO", "control.vcp.snapshot.stored",
            $"monitor={id.Value}; valueCount={values.Count}; featureCount={capabilities.VcpFeatures.Count}");

        // 曲线后台任务按显示器保留能力范围：快照刚可用时补一次运行时刷新（不改缓存语义）。
        OnCurveRuntimeSnapshotStored(id);
        return true;
    }

    /// <summary>Stores capability reads for curve gating even when some VCP channels failed.</summary>
    private bool StoreCurveVcpSnapshot(
        MonitorId id,
        long generation,
        MonitorCapabilities capabilities,
        IReadOnlyDictionary<byte, VcpValue> values)
    {
        lock (_vcpSnapshotLock)
        {
            if (!_vcpSnapshotGenerations.TryGetValue(id, out var current) || current != generation)
            {
                return false;
            }

            _curveVcpSnapshots[id] = new CurveVcpSnapshot(capabilities, values, Stopwatch.GetTimestamp());
        }

        OnCurveRuntimeSnapshotStored(id);
        return true;
    }

    /// <summary>
    /// 只读地查看一台显示器尚未过期的完整快照，不驱逐过期项也不写日志。曲线任务用它构造通道范围，
    /// 因此不会干扰 <see cref="TryGetVcpSnapshot"/> 的 TTL/日志行为。
    /// </summary>
    private bool TryPeekVcpSnapshot(MonitorId id, out VcpSnapshot? snapshot)
    {
        lock (_vcpSnapshotLock)
        {
            if (_vcpSnapshots.TryGetValue(id, out snapshot) && snapshot is not null)
            {
                return VcpSnapshotAgeMilliseconds(snapshot) <= VcpSnapshotTtlMilliseconds;
            }
        }

        snapshot = null;
        return false;
    }

    /// <summary>Reads partial curve data without making it eligible for the full control snapshot path.</summary>
    private bool TryPeekCurveVcpSnapshot(MonitorId id, out CurveVcpSnapshot? snapshot)
    {
        lock (_vcpSnapshotLock)
        {
            if (_curveVcpSnapshots.TryGetValue(id, out snapshot) && snapshot is not null)
            {
                return Stopwatch.GetTimestamp() - snapshot.CompletedAtTicks <=
                    VcpSnapshotTtlMilliseconds * Stopwatch.Frequency / 1000.0;
            }
        }

        snapshot = null;
        return false;
    }

    /// <summary>
    /// 只读地取一台显示器缓存的某个初始 VCP 值，用作调度去重的初始基准。
    /// 与 <see cref="TryGetVcpSnapshot"/> 一样要求快照未过期：过期初始值不能证明设备当前值，
    /// 否则外部 OSD 已改动时调度器可能错误地跳过写入。
    /// </summary>
    private bool TryPeekVcpValue(MonitorId id, byte code, out uint value)
    {
        value = 0;
        lock (_vcpSnapshotLock)
        {
            if (_vcpSnapshots.TryGetValue(id, out var snapshot) && snapshot is not null
                && VcpSnapshotAgeMilliseconds(snapshot) <= VcpSnapshotTtlMilliseconds
                && snapshot.Values.TryGetValue(code, out var vcp))
            {
                value = vcp.Current;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Drops one monitor's snapshot. Called before every app-initiated write: a failed write can
    /// still have changed the hardware, so the cached values must not be trusted afterwards.
    /// </summary>
    private void InvalidateVcpSnapshot(MonitorId id, string reason)
    {
        lock (_vcpSnapshotLock)
        {
            _vcpSnapshots.Remove(id);
            _curveVcpSnapshots.Remove(id);
            // 推进 generation：读取尚未结束的在途快照在提交时会被拒绝。
            _vcpSnapshotGenerations[id] = ++_vcpSnapshotGenerationSeed;
        }

        DiagnosticLog.Write("INFO", "control.vcp.snapshot.invalidated", $"monitor={id.Value}; reason={reason}");
    }

    /// <summary>Rescan may find changed hardware, so every cached snapshot is dropped.</summary>
    private void ClearVcpSnapshots(string reason)
    {
        int cleared;
        lock (_vcpSnapshotLock)
        {
            cleared = _vcpSnapshots.Count;
            _vcpSnapshots.Clear();
            _curveVcpSnapshots.Clear();
            // 清空 generation 表：所有在途读取的 generation 都不再匹配，提交会被拒绝。
            // 种子继续单调递增，因此之后新捕获的 generation 不可能与旧的碰撞。
            _vcpSnapshotGenerations.Clear();
        }

        DiagnosticLog.Write("INFO", "control.vcp.snapshot.cleared", $"reason={reason}; clearedEntries={cleared}");
    }

    /// <summary>
    /// Foreground DDC/CI lease. Disposing it ends exactly one begin, so every early return and
    /// exception inside the owning async method still pairs up (the count can never get stuck).
    /// </summary>
    private readonly struct ForegroundDdcLease : IDisposable
    {
        private readonly ControlViewModel _owner;

        public ForegroundDdcLease(ControlViewModel owner) => _owner = owner;

        public void Dispose() => _owner.EndForegroundDdcWork();
    }

    /// <summary>
    /// Marks the start of foreground DDC/CI work and stops any queued background prefetch.
    /// Hold the returned lease for the whole operation (<c>using var</c>) so the matching end runs
    /// on every exit path.
    /// </summary>
    private ForegroundDdcLease BeginForegroundDdcWork()
    {
        Interlocked.Increment(ref _foregroundDdcPending);
        CancelPrefetch();
        return new ForegroundDdcLease(this);
    }

    private void EndForegroundDdcWork()
    {
        // 计数归零时补一次预取启动：StartPrefetch 可能在租约仍被持有时被调用。
        if (Interlocked.Decrement(ref _foregroundDdcPending) == 0)
        {
            TryStartPrefetchIfIdle();
        }
    }

    private void CancelPrefetch()
    {
        var pending = Interlocked.Exchange(ref _prefetchCts, null);
        if (pending is null) return;
        try
        {
            // 不 Dispose：后台循环可能仍持有这个 token（正在执行的原生调用结束后才会退出），
            // 释放后 WaitAsync(token) 会抛 ObjectDisposedException。CancellationTokenSource 没有
            // 非托管句柄（未访问 WaitHandle），让它被 GC 回收即可。
            pending.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 与前台操作竞争时可能已被释放，取消失败不影响前台路径。
        }
    }

    /// <summary>
    /// Requests a background prefetch of every other discovered monitor. The request is honoured
    /// only once no foreground DDC work is pending (the lease that triggered it may still be held),
    /// and the loop re-checks the foreground count before every device call, so a user selection or
    /// a rescan stops it without aborting the native call that is already running.
    /// </summary>
    private void StartPrefetch()
    {
        Interlocked.Exchange(ref _prefetchRequested, 1);
        TryStartPrefetchIfIdle();
    }

    /// <summary>
    /// Starts the queued prefetch when the foreground count is zero. A request that arrives while a
    /// loop is still winding down stays queued and is picked up by that loop's <c>finally</c>.
    /// The actual start is posted to the UI thread because <see cref="Monitors"/> is a bound
    /// collection that must not be enumerated from a background continuation.
    /// </summary>
    private void TryStartPrefetchIfIdle()
    {
        if (Volatile.Read(ref _foregroundDdcPending) > 0) return;
        if (Interlocked.CompareExchange(ref _prefetchRunning, 1, 0) != 0) return;
        if (Interlocked.Exchange(ref _prefetchRequested, 0) != 1)
        {
            Interlocked.Exchange(ref _prefetchRunning, 0);
            return;
        }

        try
        {
            Dispatcher.UIThread.Post(StartPrefetchLoop);
        }
        catch (Exception exception)
        {
            // 关闭过程中无法投递：放弃这一轮，但必须复位运行标记。
            Interlocked.Exchange(ref _prefetchRunning, 0);
            DiagnosticLog.Write("WARN", "control.prefetch.failed",
                $"errorType={exception.GetType().Name}; message={exception.Message}");
        }
    }

    /// <summary>Runs on the UI thread: snapshots the monitor list and launches the background loop.</summary>
    private void StartPrefetchLoop()
    {
        try
        {
            // 上一次预取的 CTS 可能仍在被后台循环引用，先取消再立刻挂上新一轮的 CTS。
            CancelPrefetch();
            var cts = new CancellationTokenSource();
            _prefetchCts = cts;
            var targets = Monitors
                .Where(monitor => monitor.Id != SelectedMonitor?.Id)
                .Select(monitor => monitor.Id.Value)
                .ToArray();
            if (targets.Length == 0)
            {
                _prefetchCts = null;
                Interlocked.Exchange(ref _prefetchRunning, 0);
                return;
            }

            DiagnosticLog.Write("INFO", "control.prefetch.started", $"monitorCount={targets.Length}; monitors={string.Join(",", targets)}");
            _ = PrefetchOtherMonitorsAsync(cts, cts.Token);
        }
        catch (Exception exception)
        {
            Interlocked.Exchange(ref _prefetchRunning, 0);
            DiagnosticLog.Write("WARN", "control.prefetch.failed",
                $"errorType={exception.GetType().Name}; message={exception.Message}");
        }
    }

    private async Task PrefetchOtherMonitorsAsync(CancellationTokenSource owner, CancellationToken token)
    {
        try
        {
            var targets = Monitors
                .Where(monitor => monitor.Id != SelectedMonitor?.Id)
                .ToList();
            foreach (var monitor in targets)
            {
                if (token.IsCancellationRequested) break;
                // 用户切换/扫描期间不排队新的后台请求。
                if (Volatile.Read(ref _foregroundDdcPending) > 0)
                {
                    DiagnosticLog.Write("INFO", "control.prefetch.paused", $"monitor={monitor.Id.Value}; reason=foreground-pending");
                    break;
                }

                await PrefetchMonitorAsync(monitor, token).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            DiagnosticLog.Write("WARN", "control.prefetch.failed", $"errorType={exception.GetType().Name}; message={exception.Message}");
        }
        finally
        {
            // 复位运行标记：被取消的旧循环（_prefetchCts 已被置空）必须复位，否则后续预取永远被挡住；
            // 但新一轮已经挂上新 CTS 时不能踩掉它的标记。
            if (_prefetchCts is null || ReferenceEquals(_prefetchCts, owner))
            {
                Interlocked.Exchange(ref _prefetchRunning, 0);
            }

            if (ReferenceEquals(_prefetchCts, owner)) _prefetchCts = null;
            DiagnosticLog.Write("INFO", "control.prefetch.completed", $"cancelled={token.IsCancellationRequested}");

            // 运行期间可能又来了新的预取请求（例如刚完成一次选择/扫描）：标记空闲后补一次。
            TryStartPrefetchIfIdle();
        }
    }

    private async Task PrefetchMonitorAsync(MonitorDescriptor monitor, CancellationToken token)
    {
        // 已有未过期的完整快照就不再读硬件：命中只说明“可以直接用”，不刷新时间戳，
        // 过期或不完整的快照不会被 TryGetVcpSnapshot 返回。
        if (TryGetVcpSnapshot(monitor.Id, out _))
        {
            DiagnosticLog.Write("INFO", "control.prefetch.skipped",
                $"monitor={monitor.Id.Value}; reason=snapshot-fresh");
            return;
        }

        MonitorCapabilities capabilities;
        if (!await TryBeginBackgroundDdcCallAsync(monitor.Id, token).ConfigureAwait(false)) return;
        // 拿到这台显示器的锁之后再捕获 generation：与前台的读取/提交串行，不会误伤在途的前台快照。
        var generation = BeginVcpSnapshotRead(monitor.Id);
        try
        {
            capabilities = await _backend.GetCapabilitiesAsync(monitor.Id, token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            DiagnosticLog.Write("WARN", "control.prefetch.capabilities_failed",
                $"monitor={monitor.Id.Value}; stage=capabilities-prefetch; errorType={exception.GetType().Name}; message={exception.Message}");
            return;
        }
        finally
        {
            MonitorGate(monitor.Id).Release();
        }

        var features = GetAdvertisedFeatures(capabilities);
        var values = new Dictionary<byte, VcpValue>();
        var readErrors = new Dictionary<byte, string>();
        foreach (var code in InitialVcpCodes.Where(features.ContainsKey).OrderBy(code => code))
        {
            if (token.IsCancellationRequested) return;
            if (!await TryBeginBackgroundDdcCallAsync(monitor.Id, token).ConfigureAwait(false)) return;
            try
            {
                values[code] = await _backend.ReadVcpAsync(monitor.Id, code, token).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                // 部分失败不进入完整 VCP 快照，但继续读取其他码，供曲线按通道独立判断能力。
                DiagnosticLog.Write("WARN", "control.prefetch.vcp_failed",
                    $"monitor={monitor.Id.Value}; stage=vcp-prefetch; code=0x{code:X2}; errorType={exception.GetType().Name}; message={exception.Message}");
                readErrors[code] = exception.Message;
            }
            finally
            {
                MonitorGate(monitor.Id).Release();
            }
        }

        if (token.IsCancellationRequested) return;
        var stored = readErrors.Count == 0 && values.Count > 0
            ? StoreVcpSnapshot(monitor.Id, generation, capabilities, values)
            : StoreCurveVcpSnapshot(monitor.Id, generation, capabilities, values);
        if (!stored)
        {
            // 读取期间该显示器被 invalidate（写入）或 clear（扫描）：快照作废，不写回。
            DiagnosticLog.Write("INFO", "control.prefetch.skipped",
                $"monitor={monitor.Id.Value}; reason=invalidated-during-read");
            return;
        }

        DiagnosticLog.Write(readErrors.Count == 0 ? "INFO" : "WARN", "control.prefetch.stored",
            $"monitor={monitor.Id.Value}; valueCount={values.Count}; featureCount={features.Count}; fullSnapshot={readErrors.Count == 0 && values.Count > 0}; failedCodeCount={readErrors.Count}");
    }

    /// <summary>
    /// Takes this monitor's gate only if no foreground work is pending and that monitor is free right
    /// now. Only the same <see cref="MonitorId"/> can make this fail, so a background prefetch never
    /// blocks (or is blocked by) another monitor's foreground load. Returns false (leaving the gate
    /// untouched) when the background request must not start.
    /// </summary>
    private async Task<bool> TryBeginBackgroundDdcCallAsync(MonitorId id, CancellationToken token)
    {
        if (token.IsCancellationRequested) return false;
        if (Volatile.Read(ref _foregroundDdcPending) > 0)
        {
            DiagnosticLog.Write("INFO", "control.prefetch.skipped", $"monitor={id.Value}; reason=foreground-pending");
            return false;
        }

        try
        {
            if (!await MonitorGate(id).WaitAsync(0, token).ConfigureAwait(false))
            {
                DiagnosticLog.Write("INFO", "control.prefetch.skipped", $"monitor={id.Value}; reason=monitor-gate-busy");
                return false;
            }
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (ObjectDisposedException)
        {
            // 预取已被取消：放弃这次后台请求，不占用设备锁。
            return false;
        }

        return true;
    }

    private static IEnumerable<byte> InitialVcpCodes => ContinuousCodes.Concat(DiscreteCodes);

    private static IReadOnlyDictionary<byte, VcpFeature> GetAdvertisedFeatures(MonitorCapabilities capabilities) =>
        capabilities.VcpFeatures
            .Where(feature => feature.Availability != CapabilityAvailability.Unsupported)
            .Where(feature => feature.Discovery == VcpCapabilityDiscovery.Advertised)
            .GroupBy(feature => feature.Code)
            .ToDictionary(group => group.Key, group => group.First());

    private static VcpValueOption[] BuildDiscreteOptions(VcpFeature feature)
    {
        var (_, _, fallbackOptions) = Describe(feature.Code);
        // 色温选项的显示名与其他曲线表面共用同一套 Kelvin 标签，避免控制页显示裸 0xNN。
        var friendlyLabels = new Dictionary<uint, string>(CurveDisplayLabels.ColorTemperatureKelvinLabels);
        foreach (var option in fallbackOptions) friendlyLabels[option.Value] = option.Label;
        return feature.EnumeratedValues is { Count: > 0 }
            ? feature.EnumeratedValues.Select(pair => new VcpValueOption(pair.Key,
                friendlyLabels.TryGetValue(pair.Key, out var friendlyLabel)
                    ? friendlyLabel
                    : string.IsNullOrWhiteSpace(pair.Value) ? $"0x{pair.Key:X2}" : pair.Value)).ToArray()
            : fallbackOptions;
    }

    /// <summary>
    /// Builds the bound control lists from already known values. Used by both the hardware path
    /// (values just read, <paramref name="readErrors"/> filled per code) and the snapshot fast path
    /// (no errors), so both produce identical controls.
    /// </summary>
    private void BuildControlsFromValues(
        MonitorDescriptor monitor,
        IReadOnlyDictionary<byte, VcpFeature> features,
        IReadOnlyDictionary<byte, VcpValue> values,
        IReadOnlyDictionary<byte, string>? readErrors,
        List<VcpControlViewModel> continuous,
        List<VcpControlViewModel> discrete)
    {
        foreach (var code in ContinuousCodes)
        {
            if (!features.TryGetValue(code, out var feature)) continue;
            var (name, _, _) = Describe(code);
            if (values.TryGetValue(code, out var value))
            {
                var maximum = value.Maximum is > 0 ? value.Maximum.Value
                    : feature.MaximumValue is > 0 ? feature.MaximumValue.Value : 100u;
                continuous.Add(new VcpControlViewModel(this, code, name, true,
                    monitor.Id, maximum, null, value.Current));
            }
            else
            {
                continuous.Add(new VcpControlViewModel(this, code, name, true,
                    monitor.Id, feature.MaximumValue is > 0 ? feature.MaximumValue.Value : 100u,
                    readErrors is not null && readErrors.TryGetValue(code, out var error) ? error : null, null));
            }
        }

        foreach (var code in DiscreteCodes)
        {
            if (!features.TryGetValue(code, out var feature)) continue;
            var (name, _, _) = Describe(code);
            var options = BuildDiscreteOptions(feature);
            if (values.TryGetValue(code, out var value))
            {
                discrete.Add(new VcpControlViewModel(this, code, name, false,
                    monitor.Id, 0, null, value.Current, options));
            }
            else
            {
                discrete.Add(new VcpControlViewModel(this, code, name, false,
                    monitor.Id, 0,
                    readErrors is not null && readErrors.TryGetValue(code, out var error) ? error : null, null, options));
            }
        }
    }
}
