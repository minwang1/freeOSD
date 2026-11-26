using System;

namespace MonitorControl.App.Services;

/// <summary>
/// The one place that turns a recipe's IANA time-zone id into a <see cref="TimeZoneInfo"/>.
/// The recipe editor, the generation path and the chart marker all read the same id, so they must
/// agree on what an unreadable id means: the caller decides the fallback, this only reports failure.
/// </summary>
internal static class CurveTimeZone
{
    public static bool TryResolve(string? timeZoneId, out TimeZoneInfo timeZone)
    {
        timeZone = TimeZoneInfo.Utc;
        var id = timeZoneId?.Trim();
        if (string.IsNullOrWhiteSpace(id)) return false;

        try
        {
            timeZone = TimeZoneInfo.FindSystemTimeZoneById(id);
            return true;
        }
        catch (Exception exception) when (
            exception is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException)
        {
            return false;
        }
    }
}