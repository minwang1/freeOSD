using System.Collections.Generic;
using MonitorControl.App.Services;

namespace MonitorControl.App.Localization;

/// <summary>
/// All data required to render one language. Adding a language means adding a <c>UiLanguage</c>
/// member, a code constant in <see cref="LanguageCodes"/>, one pack, and one
/// <see cref="LanguageCatalog"/> entry; call sites, XAML and the language picker stay untouched.
/// </summary>
/// <param name="Id">Enum value persisted in settings.</param>
/// <param name="Code">Stable BCP-47 code persisted in settings.</param>
/// <param name="DisplayName">Name shown in the language picker, written in that language.</param>
/// <param name="Texts">
/// Translation table keyed by canonical source text. Keys are either stable identifiers
/// (<c>Nav.Control</c>) or the Simplified Chinese literal itself, which keeps call sites readable.
/// </param>
/// <param name="Fragments">
/// Substring table used to translate sentences that are composed at runtime. Entries are applied
/// longest-first so that longer phrases win over their own prefixes.
/// </param>
/// <param name="ListSeparator">Separator used when joining list items in this language.</param>
public sealed record LanguagePack(
    UiLanguage Id,
    string Code,
    string DisplayName,
    IReadOnlyDictionary<string, string> Texts,
    IReadOnlyDictionary<string, string> Fragments,
    string ListSeparator);