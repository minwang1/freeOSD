using System.ComponentModel;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using MonitorControl.Core.Abstractions;
using MonitorControl.Core.Models;
using MonitorControl.Core.Services;

namespace MonitorControl.Platform.Windows;

/// <summary>
/// Windows DXVA2 implementation of monitor discovery and DDC/CI VCP access.
/// It also reports the desktop layout (<see cref="IMonitorLayoutProvider"/>) because the GDI
/// monitor enumeration that feeds DXVA2 already carries each display's desktop rectangle.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsMonitorBackend : IMonitorBackend, IMonitorLayoutProvider
{
    private const int InvalidDdcciCommandError = unchecked((int)0xC0262589);
    private const int I2cTransmissionError = unchecked((int)0xC0262582);
    private const int InvalidDdcciChecksumError = unchecked((int)0xC026258B);
    private readonly object _sync = new();
    private Dictionary<MonitorId, MonitorRoute> _routes = new();
    // 路由表版本：每次发现成功替换路由表时自增。读取开始时捕获，写回缓存前校验，
    // 因此跨越一次扫描的旧读取不会把扫描前的能力写回缓存（见 TryStoreCapabilityCache）。
    private long _routeEpoch;
    // 成功且非空的能力响应缓存：切换显示器时同一台显示器不必再走一次 ~1.2s 的 DDC/CI 能力查询。
    // 只在 _sync 内访问；发现流程成功替换路由表后整体清空（见 DiscoverMonitorsAsync）。
    private readonly Dictionary<MonitorId, MonitorCapabilities> _capabilityCache = new();
    private readonly ConcurrentDictionary<MonitorId, SemaphoreSlim> _monitorGates = new();

    public async ValueTask<IReadOnlyList<MonitorDescriptor>> DiscoverMonitorsAsync(CancellationToken cancellationToken = default)
    {
        EnsureWindows();
        cancellationToken.ThrowIfCancellationRequested();
        return await Task.Run<IReadOnlyList<MonitorDescriptor>>(() =>
        {
            var enumerated = EnumerateWithStableKeys(cancellationToken);
            try
            {
                var routes = new Dictionary<MonitorId, MonitorRoute>();
                var descriptors = new List<MonitorDescriptor>();
                foreach (var (item, stableKey, target) in enumerated)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var id = new MonitorId(stableKey);
                    routes[id] = new MonitorRoute(item.DisplayName, item.Index, item.Description);
                    descriptors.Add(new MonitorDescriptor(
                        id,
                        item.Description,
                        Manufacturer: target?.Manufacturer,
                        Model: target?.Model,
                        SerialNumber: MonitorStableKey.SelectSerial(target?.DescriptorSerial, target?.NumericSerial)?.Serial,
                        ConnectionDescription: item.DisplayName));
                }
                lock (_sync)
                {
                    _routes = routes;
                    // 路由替换、epoch 自增与缓存清空在同一个临界区内完成：并发的读取要么在替换前
                    // 写入（随后被清空），要么在替换后写入（epoch 不匹配而被拒绝），不会残留旧能力。
                    _routeEpoch++;
                    var clearedEntries = _capabilityCache.Count;
                    _capabilityCache.Clear();
                    Trace.TraceInformation($"ddcci.capabilities.cache.invalidated reason=discovery-replaced-routes clearedEntries={clearedEntries} routeCount={routes.Count} routeEpoch={_routeEpoch}");
                }
                return descriptors;
            }
            finally
            {
                foreach (var (item, _, _) in enumerated) item.Handle.Dispose();
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reports one placement per discovered monitor. The rectangle comes from the same GDI
    /// enumeration that feeds DXVA2, so a mirrored (clone) group shares one desktop area and the
    /// caller can collapse it to a single identify overlay.
    /// </summary>
    public async ValueTask<IReadOnlyList<MonitorPlacement>> GetPlacementsAsync(CancellationToken cancellationToken = default)
    {
        EnsureWindows();
        cancellationToken.ThrowIfCancellationRequested();
        return await Task.Run<IReadOnlyList<MonitorPlacement>>(() =>
        {
            var enumerated = EnumerateWithStableKeys(cancellationToken);
            try
            {
                var placements = new List<MonitorPlacement>(enumerated.Count);
                foreach (var (item, stableKey, _) in enumerated)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    placements.Add(new MonitorPlacement(
                        new MonitorId(stableKey),
                        item.DisplayName,
                        item.Index,
                        item.Left,
                        item.Top,
                        item.Width,
                        item.Height));
                }

                return placements;
            }
            finally
            {
                foreach (var (item, _, _) in enumerated) item.Handle.Dispose();
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Serves a previously read capability string from the in-memory cache when one exists, so a
    /// monitor switch does not pay for another native capability round-trip. Only successful,
    /// non-empty responses are cached; the cache is dropped when discovery replaces the route map.
    /// </summary>
    public ValueTask<MonitorCapabilities> GetCapabilitiesAsync(MonitorId monitorId, CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            if (_capabilityCache.TryGetValue(monitorId, out var cached))
            {
                Trace.TraceInformation($"ddcci.capabilities.cache.hit monitor={monitorId.Value} featureCount={cached.VcpFeatures.Count} responseLength={cached.RawCapabilities?.Length ?? 0}");
                return ValueTask.FromResult(cached);
            }
        }

        Trace.TraceInformation($"ddcci.capabilities.cache.miss monitor={monitorId.Value}");
        return ReadCapabilitiesFromHardwareAsync(monitorId, cancellationToken);
    }

    /// <summary>
    /// Writes a capability response into the cache only while the route epoch it was read under is
    /// still current. Discovery bumps the epoch and clears the cache inside one critical section, so a
    /// read that straddles a rescan is rejected instead of resurrecting pre-rescan capabilities.
    /// </summary>
    private bool TryStoreCapabilityCache(MonitorId id, long routeEpoch, MonitorCapabilities capabilities)
    {
        lock (_sync)
        {
            if (routeEpoch != _routeEpoch) return false;
            _capabilityCache[id] = capabilities;
            return true;
        }
    }

    private async ValueTask<MonitorCapabilities> ReadCapabilitiesFromHardwareAsync(MonitorId monitorId, CancellationToken cancellationToken) =>
        await WithMonitorAsync(monitorId, "capabilities", cancellationToken, (handle, routeEpoch, token) =>
        {
            var identity = $"monitor={monitorId.Value}";
            var readClock = Stopwatch.StartNew();
            var raw = ReadCapabilities(handle, identity, monitorId);
            var readMs = readClock.ElapsedMilliseconds;
            var parseClock = Stopwatch.StartNew();
            var features = ParseCapabilities(raw, identity);
            // readMs 只含 GetCapabilitiesStringLength 与 CapabilitiesRequestAndCapabilitiesReply（含重试与退避），
            // parseMs 只含字符串解析，elapsedMs 是回调总时长；三者相加即可定位 1.2s 落在哪一段。
            Trace.TraceInformation($"ddcci.capabilities.completed {identity} featureCount={features.Count} responseReceived={!string.IsNullOrWhiteSpace(raw)} readMs={readMs} parseMs={parseClock.ElapsedMilliseconds} elapsedMs={readClock.ElapsedMilliseconds}");
            var capabilities = new MonitorCapabilities(features, raw, Limitations: string.IsNullOrWhiteSpace(raw) ? ["The monitor did not return a DDC/CI capability string."] : null);
            if (string.IsNullOrWhiteSpace(raw))
            {
                // 空响应不缓存：它只代表“这次没读到”，缓存下来会让后续加载误判为不支持。
                Trace.TraceWarning($"ddcci.capabilities.cache.skip {identity} reason=empty-response");
            }
            else if (TryStoreCapabilityCache(monitorId, routeEpoch, capabilities))
            {
                Trace.TraceInformation($"ddcci.capabilities.cache.store {identity} featureCount={features.Count} responseLength={raw.Length} routeEpoch={routeEpoch}");
            }
            else
            {
                // 读取跨越了一次发现替换（MonitorId 可能不变）：这份能力属于旧路由，不写回缓存。
                Trace.TraceWarning($"ddcci.capabilities.cache.skip {identity} reason=route-replaced routeEpoch={routeEpoch}");
            }

            return ValueTask.FromResult(capabilities);
        });

    public ValueTask<VcpValue> ReadVcpAsync(MonitorId monitorId, byte code, CancellationToken cancellationToken = default) =>
        WithMonitorAsync(monitorId, "vcp.read", cancellationToken, (handle, _, cancellation) =>
        {
            var identity = $"monitor={monitorId.Value}";
            Trace.TraceInformation($"ddcci.vcp.read.started {identity} code=0x{code:X2}");
            // 直接测量原生 GetVCPFeatureAndVCPFeatureReply：约 60ms/次的耗时全部落在这里。
            var readClock = Stopwatch.StartNew();
            if (!Native.GetVCPFeatureAndVCPFeatureReply(handle, code, out var type, out var current, out var maximum))
            {
                var errorCode = Marshal.GetLastPInvokeError();
                Trace.TraceWarning($"ddcci.vcp.read.failed {identity} code=0x{code:X2} elapsedMs={readClock.ElapsedMilliseconds} win32Error={errorCode}");
                throw NativeError(BackendErrorKind.ReadFailure, $"Could not read VCP 0x{code:X2}.", monitorId, code, errorCode);
            }
            Trace.TraceInformation($"ddcci.vcp.read.completed {identity} code=0x{code:X2} elapsedMs={readClock.ElapsedMilliseconds} vcpType={type} current={current} maximum={maximum}");
            return ValueTask.FromResult(new VcpValue(code, current, maximum));
        });

    public ValueTask WriteVcpAsync(MonitorId monitorId, byte code, uint value, CancellationToken cancellationToken = default) =>
        WithMonitorAsync(monitorId, "vcp.write", cancellationToken, (handle, _, _) =>
        {
            var identity = $"monitor={monitorId.Value}";
            Trace.TraceInformation($"ddcci.vcp.write.started {identity} code=0x{code:X2} target={value}");
            var writeClock = Stopwatch.StartNew();
            if (!Native.SetVCPFeature(handle, code, value))
            {
                var errorCode = Marshal.GetLastPInvokeError();
                Trace.TraceWarning($"ddcci.vcp.write.failed {identity} code=0x{code:X2} target={value} elapsedMs={writeClock.ElapsedMilliseconds} win32Error={errorCode}");
                throw NativeError(BackendErrorKind.WriteFailure, $"Could not write VCP 0x{code:X2}.", monitorId, code, errorCode);
            }
            Trace.TraceInformation($"ddcci.vcp.write.completed {identity} code=0x{code:X2} target={value} elapsedMs={writeClock.ElapsedMilliseconds}");
            return ValueTask.CompletedTask;
        });

    /// <summary>
    /// Shared DDC/CI funnel: route lookup, per-monitor serialization gate, physical-monitor open and
    /// the native callback. Every stage is timed and the total is written in the finally block, so a
    /// throwing operation still reports where its time went. <paramref name="operation"/> labels the
    /// caller (capabilities / vcp.read / vcp.write) and the identity carries monitor + display.
    /// The callback also receives the route epoch captured with the route, so a caller that caches
    /// results can refuse to store anything read under a route that discovery has since replaced.
    /// </summary>
    private async ValueTask<T> WithMonitorAsync<T>(MonitorId id, string operation, CancellationToken token, Func<IntPtr, long, CancellationToken, ValueTask<T>> action)
    {
        var totalClock = Stopwatch.StartNew();
        EnsureWindows(); token.ThrowIfCancellationRequested();
        var routeClock = Stopwatch.StartNew();
        MonitorRoute route;
        long routeEpoch;
        lock (_sync)
        {
            if (!_routes.TryGetValue(id, out route!))
            {
                Trace.TraceWarning($"ddcci.route.lookup.failed monitor={id.Value} operation={operation} elapsedMs={routeClock.ElapsedMilliseconds} reason=stale-monitor-id");
                throw new BackendOperationException(BackendErrorKind.Disconnected, "Monitor ID is stale; rescan monitors.", id);
            }

            // 与路由查找同一临界区：epoch 一定属于这条路由，不会错配到替换后的路由表。
            routeEpoch = _routeEpoch;
        }

        var routeLookupMs = routeClock.ElapsedMilliseconds;
        var identity = $"monitor={id.Value} display={route.DisplayName} index={route.Index}";
        Trace.TraceInformation($"ddcci.route.lookup {identity} operation={operation} elapsedMs={routeLookupMs}");

        var gate = _monitorGates.GetOrAdd(id, static _ => new SemaphoreSlim(1, 1));
        var gateClock = Stopwatch.StartNew();
        try
        {
            await gate.WaitAsync(token).ConfigureAwait(false);
        }
        catch
        {
            // 等锁期间被取消/失败同样输出耗时，然后原样抛出。
            Trace.TraceWarning($"ddcci.gate.wait.failed {identity} operation={operation} elapsedMs={gateClock.ElapsedMilliseconds}");
            throw;
        }
        var gateWaitMs = gateClock.ElapsedMilliseconds;
        Trace.TraceInformation($"ddcci.gate.wait {identity} operation={operation} elapsedMs={gateWaitMs}");

        // 这两段在 Task.Run 内执行，但外层 finally 的总时长要能看到，所以在闭包外声明。
        var openMs = -1L;
        var callbackMs = -1L;
        try
        {
            return await Task.Run(async () =>
            {
                var openClock = Stopwatch.StartNew();
                SafePhysicalMonitorHandle safeHandle;
                try
                {
                    safeHandle = OpenMonitor(route, identity, operation, token);
                }
                finally
                {
                    // OpenMonitor 抛异常时该阶段同样跑过，耗时必须落盘，不能停在 -1。
                    openMs = openClock.ElapsedMilliseconds;
                }

                using (safeHandle)
                {
                    token.ThrowIfCancellationRequested();
                    var callbackClock = Stopwatch.StartNew();
                    try
                    {
                        return await action(safeHandle.DangerousGetHandle(), routeEpoch, token).ConfigureAwait(false);
                    }
                    finally
                    {
                        callbackMs = callbackClock.ElapsedMilliseconds;
                    }
                }
            }, token).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
            Trace.TraceInformation($"ddcci.backend.operation {identity} operation={operation} routeLookupMs={routeLookupMs} gateWaitMs={gateWaitMs} openMs={openMs} callbackMs={callbackMs} totalMs={totalClock.ElapsedMilliseconds}");
        }
    }

    private async ValueTask WithMonitorAsync(MonitorId id, string operation, CancellationToken token, Func<IntPtr, long, CancellationToken, ValueTask> action)
    {
        var totalClock = Stopwatch.StartNew();
        EnsureWindows(); token.ThrowIfCancellationRequested();
        var routeClock = Stopwatch.StartNew();
        MonitorRoute route;
        long routeEpoch;
        lock (_sync)
        {
            if (!_routes.TryGetValue(id, out route!))
            {
                Trace.TraceWarning($"ddcci.route.lookup.failed monitor={id.Value} operation={operation} elapsedMs={routeClock.ElapsedMilliseconds} reason=stale-monitor-id");
                throw new BackendOperationException(BackendErrorKind.Disconnected, "Monitor ID is stale; rescan monitors.", id);
            }

            routeEpoch = _routeEpoch;
        }

        var routeLookupMs = routeClock.ElapsedMilliseconds;
        var identity = $"monitor={id.Value} display={route.DisplayName} index={route.Index}";
        Trace.TraceInformation($"ddcci.route.lookup {identity} operation={operation} elapsedMs={routeLookupMs}");

        var gate = _monitorGates.GetOrAdd(id, static _ => new SemaphoreSlim(1, 1));
        var gateClock = Stopwatch.StartNew();
        try
        {
            await gate.WaitAsync(token).ConfigureAwait(false);
        }
        catch
        {
            // 等锁期间被取消/失败同样输出耗时，然后原样抛出。
            Trace.TraceWarning($"ddcci.gate.wait.failed {identity} operation={operation} elapsedMs={gateClock.ElapsedMilliseconds}");
            throw;
        }
        var gateWaitMs = gateClock.ElapsedMilliseconds;
        Trace.TraceInformation($"ddcci.gate.wait {identity} operation={operation} elapsedMs={gateWaitMs}");

        var openMs = -1L;
        var callbackMs = -1L;
        try
        {
            await Task.Run(async () =>
            {
                var openClock = Stopwatch.StartNew();
                SafePhysicalMonitorHandle safeHandle;
                try
                {
                    safeHandle = OpenMonitor(route, identity, operation, token);
                }
                finally
                {
                    // 与泛型重载一致：open 抛异常时也记录耗时，句柄释放与异常传播不变。
                    openMs = openClock.ElapsedMilliseconds;
                }

                using (safeHandle)
                {
                    token.ThrowIfCancellationRequested();
                    var callbackClock = Stopwatch.StartNew();
                    try
                    {
                        await action(safeHandle.DangerousGetHandle(), routeEpoch, token).ConfigureAwait(false);
                    }
                    finally
                    {
                        callbackMs = callbackClock.ElapsedMilliseconds;
                    }
                }
            }, token).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
            Trace.TraceInformation($"ddcci.backend.operation {identity} operation={operation} routeLookupMs={routeLookupMs} gateWaitMs={gateWaitMs} openMs={openMs} callbackMs={callbackMs} totalMs={totalClock.ElapsedMilliseconds}");
        }
    }

    /// <summary>
    /// Enumerates the physical monitors and opens the one matching the cached route. Both the
    /// enumeration and the overall open are timed; a missing handle or a throwing enumeration
    /// reports elapsed time before the exception propagates unchanged.
    /// </summary>
    private static SafePhysicalMonitorHandle OpenMonitor(MonitorRoute route, string identity, string operation, CancellationToken token)
    {
        var openClock = Stopwatch.StartNew();
        var enumerateClock = Stopwatch.StartNew();
        List<DiscoveredMonitor> discovered;
        try
        {
            discovered = EnumeratePhysicalMonitors(token);
        }
        catch (Exception exception)
        {
            // 枚举本身失败（例如 DDC/CI 不可用）也要有耗时，然后原样抛出。
            Trace.TraceWarning($"ddcci.monitor.enumerate.failed {identity} operation={operation} elapsedMs={enumerateClock.ElapsedMilliseconds} errorType={exception.GetType().Name} message={exception.Message}");
            throw;
        }
        var enumerateMs = enumerateClock.ElapsedMilliseconds;
        Trace.TraceInformation($"ddcci.monitor.enumerate {identity} operation={operation} count={discovered.Count} elapsedMs={enumerateMs}");
        SafePhysicalMonitorHandle? selected = null;
        try
        {
            foreach (var item in discovered)
            {
                if (selected is null && item.DisplayName == route.DisplayName &&
                    item.Index == route.Index && item.Description == route.Description)
                {
                    selected = item.Handle;
                }
                else
                {
                    item.Handle.Dispose();
                }
            }
        }
        catch (Exception exception)
        {
            foreach (var item in discovered)
                if (!ReferenceEquals(item.Handle, selected)) item.Handle.Dispose();
            selected?.Dispose();
            Trace.TraceWarning($"ddcci.monitor.open.failed {identity} operation={operation} enumerateMs={enumerateMs} elapsedMs={openClock.ElapsedMilliseconds} errorType={exception.GetType().Name} message={exception.Message}");
            throw;
        }

        if (selected is not null)
        {
            Trace.TraceInformation($"ddcci.monitor.open.completed {identity} operation={operation} enumerateMs={enumerateMs} elapsedMs={openClock.ElapsedMilliseconds}");
            return selected;
        }

        Trace.TraceWarning($"ddcci.monitor.open.failed {identity} operation={operation} enumerateMs={enumerateMs} elapsedMs={openClock.ElapsedMilliseconds} reason=physical-monitor-not-found");
        throw new BackendOperationException(BackendErrorKind.Disconnected, "The physical monitor is no longer available.");
    }

    private static List<DiscoveredMonitor> EnumeratePhysicalMonitors(CancellationToken token)
    {
        var result = new List<DiscoveredMonitor>();
        Exception? callbackException = null;
        Native.MonitorEnumProc callback = (hMonitor, _, _, _) =>
        {
            if (token.IsCancellationRequested) { callbackException = new OperationCanceledException(token); return false; }
            var info = new Native.MonitorInfoEx { Size = (uint)Marshal.SizeOf<Native.MonitorInfoEx>() };
            if (!Native.GetMonitorInfo(hMonitor, ref info)) return true;
            if (!Native.GetNumberOfPhysicalMonitors(hMonitor, out var count) || count == 0) return true;
            var monitors = new Native.PhysicalMonitor[count];
            if (!Native.GetPhysicalMonitors(hMonitor, count, monitors)) return true;
            var wrapped = monitors.Select(pm => new SafePhysicalMonitorHandle(pm.Handle)).ToArray();
            try
            {
                for (var i = 0; i < monitors.Length; i++)
                {
                    result.Add(new DiscoveredMonitor(
                        info.DeviceName,
                        i,
                        monitors[i].Description,
                        info.Monitor.Left,
                        info.Monitor.Top,
                        info.Monitor.Right - info.Monitor.Left,
                        info.Monitor.Bottom - info.Monitor.Top,
                        wrapped[i]));
                }
            }
            catch (Exception exception)
            {
                foreach (var handle in wrapped) handle.Dispose();
                callbackException = exception;
                return false;
            }
            return true;
        };
        try
        {
            var enumerated = Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero);
            if (callbackException is not null) throw callbackException;
            if (!enumerated)
                throw NativeError(BackendErrorKind.Unavailable, "Could not enumerate display monitors.");
            return result;
        }
        catch
        {
            foreach (var item in result) item.Handle.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Captures key-generation inputs for every active DisplayConfig target, one per physical
    /// target (cloned/mirrored targets included — each computes its own stable key). EDID is
    /// read for every target now, not only when the model is missing, because the serial
    /// tiers need it. Best-effort: any failure yields whatever was captured (possibly empty)
    /// and discovery continues on DXVA2 data alone.
    /// </summary>
    internal static IReadOnlyList<TargetKeyInputs> ReadActiveTargetInfos()
    {
        var result = new List<TargetKeyInputs>();
        try
        {
            foreach (var path in ReadActiveDisplayPaths())
            {
                if (!TryGetSourceDeviceName(path.Source, out var gdiDeviceName)) continue;
                if (!TryGetTargetDeviceName(path.Target, out var targetName)) continue;

                string? edidName = null, edidManufacturer = null, edidProduct = null, descriptorSerial = null;
                uint? numericSerial = null;
                if (TryReadMonitorEdid(targetName.DevicePath) is { } edid)
                {
                    if (MonitorEdid.TryReadMonitorName(edid, out var decodedName))
                        edidName = decodedName;
                    if (MonitorEdid.TryReadIdentity(edid, out var mfg, out var prod))
                    {
                        edidManufacturer = mfg;
                        edidProduct = prod;
                    }
                    if (MonitorEdid.TryReadDescriptorSerial(edid, out var serial))
                        descriptorSerial = serial;
                    if (MonitorEdid.TryReadNumericSerial(edid, out var numeric))
                        numericSerial = numeric;
                }

                var model = MonitorModelName.Resolve(targetName.FriendlyName) ??
                            (edidName is not null ? MonitorModelName.Resolve(edidName) : null);
                result.Add(new TargetKeyInputs(
                    gdiDeviceName,
                    targetName.FriendlyName,
                    edidName,
                    edidManufacturer ?? targetName.Manufacturer,
                    edidProduct ?? targetName.Product,
                    descriptorSerial,
                    numericSerial,
                    targetName.DevicePath,
                    targetName.AdapterLuidText,
                    targetName.TargetId,
                    targetName.ConnectorInstance,
                    model,
                    path.Source.Id,
                    $"{path.Source.AdapterId.LowPart:X8}:{path.Source.AdapterId.HighPart:X8}"));
                Trace.TraceInformation(
                    $"monitor.identity.resolved stableKeyPending display={gdiDeviceName} friendly={targetName.FriendlyName ?? "<none>"} model={model ?? "<none>"}");
            }
        }
        catch (Exception exception)
        {
            Trace.TraceWarning($"monitor.identity.unavailable error={exception.Message}");
        }

        return result;
    }

    /// <summary>
    /// Enumerates DXVA2 physical monitors and joins each one to a DisplayConfig target to
    /// obtain its stable key. Join order within a GDI group: exact name match first (DXVA2
    /// description vs friendly/EDID/model name), then adapter/target/connector order against
    /// the physical index order. A physical monitor with no target falls back to the legacy
    /// slot string for this session only (it has no DisplayConfig presence for HDR/mode
    /// operations anyway) and the registry simply does not contain it.
    /// </summary>
    private static List<(DiscoveredMonitor Monitor, string StableKey, TargetKeyInputs? Target)> EnumerateWithStableKeys(
        CancellationToken token)
    {
        var discovered = EnumeratePhysicalMonitors(token);
        try
        {
            var keyedTargets = WindowsMonitorInfoRegistry.ComputeKeys(ReadActiveTargetInfos());
            var byGdiName = keyedTargets
                .GroupBy(pair => pair.Inputs.GdiName, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.OrdinalIgnoreCase);
            var used = new HashSet<TargetKeyInputs>();
            var result = new List<(DiscoveredMonitor, string, TargetKeyInputs?)>();
            var entries = new List<MonitorInfoEntry>();

            foreach (var physical in discovered)
            {
                token.ThrowIfCancellationRequested();
                var candidates = byGdiName.TryGetValue(physical.DisplayName, out var group)
                    ? group.Where(pair => !used.Contains(pair.Inputs)).ToList()
                    : [];
                var match = candidates.FirstOrDefault(pair => NameMatches(pair.Inputs, physical.Description));
                if (match.Inputs is null)
                {
                    match = candidates
                        .OrderBy(pair => pair.Inputs.AdapterLuidText, StringComparer.Ordinal)
                        .ThenBy(pair => pair.Inputs.TargetId)
                        .ThenBy(pair => pair.Inputs.ConnectorInstance)
                        .FirstOrDefault();
                }
                if (match.Inputs is null)
                {
                    var legacySlotId = $"{physical.DisplayName}|{physical.Index}|{physical.Description}";
                    Trace.TraceWarning($"monitor.identity.unmatched display={physical.DisplayName} index={physical.Index} falling back to session slot id");
                    result.Add((physical, legacySlotId, null));
                    continue;
                }

                used.Add(match.Inputs);
                result.Add((physical, match.StableKey, match.Inputs));
                entries.Add(WindowsMonitorInfoRegistry.ToEntry(match.Inputs, match.StableKey, physical.Description, physical.Index));
                var serial = MonitorStableKey.SelectSerial(match.Inputs.DescriptorSerial, match.Inputs.NumericSerial);
                Trace.TraceInformation(
                    $"monitor.identity.resolved stableKey={match.StableKey} tier={(serial?.Tier is { } tier ? tier.ToString() : "none")} display={physical.DisplayName} index={physical.Index} join={(NameMatches(match.Inputs, physical.Description) ? "name" : "order")}");
            }

            WindowsMonitorInfoRegistry.ReplaceAll(entries);
            return result;
        }
        catch
        {
            foreach (var item in discovered) item.Handle.Dispose();
            throw;
        }
    }

    private static bool NameMatches(TargetKeyInputs target, string description)
    {
        var trimmed = description.Trim();
        if (trimmed.Length == 0) return false;
        return string.Equals(trimmed, target.FriendlyName?.Trim(), StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, target.EdidName?.Trim(), StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, target.Model?.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Reads the raw EDID blob of a monitor device instance. The value lives under
    /// <c>HKLM\SYSTEM\CurrentControlSet\Enum\DISPLAY\&lt;vendor&gt;\&lt;product&gt;\&lt;instance&gt;\Device Parameters\EDID</c>;
    /// any failure (no path, no key, no value, wrong type) returns null.
    /// </summary>
    private static byte[]? TryReadMonitorEdid(string? devicePath)
    {
        var registryPath = ToMonitorRegistryPath(devicePath);
        if (registryPath is null) return null;

        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var deviceKey = baseKey.OpenSubKey(registryPath, writable: false);
            using var parametersKey = deviceKey?.OpenSubKey("Device Parameters", writable: false);
            return parametersKey?.GetValue("EDID") as byte[] is { Length: >= MonitorEdid.BlockLength } edid
                ? edid
                : null;
        }
        catch (Exception exception)
        {
            // Security/IO failures are expected on locked-down machines; discovery continues.
            Trace.TraceWarning($"monitor.identity.edid.unavailable error={exception.Message}");
            return null;
        }
    }

    /// <summary>
    /// Turns a monitor device path (<c>\\?\DISPLAY#DEL4123#5&amp;...#...#{guid}</c>) into its
    /// registry key. The trailing interface GUID and the <c>\\?\</c> prefix are not part of the
    /// key, and <c>#</c> separates the key segments.
    /// </summary>
    private static string? ToMonitorRegistryPath(string? devicePath)
    {
        if (string.IsNullOrWhiteSpace(devicePath)) return null;

        const string devicePrefix = @"\\?\";
        if (!devicePath.StartsWith(devicePrefix, StringComparison.Ordinal)) return null;

        var instance = devicePath[devicePrefix.Length..];
        var interfaceSeparator = instance.IndexOf('{');
        if (interfaceSeparator >= 0) instance = instance[..interfaceSeparator];
        if (instance.Length == 0) return null;

        return @"SYSTEM\CurrentControlSet\Enum\" + instance.Replace('#', '\\');
    }

    /// <summary>
    /// Queries the active display paths (QDC_ONLY_ACTIVE_PATHS). Any failure returns an empty list
    /// so the caller falls back to the DXVA2 description instead of failing discovery.
    /// </summary>
    private static IReadOnlyList<ActiveDisplayPath> ReadActiveDisplayPaths()
    {
        const uint qdcOnlyActivePaths = 0x00000002;
        var result = Native.GetDisplayConfigBufferSizes(qdcOnlyActivePaths, out var pathCount, out var modeCount);
        if (result != 0)
        {
            Trace.TraceWarning($"monitor.identity.paths.unavailable result={result}");
            return [];
        }

        var paths = new Native.PathInfo[pathCount];
        var modes = new Native.ModeInfo[modeCount];
        result = Native.QueryDisplayConfig(qdcOnlyActivePaths, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero, 0);
        if (result != 0)
        {
            Trace.TraceWarning($"monitor.identity.paths.unavailable result={result}");
            return [];
        }

        var active = new List<ActiveDisplayPath>((int)pathCount);
        foreach (var path in paths.Take((int)pathCount))
            active.Add(new ActiveDisplayPath(path.Source, path.Target));
        return active;
    }

    private static bool TryGetSourceDeviceName(Native.PathSourceInfo source, out string gdiDeviceName)
    {
        var packet = new Native.SourceDeviceName
        {
            Header = Native.CreateHeader(Native.GetSourceNameType, Marshal.SizeOf<Native.SourceDeviceName>(), source.AdapterId, source.Id),
            ViewGdiDeviceName = string.Empty
        };
        if (Native.DisplayConfigGetDeviceInfo(ref packet) != 0)
        {
            gdiDeviceName = string.Empty;
            return false;
        }

        gdiDeviceName = packet.ViewGdiDeviceName;
        return !string.IsNullOrWhiteSpace(gdiDeviceName);
    }

    private static bool TryGetTargetDeviceName(Native.PathTargetInfo target, out TargetDeviceName targetName)
    {
        var packet = new Native.TargetDeviceName
        {
            Header = Native.CreateHeader(Native.GetTargetNameType, Marshal.SizeOf<Native.TargetDeviceName>(), target.AdapterId, target.Id),
            MonitorFriendlyDeviceName = string.Empty,
            MonitorDevicePath = string.Empty
        };
        if (Native.DisplayConfigGetDeviceInfo(ref packet) != 0)
        {
            targetName = new TargetDeviceName(null, null, null, null, 0, string.Empty, target.Id);
            return false;
        }

        ParseMonitorDevicePath(packet.MonitorDevicePath, out var manufacturer, out var product);
        // The friendly name is kept raw: it is frequently the "Generic PnP Monitor" placeholder,
        // which model resolution rejects before it can reach the UI.
        var friendlyName = string.IsNullOrWhiteSpace(packet.MonitorFriendlyDeviceName)
            ? null
            : packet.MonitorFriendlyDeviceName.Trim();
        var adapterLuidText = $"{packet.Header.AdapterId.LowPart:X8}:{packet.Header.AdapterId.HighPart:X8}";
        targetName = new TargetDeviceName(
            manufacturer, friendlyName, product, packet.MonitorDevicePath,
            packet.ConnectorInstance, adapterLuidText, target.Id);
        return true;
    }

    /// <summary>
    /// A monitor device path looks like <c>\\?\DISPLAY#XMI3006#5&amp;...#...#{...}</c>: the second
    /// segment is a single token that packs the 3-letter EDID manufacturer code and the 4-digit
    /// product code (the same <c>MONITOR\&lt;mfg&gt;&lt;product&gt;</c> token the device instance
    /// uses), so it is split in half rather than read as two separate segments.
    /// </summary>
    private static void ParseMonitorDevicePath(string? devicePath, out string? manufacturer, out string? product)
    {
        manufacturer = null;
        product = null;
        if (string.IsNullOrWhiteSpace(devicePath)) return;

        var segments = devicePath.Split('#');
        if (segments.Length < 2) return;

        var token = segments[1].Trim();
        if (token.Length != 7) return;

        var vendor = token[..3];
        var productCode = token[3..];
        for (var index = 0; index < vendor.Length; index++)
            if (!char.IsAsciiLetter(vendor[index])) return;
        for (var index = 0; index < productCode.Length; index++)
            if (!Uri.IsHexDigit(productCode[index])) return;

        manufacturer = vendor;
        product = productCode;
    }

    /// <summary>Reads the capability string once; the app retry decorator handles known transient errors.</summary>
    private static string ReadCapabilities(IntPtr handle, string identity, MonitorId monitorId)
    {
        var lengthClock = Stopwatch.StartNew();
        if (!Native.GetCapabilitiesStringLength(handle, out var length))
        {
            var error = Marshal.GetLastPInvokeError();
            Trace.TraceWarning($"ddcci.capabilities.length.failed {identity} elapsedMs={lengthClock.ElapsedMilliseconds} win32Error={error}");
            if (IsRetryableDdcReadError(error))
                throw NativeError(BackendErrorKind.ReadFailure, "Could not read the DDC/CI capability string length.", monitorId, nativeErrorCode: error);
            return string.Empty;
        }

        if (length == 0 || length > 65536)
        {
            Trace.TraceWarning($"ddcci.capabilities.length.invalid {identity} length={length} elapsedMs={lengthClock.ElapsedMilliseconds}");
            return string.Empty;
        }

        // 成功路径也要有耗时：用户日志里 ~1.2s 可能落在这次长度查询而不是请求/应答上。
        Trace.TraceInformation($"ddcci.capabilities.length.completed {identity} length={length} elapsedMs={lengthClock.ElapsedMilliseconds}");
        var buffer = new StringBuilder((int)length + 1);
        var requestClock = Stopwatch.StartNew();
        if (Native.CapabilitiesRequestAndCapabilitiesReply(handle, buffer, length))
        {
            var response = buffer.ToString();
            Trace.TraceInformation($"ddcci.capabilities.response.completed {identity} length={length} elapsedMs={requestClock.ElapsedMilliseconds} responseLength={response.Length} hasVcpSection={Regex.IsMatch(response, @"vcp\s*\(", RegexOptions.IgnoreCase)}");
            return response;
        }

        var requestError = Marshal.GetLastPInvokeError();
        Trace.TraceWarning($"ddcci.capabilities.response.failed {identity} length={length} elapsedMs={requestClock.ElapsedMilliseconds} win32Error={requestError}");
        if (IsRetryableDdcReadError(requestError))
            throw NativeError(BackendErrorKind.ReadFailure, "Could not read the DDC/CI capability string.", monitorId, nativeErrorCode: requestError);
        return string.Empty;
    }

    private static bool IsRetryableDdcReadError(int errorCode) =>
        errorCode is I2cTransmissionError or InvalidDdcciChecksumError;

    private static IReadOnlyList<VcpFeature> ParseCapabilities(string capabilities, string identity)
    {
        var parseClock = Stopwatch.StartNew();
        var start = Regex.Match(capabilities, @"vcp\s*\(", RegexOptions.IgnoreCase);
        if (!start.Success)
        {
            Trace.TraceWarning($"ddcci.capabilities.parse.failed {identity} reason=vcp-section-not-found elapsedMs={parseClock.ElapsedMilliseconds} responseLength={capabilities.Length}");
            return [];
        }
        var open = capabilities.IndexOf('(', start.Index);
        var depth = 1; var end = open + 1;
        for (; end < capabilities.Length && depth > 0; end++)
        {
            if (capabilities[end] == '(') depth++;
            else if (capabilities[end] == ')') depth--;
        }
        if (depth != 0)
        {
            Trace.TraceWarning($"ddcci.capabilities.parse.failed {identity} reason=unbalanced-vcp-section elapsedMs={parseClock.ElapsedMilliseconds}");
            return [];
        }
        var body = capabilities[(open + 1)..(end - 1)];
        var features = new List<VcpFeature>();
        var pos = 0;
        while (pos < body.Length)
        {
            while (pos < body.Length && !Uri.IsHexDigit(body[pos])) pos++;
            var codeStart = pos;
            while (pos < body.Length && Uri.IsHexDigit(body[pos])) pos++;
            if (pos - codeStart != 2) { if (pos == codeStart) pos++; continue; }
            var code = Convert.ToByte(body.Substring(codeStart, 2), 16);
            var values = new Dictionary<uint, string>();
            if (pos < body.Length && body[pos] == '(')
            {
                var enumStart = ++pos; var enumDepth = 1;
                while (pos < body.Length && enumDepth > 0) { if (body[pos] == '(') enumDepth++; else if (body[pos] == ')') enumDepth--; pos++; }
                if (enumDepth == 0)
                {
                    foreach (Match match in Regex.Matches(body[enumStart..(pos - 1)], @"(?<![0-9A-F])([0-9A-F]{2})(?![0-9A-F])", RegexOptions.IgnoreCase))
                    { var value = Convert.ToUInt32(match.Groups[1].Value, 16); values[value] = $"0x{value:X2}"; }
                }
            }
            features.Add(new VcpFeature(code, FeatureNames.GetValueOrDefault(code), values.Count == 0 ? VcpFeatureKind.Continuous : VcpFeatureKind.NonContinuous,
                EnumeratedValues: values.Count == 0 ? null : values, Discovery: VcpCapabilityDiscovery.Advertised, Availability: CapabilityAvailability.Unknown));
        }
        Trace.TraceInformation($"ddcci.capabilities.parse.completed {identity} featureCount={features.Count} elapsedMs={parseClock.ElapsedMilliseconds}");
        return features;
    }

    private static readonly IReadOnlyDictionary<byte, string> FeatureNames = new Dictionary<byte, string>
    {
        [0x10] = "Brightness", [0x12] = "Contrast", [0x14] = "Color preset", [0x16] = "Red gain",
        [0x18] = "Green gain", [0x1A] = "Blue gain", [0x60] = "Input source", [0x62] = "Speaker volume",
        [0xAA] = "Screen orientation", [0xAC] = "Sharpness", [0xD6] = "Power mode", [0xDF] = "VCP version"
    };

    private static void EnsureWindows()
    {
        if (!OperatingSystem.IsWindows()) throw new BackendOperationException(BackendErrorKind.Unsupported, "The DXVA2 monitor backend is available only on Windows.");
    }

    private static BackendOperationException NativeError(BackendErrorKind kind, string message, MonitorId? id = null, byte? code = null, int? nativeErrorCode = null)
    {
        var errorCode = nativeErrorCode ?? Marshal.GetLastPInvokeError();
        return new BackendOperationException(kind, message, id, code, errorCode.ToString(),
            isTransient: errorCode == InvalidDdcciCommandError,
            innerException: new Win32Exception(errorCode));
    }

    private sealed record MonitorRoute(string DisplayName, int Index, string Description);

    /// <summary>A physical monitor plus the GDI desktop rectangle it is displayed in.</summary>
    private sealed record DiscoveredMonitor(
        string DisplayName,
        int Index,
        string Description,
        int Left,
        int Top,
        int Width,
        int Height,
        SafePhysicalMonitorHandle Handle);

    private sealed record ActiveDisplayPath(Native.PathSourceInfo Source, Native.PathTargetInfo Target);

    /// <summary>Friendly name, product code and device instance path of one display target.</summary>
    private sealed record TargetDeviceName(
        string? Manufacturer,
        string? FriendlyName,
        string? Product,
        string? DevicePath,
        uint ConnectorInstance,
        string AdapterLuidText,
        uint TargetId);


    private sealed class SafePhysicalMonitorHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafePhysicalMonitorHandle(IntPtr handle) : base(true) => SetHandle(handle);
        protected override bool ReleaseHandle() => Native.DestroyPhysicalMonitor(handle);
    }

    private static class Native
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] internal struct MonitorInfoEx
        {
            public uint Size; public RECT Monitor; public RECT Work; public uint Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        }
        [StructLayout(LayoutKind.Sequential)] internal struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] internal struct PhysicalMonitor
        {
            public IntPtr Handle;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        }
        [return: MarshalAs(UnmanagedType.Bool)]
        internal delegate bool MonitorEnumProc(IntPtr monitor, IntPtr hdc, IntPtr rect, IntPtr data);

        [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc callback, IntPtr data);
        [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfoEx info);
        [DllImport("dxva2.dll", EntryPoint = "GetNumberOfPhysicalMonitorsFromHMONITOR", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetNumberOfPhysicalMonitors(IntPtr monitor, out uint count);
        [DllImport("dxva2.dll", EntryPoint = "GetPhysicalMonitorsFromHMONITOR", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetPhysicalMonitors(IntPtr monitor, uint count, [Out] PhysicalMonitor[] physicalMonitors);
        [DllImport("dxva2.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool DestroyPhysicalMonitor(IntPtr monitor);
        [DllImport("dxva2.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetCapabilitiesStringLength(IntPtr monitor, out uint length);
        [DllImport("dxva2.dll", EntryPoint = "CapabilitiesRequestAndCapabilitiesReply", CharSet = CharSet.Ansi, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CapabilitiesRequestAndCapabilitiesReply(IntPtr monitor, StringBuilder capabilities, uint length);
        [DllImport("dxva2.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetVCPFeatureAndVCPFeatureReply(IntPtr monitor, byte code, out uint type, out uint current, out uint maximum);
        [DllImport("dxva2.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetVCPFeature(IntPtr monitor, byte code, uint value);

        // Active display paths, used only to name the monitors the DXVA2 enumeration found.
        internal const int GetSourceNameType = 1;
        internal const int GetTargetNameType = 2;

        [StructLayout(LayoutKind.Sequential)]
        internal struct Luid { public uint LowPart; public int HighPart; }

        [StructLayout(LayoutKind.Sequential)]
        internal struct DeviceInfoHeader { public int Type; public uint Size; public Luid AdapterId; public uint Id; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct SourceDeviceName
        {
            public DeviceInfoHeader Header;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string ViewGdiDeviceName;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct TargetDeviceName
        {
            public DeviceInfoHeader Header;
            public uint Flags;
            public uint OutputTechnology;
            public ushort EdidManufacturerId;
            public ushort EdidProductCodeId;
            public uint ConnectorInstance;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string MonitorFriendlyDeviceName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string MonitorDevicePath;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct PathSourceInfo { public Luid AdapterId; public uint Id; public uint ModeInfoIndex; public uint StatusFlags; }

        [StructLayout(LayoutKind.Sequential)]
        internal struct Rational { public uint Numerator; public uint Denominator; }

        [StructLayout(LayoutKind.Sequential)]
        internal struct PathTargetInfo
        {
            public Luid AdapterId; public uint Id; public uint ModeInfoIndex;
            public uint OutputTechnology; public uint Rotation; public uint Scaling;
            public Rational RefreshRate; public uint ScanLineOrdering;
            [MarshalAs(UnmanagedType.Bool)] public bool TargetAvailable;
            public uint StatusFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct PathInfo { public PathSourceInfo Source; public PathTargetInfo Target; public uint Flags; }

        // DISPLAYCONFIG_MODE_INFO is 64 bytes: the 16-byte header (infoType, id, LUID) plus the
        // 48-byte target-mode union. QueryDisplayConfig writes one native-sized element for every
        // entry GetDisplayConfigBufferSizes reported, so this stride has to match the native one
        // exactly; the payload is never read here, the struct only fixes the element size.
        [StructLayout(LayoutKind.Sequential, Size = 64)]
        internal struct ModeInfo { private long _reserved; }

        internal static DeviceInfoHeader CreateHeader(int type, int size, Luid adapterId, uint id) =>
            new() { Type = type, Size = checked((uint)size), AdapterId = adapterId, Id = id };

        [DllImport("user32.dll", ExactSpelling = true)]
        internal static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

        [DllImport("user32.dll", ExactSpelling = true)]
        internal static extern int QueryDisplayConfig(uint flags, ref uint numPathArrayElements, [Out] PathInfo[] pathArray, ref uint numModeInfoArrayElements, [Out] ModeInfo[] modeInfoArray, IntPtr currentTopologyId, uint reserved);

        [DllImport("user32.dll", ExactSpelling = true)]
        internal static extern int DisplayConfigGetDeviceInfo(ref SourceDeviceName requestPacket);

        [DllImport("user32.dll", ExactSpelling = true)]
        internal static extern int DisplayConfigGetDeviceInfo(ref TargetDeviceName requestPacket);
    }
}
