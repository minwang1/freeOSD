using System;
using System.Text;

namespace MonitorControl.Core.Services;

/// <summary>
/// Reads the <c>model(...)</c> section of a DDC/CI capability response, which is the only
/// authoritative name source on monitors whose Windows friendly name and EDID name are missing or
/// generic. The parser is deliberately narrow: it looks for the <c>model</c> token followed by a
/// parenthesised value, strips the optional <c>Model:</c> label, collapses whitespace and rejects
/// empty, oversized or placeholder values. It never reads any other section, so serial numbers and
/// unrelated text cannot leak into the model.
/// </summary>
public static class MonitorCapabilityModel
{
    private const string Token = "model";
    private const int MaxModelLength = 64;

    /// <summary>True when the capability string contains a usable model name.</summary>
    public static bool TryRead(string? capabilities, out string model)
    {
        model = string.Empty;
        if (string.IsNullOrWhiteSpace(capabilities)) return false;

        var searchFrom = 0;
        while (searchFrom < capabilities.Length)
        {
            var tokenIndex = FindToken(capabilities, searchFrom);
            if (tokenIndex < 0) break;

            var cursor = tokenIndex + Token.Length;
            while (cursor < capabilities.Length && char.IsWhiteSpace(capabilities[cursor])) cursor++;
            if (cursor >= capabilities.Length || capabilities[cursor] != '(')
            {
                searchFrom = tokenIndex + 1;
                continue;
            }

            var close = FindClosingParenthesis(capabilities, cursor);
            if (close < 0) break;

            if (TryNormalize(capabilities[(cursor + 1)..close], out var candidate))
            {
                model = candidate;
                return true;
            }

            searchFrom = close + 1;
        }

        return false;
    }

    /// <summary>Finds <c>model</c> as a whole word, ignoring case.</summary>
    private static int FindToken(string text, int start)
    {
        for (var index = text.IndexOf(Token, start, StringComparison.OrdinalIgnoreCase);
             index >= 0;
             index = text.IndexOf(Token, index + 1, StringComparison.OrdinalIgnoreCase))
        {
            var before = index == 0 ? '\0' : text[index - 1];
            var afterIndex = index + Token.Length;
            var after = afterIndex >= text.Length ? '\0' : text[afterIndex];
            if (!IsWordCharacter(before) && !IsWordCharacter(after)) return index;
        }

        return -1;
    }

    private static bool IsWordCharacter(char value) => char.IsLetterOrDigit(value) || value == '_';

    private static int FindClosingParenthesis(string text, int open)
    {
        var depth = 0;
        for (var index = open; index < text.Length; index++)
        {
            if (text[index] == '(') depth++;
            else if (text[index] == ')')
            {
                depth--;
                if (depth == 0) return index;
            }
        }

        return -1;
    }

    /// <summary>
    /// Strips the optional <c>Model:</c> label, collapses runs of whitespace and rejects values
    /// that are empty, still contain structure (parentheses), or are a Windows placeholder.
    /// </summary>
    private static bool TryNormalize(string raw, out string model)
    {
        model = string.Empty;

        var text = StripLabel(raw.Trim());
        if (text.Length == 0 || text.Length > MaxModelLength) return false;

        var builder = new StringBuilder(text.Length);
        var pendingSeparator = false;
        foreach (var value in text)
        {
            if (char.IsWhiteSpace(value))
            {
                pendingSeparator = builder.Length > 0;
                continue;
            }

            if (char.IsControl(value) || value is '(' or ')') return false;
            if (pendingSeparator)
            {
                builder.Append(' ');
                pendingSeparator = false;
            }

            builder.Append(value);
        }

        var candidate = builder.ToString();
        if (candidate.Length == 0) return false;

        model = MonitorModelName.Resolve(candidate) ?? string.Empty;
        return model.Length > 0;
    }

    private static string StripLabel(string text)
    {
        if (!text.StartsWith(Token, StringComparison.OrdinalIgnoreCase)) return text;

        var cursor = Token.Length;
        while (cursor < text.Length && char.IsWhiteSpace(text[cursor])) cursor++;
        if (cursor >= text.Length || text[cursor] != ':') return text;
        return text[(cursor + 1)..].Trim();
    }
}