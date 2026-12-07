using System;

namespace MonitorControl.Core.Models;

/// <summary>
/// User preferences for the inactive-monitor dim feature. The values are global: one dim level and
/// one idle timeout are shared by every connected monitor.
/// </summary>
/// <param name="Enabled">Whether the policy runs at all; the feature ships disabled.</param>
/// <param name="ActiveBrightnessPercent">
/// Brightness the pointer's monitor is expected to show. This is the <c>Manual</c> source's default
/// target, not something the dim policy writes: a higher-priority curve, preset, or automation
/// candidate still wins arbitration on that screen.
/// </param>
/// <param name="DimBrightnessPercent">Brightness written as an output override once a screen goes idle.</param>
/// <param name="IdleTimeout">How long a screen stays inactive before it is dimmed.</param>
public sealed record AutoDimSettings(
    bool Enabled,
    double ActiveBrightnessPercent,
    double DimBrightnessPercent,
    TimeSpan IdleTimeout)
{
    /// <summary>Lowest accepted brightness percentage.</summary>
    public const double MinimumPercent = 0;

    /// <summary>Highest accepted brightness percentage.</summary>
    public const double MaximumPercent = 100;

    /// <summary>Longest accepted idle timeout; a day is already far beyond any real idle period.</summary>
    public static TimeSpan MaximumIdleTimeout { get; } = TimeSpan.FromHours(24);

    /// <summary>Shipped defaults: disabled, 80% active, 25% dimmed, 30 seconds.</summary>
    public static AutoDimSettings Default { get; } = new(
        Enabled: false,
        ActiveBrightnessPercent: 80,
        DimBrightnessPercent: 25,
        IdleTimeout: TimeSpan.FromSeconds(30));

    /// <summary>
    /// Throws when a value is outside its accepted range. The settings UI validates before saving and
    /// the store validates after loading, so a hand-edited file cannot drive an out-of-range write.
    ///
    /// Brightness must be a finite number as well as being inside the range: every comparison against
    /// <c>NaN</c> is false, so a plain <c>&lt;</c>/<c>&gt;</c> range check would accept it and hand a
    /// non-numeric value to the hardware write path.
    /// </summary>
    public void Validate()
    {
        if (!IsAcceptedPercent(ActiveBrightnessPercent))
        {
            throw new ArgumentOutOfRangeException(
                nameof(ActiveBrightnessPercent),
                ActiveBrightnessPercent,
                $"Active brightness must be a finite percentage between {MinimumPercent} and {MaximumPercent}.");
        }

        if (!IsAcceptedPercent(DimBrightnessPercent))
        {
            throw new ArgumentOutOfRangeException(
                nameof(DimBrightnessPercent),
                DimBrightnessPercent,
                $"Dim brightness must be a finite percentage between {MinimumPercent} and {MaximumPercent}.");
        }

        if (IdleTimeout < TimeSpan.Zero || IdleTimeout > MaximumIdleTimeout)
        {
            throw new ArgumentOutOfRangeException(
                nameof(IdleTimeout),
                IdleTimeout,
                $"Idle timeout must be between zero and {MaximumIdleTimeout}.");
        }
    }

    /// <summary>
    /// A percentage is usable only when it is a real number inside the accepted range. <c>NaN</c> fails
    /// every ordering comparison, and an infinity is not a percentage a monitor can be asked to show,
    /// so both are rejected here instead of reaching a hardware write.
    /// </summary>
    private static bool IsAcceptedPercent(double value)
        => double.IsFinite(value) && value >= MinimumPercent && value <= MaximumPercent;
}

/// <summary>Runtime activity state of one monitor. Never persisted.</summary>
/// <param name="MonitorId">Identity of the monitor this state belongs to.</param>
/// <param name="IsActive">Whether the pointer is currently on this monitor.</param>
/// <param name="LeftAt">
/// When the pointer left this monitor, or <c>null</c> while it is active. A monitor that has never
/// been active carries the time it was discovered, so its idle period starts at this launch.
/// </param>
/// <param name="IsDimmed">Whether this monitor currently carries a dim output override.</param>
public sealed record AutoDimMonitorState(
    MonitorId MonitorId,
    bool IsActive,
    DateTimeOffset? LeftAt,
    bool IsDimmed);

/// <summary>Why one monitor's dim state changed; the policy turns these into override writes.</summary>
public enum AutoDimTransitionKind
{
    /// <summary>The pointer entered this monitor: clear its override and apply the current winner.</summary>
    BecameActive,

    /// <summary>The pointer left this monitor: start its idle timer.</summary>
    BecameInactive,

    /// <summary>The idle timeout elapsed: submit the dim override.</summary>
    IdleTimeoutReached,

    /// <summary>The monitor disappeared: drop its state without writing to a device that is gone.</summary>
    Removed,
}

/// <summary>One state change produced by the monitor state table.</summary>
public sealed record AutoDimTransition(MonitorId MonitorId, AutoDimTransitionKind Kind);

/// <summary>
/// Carries a failure the policy could not act on, so the host can surface it without the Core layer
/// knowing how errors are displayed.
/// </summary>
public sealed record AutoDimPolicyErrorEventArgs(MonitorId? MonitorId, string Message);

/// <summary>
/// Outcome of one preferences save. Persistence is fallible — the volume can be full, the file can be
/// locked by another process, the directory can be read-only — so the store reports the outcome
/// instead of throwing it away. <see cref="Succeeded"/> is true only when the new file is in place;
/// a failed save leaves the previously saved preferences untouched.
/// </summary>
/// <param name="Succeeded">Whether the new preferences are durably saved.</param>
/// <param name="ErrorMessage">Why the save failed; <c>null</c> when it succeeded.</param>
public readonly record struct AutoDimSettingsSaveResult(bool Succeeded, string? ErrorMessage)
{
    /// <summary>The save completed and the new file is in place.</summary>
    public static AutoDimSettingsSaveResult Success { get; } = new(true, null);

    /// <summary>The save failed; the previously saved preferences are still the saved ones.</summary>
    public static AutoDimSettingsSaveResult Failure(string errorMessage)
        => new(false, string.IsNullOrWhiteSpace(errorMessage) ? "The settings file could not be written." : errorMessage);
}

/// <summary>
/// Thrown when the inactive-monitor dim preferences could not be persisted. The preferences in effect
/// are the previous ones: a caller that sees this exception must not report the new values as saved,
/// because they would be lost on the next launch.
/// </summary>
public sealed class AutoDimSettingsSaveException : Exception
{
    public AutoDimSettingsSaveException(string message)
        : base(message)
    {
    }

    public AutoDimSettingsSaveException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}