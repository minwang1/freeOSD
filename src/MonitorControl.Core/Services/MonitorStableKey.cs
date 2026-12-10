using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace MonitorControl.Core.Services;

/// <summary>
/// Derives the one stable monitor identity from EDID invariants only: manufacturer, product
/// and one serial value. Nothing topology- or connection-shaped participates (no GDI name,
/// no connector/index, no device path, no friendly name), so the key survives power cycles,
/// sleep/wake, duplicate/extend/second-screen-only switches and replugs into other ports.
/// The output is a deterministic name-based UUID: SHA-256 of the canonical component string,
/// first 16 bytes with the version (5) and variant bits set, formatted as a 36-character
/// <see cref="Guid"/> string.
/// </summary>
public static class MonitorStableKey
{
    /// <summary>
    /// Computes the stable key. <paramref name="descriptorSerial"/> is the raw EDID 0xFF
    /// descriptor text (or null); <paramref name="numericSerial"/> is EDID bytes 12–15 as a
    /// little-endian uint32 (or null). Invalid/placeholder serials are rejected inside the
    /// derivation, in descriptor-first precedence.
    /// </summary>
    public static string Compute(string? manufacturer, string? product, string? descriptorSerial, uint? numericSerial)
    {
        var mfg = NormalizeToken(manufacturer) ?? "UNK";
        var prod = NormalizeToken(product) ?? "0000";
        var tier = SelectSerial(descriptorSerial, numericSerial) is { } selected
            ? selected.Tier == 'd' ? $"d:{selected.Serial}" : $"n:{selected.Serial}"
            : "none";
        var canonical = $"v1|{mfg}|{prod}|{tier}";

        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(canonical), hash);
        Span<byte> guidBytes = stackalloc byte[16];
        hash[..16].CopyTo(guidBytes);
        guidBytes[6] = (byte)((guidBytes[6] & 0x0F) | 0x50);
        guidBytes[8] = (byte)((guidBytes[8] & 0x3F) | 0x80);
        // Format in RFC 4122 network byte order (not Guid(byte[])'s mixed-endian layout),
        // so the same canonical input yields the same UUID in every implementation.
        var hex = Convert.ToHexString(guidBytes).ToLowerInvariant();
        return $"{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..]}";
    }

    /// <summary>
    /// Selects the winning serial for diagnostics: returns the tier char (`d` descriptor,
    /// `n` numeric) and its canonical text, or null when neither candidate is valid.
    /// </summary>
    public static (char Tier, string Serial)? SelectSerial(string? descriptorSerial, uint? numericSerial)
    {
        if (NormalizeDescriptorSerial(descriptorSerial) is { } descriptor)
            return ('d', descriptor);
        if (numericSerial is { } numeric && IsValidNumericSerial(numeric))
            return ('n', numeric.ToString("X8"));
        return null;
    }

    private static string? NormalizeToken(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return value.Trim().ToUpperInvariant();
    }

    private static string? NormalizeDescriptorSerial(string? raw)
    {
        if (raw is null) return null;
        var trimmed = raw.Trim();
        if (trimmed.Length < 4) return null;
        if (trimmed.All(character => character == trimmed[0])) return null;
        var upper = trimmed.ToUpperInvariant();
        if (upper is "NONE" or "UNKNOWN" or "N/A" or "NOT AVAILABLE") return null;
        if (trimmed.Any(character => character is < (char)0x20 or > (char)0x7E)) return null;

        var normalized = new string(upper.Select(character =>
            char.IsAsciiLetterOrDigit(character) || character == '-' ? character : '-').ToArray()).Trim('-');
        return normalized.Length >= 4 ? normalized : null;
    }

    private static bool IsValidNumericSerial(uint value)
    {
        if (value == 0) return false;
        var b0 = (byte)value;
        var b1 = (byte)(value >> 8);
        var b2 = (byte)(value >> 16);
        var b3 = (byte)(value >> 24);
        // All-equal bytes cover 0x00000000, the 0x01010101 placeholder family and ASCII
        // repeats such as "0000"/"1111" stored as a number.
        return !(b0 == b1 && b1 == b2 && b2 == b3);
    }
}
