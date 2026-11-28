using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using MonitorControl.App.Services;

namespace MonitorControl.App.ViewModels;

/// <summary>
/// A sentence in its canonical (source-language) form: the template plus the arguments it needs.
///
/// Curve view models keep these instead of an already-translated string, because a language switch
/// has to re-render every visible line from the same source text: a stored translation cannot be
/// turned into another language. Arguments may be nested <see cref="CanonicalText"/> values (a
/// clause inside a sentence), a <see cref="CanonicalList"/> (a variable number of clauses joined by
/// a localized separator) or a plain string (channel title, number, date), which is translated on
/// its own when the sentence is rendered.
/// </summary>
public sealed record CanonicalText(string Template, params object?[] Args)
{
    /// <summary>An empty sentence; used where a status line is cleared.</summary>
    public static CanonicalText Empty { get; } = new(string.Empty);

    /// <summary>True when this sentence renders to nothing.</summary>
    public bool IsEmpty => Template.Length == 0 && (Args is null || Args.Length == 0);

    /// <summary>Renders the sentence in the active language.</summary>
    public string Render() => Args is { Length: > 0 }
        ? string.Format(CultureInfo.CurrentCulture, LocalizationService.Translate(Template), Resolve(Args))
        : LocalizationService.Translate(Template);

    /// <summary>Joins a variable number of sentences with a localized separator, as one argument.</summary>
    public static CanonicalList Join(string separatorTemplate, IEnumerable<CanonicalText> items) =>
        new(separatorTemplate, items.ToList());

    private static object?[] Resolve(object?[]? args)
    {
        if (args is null) return Array.Empty<object?>();

        var resolved = new object?[args.Length];
        for (var index = 0; index < args.Length; index++)
        {
            resolved[index] = args[index] switch
            {
                CanonicalText nested => nested.Render(),
                CanonicalList list => list.Render(),
                string text => LocalizationService.Translate(text),
                _ => args[index]
            };
        }

        return resolved;
    }
}

/// <summary>
/// Several sentences joined by a separator that belongs to the language, not to the caller. Kept as
/// one argument so the surrounding sentence is re-rendered with the separator of the active language.
/// </summary>
public sealed record CanonicalList(string SeparatorTemplate, IReadOnlyList<CanonicalText> Items)
{
    /// <summary>Renders the items in the active language, joined by the localized separator.</summary>
    public string Render() => string.Join(
        LocalizationService.Translate(SeparatorTemplate),
        Items.Select(item => item.Render()));
}