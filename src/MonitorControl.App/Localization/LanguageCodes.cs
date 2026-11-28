using System;
using MonitorControl.App.Services;

namespace MonitorControl.App.Localization;

/// <summary>
/// Stable, persisted language codes. The literal values are written to
/// <c>appearance-settings.json</c> and must never be renamed; only new members may be added.
/// The mapping itself is derived from <see cref="LanguageCatalog"/>, so shipping a new language
/// does not require a new <c>switch</c> arm here.
/// </summary>
public static class LanguageCodes
{
    public const string SimplifiedChinese = "zh-Hans";
    public const string TraditionalChinese = "zh-Hant";
    public const string English = "en";
    public const string Spanish = "es";
    public const string Japanese = "ja";

    /// <summary>Maps an enum value to its persisted code.</summary>
    public static string ToCode(UiLanguage language) => LanguageCatalog.Get(language).Code;

    /// <summary>
    /// Accepts a persisted code, the legacy enum member name written by older builds
    /// (<c>Chinese</c>, <c>English</c>, <c>TraditionalChinese</c>), or a BCP-47 tag that extends a
    /// code with a region/script suffix such as <c>zh-Hant-TW</c>. Matching is case-insensitive and
    /// requires the code on its own or followed by <c>-</c>, so a malformed value such as
    /// <c>enxxx</c> is not read as <c>en</c>. Unknown values fall back to the catalog fallback.
    /// </summary>
    public static UiLanguage FromCode(string? raw)
    {
        var value = raw?.Trim();
        if (string.IsNullOrWhiteSpace(value)) return LanguageCatalog.Fallback.Id;

        foreach (var pack in LanguageCatalog.All)
        {
            if (value.Equals(pack.Code, StringComparison.OrdinalIgnoreCase)
                || value.StartsWith(pack.Code + "-", StringComparison.OrdinalIgnoreCase)
                || value.Equals(pack.Id.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                return pack.Id;
            }
        }

        return LanguageCatalog.Fallback.Id;
    }
}