using System;
using System.Collections.Generic;
using System.Linq;
using MonitorControl.App.Localization.Packs;
using MonitorControl.App.Services;

namespace MonitorControl.App.Localization;

/// <summary>
/// The single registry of shipped languages. The order defines the order shown in the picker.
/// </summary>
public static class LanguageCatalog
{
    private static readonly LanguagePack[] Packs =
    [
        SimplifiedChinesePack.Create(),
        TraditionalChinesePack.Create(),
        EnglishPack.Create(),
        SpanishPack.Create(),
        JapanesePack.Create()
    ];

    /// <summary>Shipped languages, in picker order.</summary>
    public static IReadOnlyList<LanguagePack> All { get; } = Packs;

    /// <summary>Language used when a persisted value cannot be understood.</summary>
    public static LanguagePack Fallback { get; } = Packs[0];

    /// <summary>Every key declared by any pack; the DEBUG startup line reports how many there are.</summary>
    public static IReadOnlyList<string> UnionKeys { get; } =
        Packs.SelectMany(pack => pack.Texts.Keys).Distinct(StringComparer.Ordinal).ToArray();

    public static LanguagePack Get(UiLanguage id)
        => Packs.FirstOrDefault(pack => pack.Id == id) ?? Fallback;
}