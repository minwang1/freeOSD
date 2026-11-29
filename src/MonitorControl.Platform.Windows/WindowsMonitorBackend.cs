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
    private readonly object _sync = new();
    private Dictionary<MonitorId, MonitorRoute> _routes = new();
    private readonly ConcurrentDictionary<MonitorId, SemaphoreSlim> _monitorGates = new();

    public async ValueTask<IReadOnlyList<MonitorDescriptor>> DiscoverMonitorsAsync(CancellationToken cancellationToken = default)
    {
        EnsureWindows();
        cancellationToken.ThrowIfCancellationRequested();
        return await Task.Run<IReadOnlyList<MonitorDescriptor>>(() =>
        {
            var discovered = EnumeratePhysicalMonitors(cancellationToken);
            try
            {
                // Identity metadata is a best-effort enrichment: a failed or ambiguous
                // DisplayConfig query must never fail monitor discovery.
                var identities = TryReadDisplayIdentities();
                var routes = new Dictionary<MonitorId, MonitorRoute>();
                var descriptors = new List<MonitorDescriptor>();
                foreach (var item in discovered)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var id = new MonitorId($"{item.DisplayName}|{item.Index}|{item.Description}");
                    routes[id] = new MonitorRoute(item.DisplayName, item.Index, item.Description);
                    DisplayIdentity? identity = identities.TryGetValue(item.DisplayName, out var found) ? found : null;
                    descriptors.Add(new MonitorDescriptor(
                        id,
                        item.Description,
                        Manufacturer: identity?.Manufacturer,
                        Model: identity?.Model,
                        ConnectionDescription: item.DisplayName));
                }
                lock (_sync) _routes = routes;
                return descriptors;
            }
            finally
            {
                foreach (var item in discovered) item.Handle.Dispose();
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
            var discovered = EnumeratePhysicalMonitors(cancellationToken);
            try
            {
                var placements = new List<MonitorPlacement>(discovered.Count);
                foreach (var item in discovered)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    placements.Add(new MonitorPlacement(
                        new MonitorId($"{item.DisplayName}|{item.Index}|{item.Description}"),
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
                foreach (var item in discovered) item.Handle.Dispose();
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<MonitorCapabilities> GetCapabilitiesAsync(MonitorId monitorId, CancellationToken cancellationToken = default) =>
        WithMonitorAsync(monitorId, cancellationToken, (handle, token) =>
        {
            var raw = ReadCapabilities(handle);
            var features = ParseCapabilities(raw);
            Trace.TraceInformation($"ddcci.capabilities.completed featureCount={features.Count} responseReceived={!string.IsNullOrWhiteSpace(raw)}");
            return ValueTask.FromResult(new MonitorCapabilities(features, raw, Limitations: string.IsNullOrWhiteSpace(raw) ? ["The monitor did not return a DDC/CI capability string."] : null));
        });

    public ValueTask<VcpValue> ReadVcpAsync(MonitorId monitorId, byte code, CancellationToken cancellationToken = default) =>
        WithMonitorAsync(monitorId, cancellationToken, (handle, cancellation) =>
        {
            Trace.TraceInformation($"ddcci.vcp.read.started code=0x{code:X2}");
            if (!Native.GetVCPFeatureAndVCPFeatureReply(handle, code, out var type, out var current, out var maximum))
            {
                var errorCode = Marshal.GetLastPInvokeError();
                Trace.TraceWarning($"ddcci.vcp.read.failed code=0x{code:X2} win32Error={errorCode}");
                throw NativeError(BackendErrorKind.ReadFailure, $"Could not read VCP 0x{code:X2}.", monitorId, code, errorCode);
            }
            Trace.TraceInformation($"ddcci.vcp.read.completed code=0x{code:X2} vcpType={type} current={current} maximum={maximum}");
            return ValueTask.FromResult(new VcpValue(code, current, maximum));
        });

    public ValueTask WriteVcpAsync(MonitorId monitorId, byte code, uint value, CancellationToken cancellationToken = default) =>
        WithMonitorAsync(monitorId, cancellationToken, (handle, _) =>
        {
            Trace.TraceInformation($"ddcci.vcp.write.started code=0x{code:X2} target={value}");
            if (!Native.SetVCPFeature(handle, code, value))
            {
                var errorCode = Marshal.GetLastPInvokeError();
                Trace.TraceWarning($"ddcci.vcp.write.failed code=0x{code:X2} target={value} win32Error={errorCode}");
                throw NativeError(BackendErrorKind.WriteFailure, $"Could not write VCP 0x{code:X2}.", monitorId, code, errorCode);
            }
            Trace.TraceInformation($"ddcci.vcp.write.completed code=0x{code:X2} target={value}");
            return ValueTask.CompletedTask;
        });

    private async ValueTask<T> WithMonitorAsync<T>(MonitorId id, CancellationToken token, Func<IntPtr, CancellationToken, ValueTask<T>> action)
    {
        EnsureWindows(); token.ThrowIfCancellationRequested();
        MonitorRoute route;
        lock (_sync)
            if (!_routes.TryGetValue(id, out route!))
                throw new BackendOperationException(BackendErrorKind.Disconnected, "Monitor ID is stale; rescan monitors.", id);

        var gate = _monitorGates.GetOrAdd(id, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(async () =>
            {
                using var safeHandle = OpenMonitor(route, token);
                token.ThrowIfCancellationRequested();
                return await action(safeHandle.DangerousGetHandle(), token).ConfigureAwait(false);
            }, token).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async ValueTask WithMonitorAsync(MonitorId id, CancellationToken token, Func<IntPtr, CancellationToken, ValueTask> action)
    {
        EnsureWindows(); token.ThrowIfCancellationRequested();
        MonitorRoute route;
        lock (_sync)
            if (!_routes.TryGetValue(id, out route!))
                throw new BackendOperationException(BackendErrorKind.Disconnected, "Monitor ID is stale; rescan monitors.", id);

        var gate = _monitorGates.GetOrAdd(id, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await Task.Run(async () =>
            {
                using var safeHandle = OpenMonitor(route, token);
                token.ThrowIfCancellationRequested();
                await action(safeHandle.DangerousGetHandle(), token).ConfigureAwait(false);
            }, token).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private static SafePhysicalMonitorHandle OpenMonitor(MonitorRoute route, CancellationToken token)
    {
        var discovered = EnumeratePhysicalMonitors(token);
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
        catch
        {
            foreach (var item in discovered)
                if (!ReferenceEquals(item.Handle, selected)) item.Handle.Dispose();
            selected?.Dispose();
            throw;
        }

        if (selected is not null) return selected;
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
    /// Reads monitorFriendlyDeviceName plus the manufacturer/product codes from the active
    /// DisplayConfig paths, keyed by GDI display name. A source that maps to zero or several
    /// targets (a mirrored/clone group) is left out on purpose: in that layout the DXVA2
    /// description is the only unambiguous name, so the descriptor keeps it as its name.
    /// When the friendly name is missing or a generic placeholder, the monitor's EDID is read
    /// from the device instance to recover the real model name.
    /// </summary>
    private static IReadOnlyDictionary<string, DisplayIdentity> TryReadDisplayIdentities()
    {
        var identities = new Dictionary<string, DisplayIdentity>(StringComparer.OrdinalIgnoreCase);
        var ambiguous = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var path in ReadActiveDisplayPaths())
            {
                if (!TryGetSourceDeviceName(path.Source, out var gdiDeviceName)) continue;
                if (ambiguous.Contains(gdiDeviceName)) continue;
                if (!TryGetTargetDeviceName(path.Target, out var targetName)) continue;
                if (identities.ContainsKey(gdiDeviceName))
                {
                    // Several targets share this GDI source: no single identity can be attributed.
                    identities.Remove(gdiDeviceName);
                    ambiguous.Add(gdiDeviceName);
                    continue;
                }

                var identity = ResolveIdentity(targetName);
                identities[gdiDeviceName] = identity;
                Trace.TraceInformation(
                    $"monitor.identity.resolved display={gdiDeviceName} friendly={targetName.FriendlyName ?? "<none>"} model={identity.Model ?? "<none>"} modelSource={(MonitorModelName.Resolve(targetName.FriendlyName) is not null ? "display-config" : identity.Model is not null ? "edid" : "none")}");
            }
        }
        catch (Exception exception)
        {
            Trace.TraceWarning($"monitor.identity.unavailable error={exception.Message}");
            return new Dictionary<string, DisplayIdentity>(StringComparer.OrdinalIgnoreCase);
        }

        return identities;
    }

    /// <summary>
    /// Prefers the Windows friendly name and falls back to the EDID monitor-name descriptor when
    /// the friendly name is empty or a placeholder such as "Generic PnP Monitor". EDID access is
    /// best-effort: a registry failure leaves the identity without a model, never a failed scan.
    /// </summary>
    private static DisplayIdentity ResolveIdentity(TargetDeviceName target)
    {
        var model = MonitorModelName.Resolve(target.FriendlyName);
        var manufacturer = target.Manufacturer;
        var product = target.Product;

        if (model is null || manufacturer is null || product is null)
        {
            if (TryReadMonitorEdid(target.DevicePath) is { } edid)
            {
                if (model is null && MonitorEdid.TryReadMonitorName(edid, out var edidName))
                {
                    model = MonitorModelName.Resolve(edidName);
                    if (model is not null)
                        Trace.TraceInformation($"monitor.identity.edid.name model={model}");
                }

                if (MonitorEdid.TryReadIdentity(edid, out var edidManufacturer, out var edidProduct))
                {
                    manufacturer ??= edidManufacturer;
                    product ??= edidProduct;
                }
            }
        }

        return new DisplayIdentity(manufacturer, model);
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
            targetName = new TargetDeviceName(null, null, null, null);
            return false;
        }

        ParseMonitorDevicePath(packet.MonitorDevicePath, out var manufacturer, out var product);
        // The friendly name is kept raw: it is frequently the "Generic PnP Monitor" placeholder,
        // which ResolveIdentity rejects before it can reach the UI.
        var friendlyName = string.IsNullOrWhiteSpace(packet.MonitorFriendlyDeviceName)
            ? null
            : packet.MonitorFriendlyDeviceName.Trim();
        targetName = new TargetDeviceName(manufacturer, friendlyName, product, packet.MonitorDevicePath);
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

    private static string ReadCapabilities(IntPtr handle)
    {
        const int maxAttempts = 2;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            if (!Native.GetCapabilitiesStringLength(handle, out var length))
            {
                var error = Marshal.GetLastPInvokeError();
                Trace.TraceWarning($"ddcci.capabilities.length.failed attempt={attempt} win32Error={error}");
            }
            else if (length == 0 || length > 65536)
            {
                Trace.TraceWarning($"ddcci.capabilities.length.invalid attempt={attempt} length={length}");
            }
            else
            {
                var buffer = new StringBuilder((int)length + 1);
                if (Native.CapabilitiesRequestAndCapabilitiesReply(handle, buffer, length))
                {
                    var response = buffer.ToString();
                    Trace.TraceInformation($"ddcci.capabilities.response.completed attempt={attempt} length={length} responseLength={response.Length} hasVcpSection={Regex.IsMatch(response, @"vcp\s*\(", RegexOptions.IgnoreCase)}");
                    return response;
                }

                var error = Marshal.GetLastPInvokeError();
                Trace.TraceWarning($"ddcci.capabilities.response.failed attempt={attempt} length={length} win32Error={error}");
            }

            if (attempt < maxAttempts) Thread.Sleep(150);
        }

        return string.Empty;
    }

    private static IReadOnlyList<VcpFeature> ParseCapabilities(string capabilities)
    {
        var start = Regex.Match(capabilities, @"vcp\s*\(", RegexOptions.IgnoreCase);
        if (!start.Success)
        {
            Trace.TraceWarning($"ddcci.capabilities.parse.failed reason=vcp-section-not-found responseLength={capabilities.Length}");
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
            Trace.TraceWarning("ddcci.capabilities.parse.failed reason=unbalanced-vcp-section");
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
        Trace.TraceInformation($"ddcci.capabilities.parse.completed featureCount={features.Count}");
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
    private sealed record TargetDeviceName(string? Manufacturer, string? FriendlyName, string? Product, string? DevicePath);

    private sealed record DisplayIdentity(string? Manufacturer, string? Model);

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
