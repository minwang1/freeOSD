using System;
using System.Collections.Generic;
using System.Globalization;

namespace MonitorControl.App.Services;

/// <summary>
/// Single source of truth for how a color-temperature (VCP 0x14) code is shown to the user:
/// the monitor's own description first, then the Kelvin labels of the color-preset codes DDC/CI
/// monitors normally report, then a localized "custom color temperature" label that still carries
/// the code. The chart axis, the anchor list, the drag readout and the schedule status all format
/// through here so they can never disagree.
///
/// A code nobody can name is never given a Kelvin value: the chart's y axis asks <see cref=
/// "IsKelvinReading"/> and leaves such an option unlabeled instead of showing a made-up temperature.
///
/// This only formats text: the raw VCP value, the reported capability list, the persisted curve
/// and every value written to the display are untouched.
/// </summary>
public static class CurveDisplayLabels
{
    /// <summary>
    /// Kelvin labels for the color-preset codes DDC/CI monitors normally report. Codes that a panel
    /// defines itself (a vendor preset such as 0x0B) are deliberately absent: nobody can say which
    /// temperature such a code selects, so it is never given a made-up Kelvin value.
    /// </summary>
    public static readonly IReadOnlyDictionary<uint, string> ColorTemperatureKelvinLabels = new Dictionary<uint, string>
    {
        [0x04] = "5000 K",
        [0x05] = "6500 K",
        [0x06] = "7500 K",
        [0x08] = "9300 K"
    };

    /// <summary>
    /// Formats one color-preset code. <paramref name="deviceLabels"/> holds the descriptions the
    /// monitor itself reported (from its capability string); a bare "0xNN" echo is ignored so it
    /// cannot shadow a readable label.
    /// </summary>
    public static string DescribeColorTemperature(uint value, IReadOnlyDictionary<uint, string>? deviceLabels = null)
    {
        if (deviceLabels is not null &&
            deviceLabels.TryGetValue(value, out var deviceLabel) &&
            IsReadable(deviceLabel))
        {
            return deviceLabel;
        }

        if (ColorTemperatureKelvinLabels.TryGetValue(value, out var kelvin)) return kelvin;

        return LocalizationService.Instance.Language == UiLanguage.Chinese
            ? $"自定义色温 0x{value:X2}"
            : $"Custom color temperature 0x{value:X2}";
    }

    /// <summary>
    /// The Kelvin temperature a standard color-preset code selects, or false when nobody can name
    /// that code. Automatic curve generation uses this to turn a Kelvin temperature the user typed
    /// into the code the monitor actually reports, and refuses to guess for any code that fails.
    /// </summary>
    public static bool TryGetKelvin(uint value, out double kelvin)
    {
        kelvin = 0;
        return ColorTemperatureKelvinLabels.TryGetValue(value, out var label)
            && TryParseKelvin(label, out kelvin);
    }

    /// <summary>
    /// Reads the kelvin value out of a label such as "6500 K" or "6500K". Labels that only name a
    /// preset ("暖色", "User") or echo a code ("0x0B") yield false, so a made-up temperature can
    /// never reach the curve builder.
    /// </summary>
    public static bool TryParseKelvin(string? label, out double kelvin)
    {
        kelvin = 0;
        if (string.IsNullOrWhiteSpace(label)) return false;

        for (var index = 0; index < label.Length; index++)
        {
            if (!char.IsDigit(label[index])) continue;

            var end = index + 1;
            while (end < label.Length && char.IsDigit(label[end])) end++;

            var cursor = end;
            while (cursor < label.Length && char.IsWhiteSpace(label[cursor])) cursor++;
            if (cursor >= label.Length || (label[cursor] != 'K' && label[cursor] != 'k'))
            {
                index = end - 1;
                continue;
            }

            var digits = label[index..end];
            return double.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out kelvin) && kelvin > 0;
        }

        return false;
    }

    /// <summary>
    /// True when a capability description actually describes the option instead of echoing its
    /// code (the Windows capability parser emits "0xNN" for every enumerated value).
    /// </summary>
    public static bool IsReadable(string? label)
    {
        if (string.IsNullOrWhiteSpace(label)) return false;
        var trimmed = label.Trim();
        if (trimmed.Length != 4) return true;
        if (trimmed[0] != '0' || (trimmed[1] != 'x' && trimmed[1] != 'X')) return true;
        return !IsHexDigit(trimmed[2]) || !IsHexDigit(trimmed[3]);
    }

    private static bool IsHexDigit(char character) =>
        (character is >= '0' and <= '9') ||
        (character is >= 'a' and <= 'f') ||
        (character is >= 'A' and <= 'F');

    /// <summary>
    /// True when <paramref name="label"/> states an actual color temperature in kelvin, such as
    /// "6500 K" or "6500K". A vendor description that only names the preset ("暖色", "User") and a
    /// localized "custom color temperature 0xNN" label are not kelvin readings, so callers that must
    /// not invent a temperature (the chart's y axis) can leave such an option unlabeled.
    /// </summary>
    public static bool IsKelvinReading(string? label)
    {
        if (string.IsNullOrWhiteSpace(label)) return false;

        for (var index = 0; index < label.Length; index++)
        {
            if (!char.IsDigit(label[index])) continue;

            var end = index + 1;
            while (end < label.Length && char.IsDigit(label[end])) end++;

            var cursor = end;
            while (cursor < label.Length && char.IsWhiteSpace(label[cursor])) cursor++;
            if (cursor < label.Length && (label[cursor] == 'K' || label[cursor] == 'k')) return true;

            index = end - 1;
        }

        return false;
    }
}