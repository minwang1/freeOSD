using MonitorControl.App.Services;
using MonitorControl.Core.Abstractions;
using MonitorControl.Core.Models;
using MonitorControl.Core.Services;
using MonitorControl.Platform.Windows;

namespace MonitorControl.Core.Tests;

/// <summary>Hardware-independent checks for transient DDC retry and partial VCP read handling.</summary>
internal static class RetryingMonitorBackendTests
{
    private static readonly MonitorId Monitor = new("fake-monitor");

    public static async Task TransientVcpFailureRetriesOnceThenSucceedsAsync()
    {
        var backend = new FakeBackend { VcpFailuresRemaining = 1, FailureCode = unchecked((int)0xC0262582) };
        var delays = new List<TimeSpan>();
        var retrying = new WindowsRetryingMonitorBackend(backend, (delay, _) =>
        {
            delays.Add(delay);
            return Task.CompletedTask;
        });

        var value = await retrying.ReadVcpAsync(Monitor, 0x10);

        Check.Equal(2, backend.VcpReadAttempts);
        Check.Equal(1, delays.Count);
        Check.Equal(TimeSpan.FromMilliseconds(250), delays[0]);
        Check.Equal(42u, value.Current);
    }

    public static async Task NonRetryableVcpFailureIsNotRetriedAsync()
    {
        var backend = new FakeBackend { VcpFailuresRemaining = 3, FailureCode = unchecked((int)0xC0262589) };
        var delayCount = 0;
        var retrying = new WindowsRetryingMonitorBackend(backend, (_, _) =>
        {
            delayCount++;
            return Task.CompletedTask;
        });

        await Check.ThrowsAsync<BackendOperationException>(async () => await retrying.ReadVcpAsync(Monitor, 0x10));

        Check.Equal(1, backend.VcpReadAttempts);
        Check.Equal(0, delayCount);
    }

    public static async Task TransientCapabilityFailureRetriesOnceAsync()
    {
        var backend = new FakeBackend { CapabilityFailuresRemaining = 1, FailureCode = unchecked((int)0xC026258B) };
        var retrying = new WindowsRetryingMonitorBackend(backend, (_, _) => Task.CompletedTask);

        var capabilities = await retrying.GetCapabilitiesAsync(Monitor);

        Check.Equal(2, backend.CapabilityReadAttempts);
        Check.Equal("(vcp(10 12))", capabilities.RawCapabilities);
    }

    public static async Task PersistentTransientFailureStopsAfterOneRetryAsync()
    {
        var backend = new FakeBackend { VcpFailuresRemaining = 3, FailureCode = unchecked((int)0xC026258B) };
        var retrying = new WindowsRetryingMonitorBackend(backend, (_, _) => Task.CompletedTask);

        await Check.ThrowsAsync<BackendOperationException>(async () => await retrying.ReadVcpAsync(Monitor, 0x10));

        Check.Equal(2, backend.VcpReadAttempts);
    }

    public static void PartialValuesCannotBecomeACompleteSnapshot()
    {
        var required = new byte[] { 0x10, 0x12, 0x14 };
        var partial = new Dictionary<byte, VcpValue> { [0x10] = new(0x10, 50, 100), [0x14] = new(0x14, 0x03) };
        var complete = new Dictionary<byte, VcpValue>(partial) { [0x12] = new(0x12, 70, 100) };

        Check.False(VcpSnapshotPolicy.HasAllRequiredValues(required, partial));
        Check.True(VcpSnapshotPolicy.HasAllRequiredValues(required, complete));
    }

    public static void FailedChannelStaysUnknownAndCannotWrite()
    {
        var capabilities = new MonitorCapabilities(
        [
            new VcpFeature(0x10, "Brightness", VcpFeatureKind.Continuous, 100),
            new VcpFeature(0x12, "Contrast", VcpFeatureKind.Continuous, 100),
            new VcpFeature(0x14, "Color temperature", VcpFeatureKind.NonContinuous,
                EnumeratedValues: new Dictionary<uint, string> { [0x01] = "5000K", [0x02] = "6500K" })
        ], "(vcp(10 12 14(01 02)))");

        var brightness = CurveCapabilityMapper.Brightness(capabilities, 45, 100);
        var failedContrast = CurveCapabilityMapper.Contrast(capabilities, null, 100);
        var failedTemperature = CurveCapabilityMapper.ColorTemperature(capabilities, null);

        Check.True(brightness.IsSupported);
        Check.False(failedContrast.IsSupported);
        Check.True(failedContrast.IsCapabilityUnknown);
        Check.False(failedContrast.HasCurrentValue);
        Check.False(failedTemperature.IsSupported);
        Check.True(failedTemperature.IsCapabilityUnknown);
    }

    public static void CapabilityReadFailureRemainsUnknown()
    {
        var range = CurveCapabilityMapper.Brightness(new MonitorCapabilities([]), null, null);

        Check.False(range.IsSupported);
        Check.True(range.IsCapabilityUnknown);
    }

    private sealed class FakeBackend : IMonitorBackend
    {
        public int VcpFailuresRemaining { get; set; }
        public int CapabilityFailuresRemaining { get; set; }
        public int FailureCode { get; set; }
        public int VcpReadAttempts { get; private set; }
        public int CapabilityReadAttempts { get; private set; }

        public ValueTask<IReadOnlyList<MonitorDescriptor>> DiscoverMonitorsAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<MonitorDescriptor>>([]);

        public ValueTask<MonitorCapabilities> GetCapabilitiesAsync(MonitorId monitorId, CancellationToken cancellationToken = default)
        {
            CapabilityReadAttempts++;
            if (CapabilityFailuresRemaining-- > 0) return ValueTask.FromException<MonitorCapabilities>(ReadFailure());
            return ValueTask.FromResult(new MonitorCapabilities([], "(vcp(10 12))"));
        }

        public ValueTask<VcpValue> ReadVcpAsync(MonitorId monitorId, byte code, CancellationToken cancellationToken = default)
        {
            VcpReadAttempts++;
            if (VcpFailuresRemaining-- > 0) return ValueTask.FromException<VcpValue>(ReadFailure(code));
            return ValueTask.FromResult(new VcpValue(code, 42, 100));
        }

        public ValueTask WriteVcpAsync(MonitorId monitorId, byte code, uint value, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        private BackendOperationException ReadFailure(byte? code = null) =>
            new(BackendErrorKind.ReadFailure, "fake DDC read failure", Monitor, code, FailureCode.ToString(), isTransient: true);
    }
}
