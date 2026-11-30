using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using MonitorControl.Core.Abstractions;
using MonitorControl.Core.Models;

namespace MonitorControl.Platform.Windows;

/// <summary>Retries only known transient Windows DDC/CI read errors once.</summary>
public sealed class WindowsRetryingMonitorBackend : IMonitorBackend
{
    private const uint I2cTransmissionError = 0xC0262582;
    private const uint InvalidDdcciChecksumError = 0xC026258B;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(250);

    private readonly IMonitorBackend _inner;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    public WindowsRetryingMonitorBackend(
        IMonitorBackend inner,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _delay = delay ?? Task.Delay;
    }

    public ValueTask<IReadOnlyList<MonitorDescriptor>> DiscoverMonitorsAsync(CancellationToken cancellationToken = default) =>
        _inner.DiscoverMonitorsAsync(cancellationToken);

    public ValueTask WriteVcpAsync(MonitorId monitorId, byte code, uint value, CancellationToken cancellationToken = default) =>
        _inner.WriteVcpAsync(monitorId, code, value, cancellationToken);

    public ValueTask<MonitorCapabilities> GetCapabilitiesAsync(MonitorId monitorId, CancellationToken cancellationToken = default) =>
        ReadWithRetryAsync(
            monitorId,
            "capabilities",
            null,
            token => _inner.GetCapabilitiesAsync(monitorId, token),
            cancellationToken);

    public ValueTask<VcpValue> ReadVcpAsync(MonitorId monitorId, byte code, CancellationToken cancellationToken = default) =>
        ReadWithRetryAsync(
            monitorId,
            "vcp.read",
            code,
            token => _inner.ReadVcpAsync(monitorId, code, token),
            cancellationToken);

    private async ValueTask<T> ReadWithRetryAsync<T>(
        MonitorId monitorId,
        string operation,
        byte? code,
        Func<CancellationToken, ValueTask<T>> read,
        CancellationToken cancellationToken)
    {
        try
        {
            return await read(cancellationToken).ConfigureAwait(false);
        }
        catch (BackendOperationException exception) when (IsRetryable(exception))
        {
            Trace.TraceWarning(
                $"ddcci.read.retry monitor={monitorId.Value} operation={operation} code={FormatCode(code)} platformCode={exception.PlatformCode} attempt=1 delayMs={(int)RetryDelay.TotalMilliseconds}");
            await _delay(RetryDelay, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            var result = await read(cancellationToken).ConfigureAwait(false);
            Trace.TraceInformation(
                $"ddcci.read.retry_succeeded monitor={monitorId.Value} operation={operation} code={FormatCode(code)} attempt=2");
            return result;
        }
        catch (BackendOperationException exception) when (IsRetryable(exception))
        {
            Trace.TraceWarning(
                $"ddcci.read.retry_exhausted monitor={monitorId.Value} operation={operation} code={FormatCode(code)} platformCode={exception.PlatformCode} attempts=2");
            throw;
        }
    }

    private static string FormatCode(byte? code) => code is { } vcpCode ? $"0x{vcpCode:X2}" : "none";

    private static bool IsRetryable(BackendOperationException exception) =>
        exception.Kind == BackendErrorKind.ReadFailure && TryParsePlatformCode(exception.PlatformCode, out var code) &&
        code is I2cTransmissionError or InvalidDdcciChecksumError;

    private static bool TryParsePlatformCode(string? platformCode, out uint code)
    {
        code = 0;
        if (string.IsNullOrWhiteSpace(platformCode)) return false;
        if (platformCode.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return uint.TryParse(platformCode.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out code);
        }

        if (!int.TryParse(platformCode, NumberStyles.Integer, CultureInfo.InvariantCulture, out var signedCode)) return false;
        code = unchecked((uint)signedCode);
        return true;
    }
}
