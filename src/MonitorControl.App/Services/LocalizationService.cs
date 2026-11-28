using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Markup.Xaml;
using MonitorControl.App.Localization;

namespace MonitorControl.App.Services;

/// <summary>
/// Resolves the active <see cref="LanguagePack"/> and turns canonical Simplified Chinese source
/// text into the active language. Adding a language means adding a pack and registering it in
/// <see cref="LanguageCatalog"/> (plus the <c>UiLanguage</c> member and persisted code it needs);
/// this type, the XAML, and every call site stay untouched.
/// </summary>
public sealed class LocalizationService : INotifyPropertyChanged
{
    private static readonly LocalizationService Shared = new();

    /// <summary>
    /// Per-pack fragment list, sorted longest-first so longer wording wins. Static because
    /// <see cref="Translate"/> is static, and concurrent because background writes may localize
    /// status text off the UI thread.
    /// </summary>
    private static readonly ConcurrentDictionary<LanguagePack, (string From, string To)[]> FragmentCache = new();

    private LanguagePack _pack = LanguageCatalog.Fallback;

    public event PropertyChangedEventHandler? PropertyChanged;
    public static LocalizationService Instance => Shared;

    /// <summary>Active language id; raised on change so XAML bindings re-evaluate.</summary>
    public UiLanguage Language => _pack.Id;

    /// <summary>Active pack; raised on change so bindings can read pack-specific data.</summary>
    public LanguagePack Pack => _pack;

    public static string Translate(string source)
    {
        if (string.IsNullOrEmpty(source)) return source;

        var pack = Instance._pack;
        if (pack.Texts.TryGetValue(source, out var translated)) return translated;

        var result = source;
        foreach (var (from, to) in FragmentsOf(pack))
            result = result.Replace(from, to, StringComparison.Ordinal);

        return result;
    }

    /// <summary>
    /// Formats a localized template. Templates keep the canonical Chinese literal as the key and
    /// use positional placeholders, so each pack controls its own word order and separators.
    /// </summary>
    public static string LocalizeFormat(string template, params object[] args) =>
        args is { Length: > 0 } ? string.Format(CultureInfo.CurrentCulture, Translate(template), args) : Translate(template);

    public static void SetLanguage(UiLanguage language) => SetPack(LanguageCatalog.Get(language));

    private static void SetPack(LanguagePack pack)
    {
        if (Instance._pack.Id == pack.Id) return;

        Instance._pack = pack;
        Instance.PropertyChanged?.Invoke(Instance, new PropertyChangedEventArgs(nameof(Language)));
        Instance.PropertyChanged?.Invoke(Instance, new PropertyChangedEventArgs(nameof(Pack)));
    }

    private static (string From, string To)[] FragmentsOf(LanguagePack pack)
    {
        if (FragmentCache.TryGetValue(pack, out var cached)) return cached;

        var ordered = pack.Fragments
            .OrderByDescending<KeyValuePair<string, string>, int>(item => item.Key.Length)
            .Select(item => (item.Key, item.Value))
            .ToArray();

        return FragmentCache.GetOrAdd(pack, ordered);
    }
}

public sealed class LocExtension(string source) : MarkupExtension
{
    public override object ProvideValue(System.IServiceProvider serviceProvider) => CompiledBinding.Create(
        static (LocalizationService localizationService) => localizationService.Language,
        LocalizationService.Instance,
        new LocalizedStringConverter(source),
        BindingMode.OneWay);
}

internal sealed class LocalizedStringConverter(string source) : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => LocalizationService.Translate(source);
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => BindingOperations.DoNothing;
}