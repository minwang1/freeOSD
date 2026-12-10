using System;
using System.Buffers.Binary;
using System.Text;

namespace MonitorControl.Core.Services;

/// <summary>
/// Minimal, pure EDID reader. It recovers the monitor name (descriptor <c>0xFC</c>) and the
/// manufacturer/product codes from a 128-byte base block without touching the registry or any OS
/// API, so the parsing is hardware-independent and testable. Every entry point validates the
/// header and the descriptor block first: a truncated, corrupt or textless blob is reported as
/// "no name" instead of producing a bogus model.
/// </summary>
public static class MonitorEdid
{
    /// <summary>Length of one EDID base block; the name descriptor lives in this block.</summary>
    public const int BlockLength = 128;

    private const int FirstDescriptorOffset = 54;
    private const int DescriptorLength = 18;
    private const int DescriptorTextLength = 13;
    private const byte MonitorNameTag = 0xFC;
    private const byte SerialNumberTag = 0xFF;
    private static readonly byte[] Header = [0x00, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x00];

    /// <summary>Header, version and length checks shared by every reader in this class.</summary>
    public static bool IsValid(ReadOnlySpan<byte> edid) =>
        edid.Length >= BlockLength &&
        edid[..Header.Length].SequenceEqual(Header) &&
        edid[18] is 1 or 2;

    /// <summary>
    /// Reads the first monitor-name descriptor (<c>0xFC</c>). Descriptor text is 13 bytes, padded
    /// with <c>0x0A</c> and terminated by <c>0x00</c>; only printable ASCII is accepted.
    /// </summary>
    public static bool TryReadMonitorName(ReadOnlySpan<byte> edid, out string name) =>
        TryReadDescriptor(edid, MonitorNameTag, out name);

    /// <summary>
    /// Reads the first serial-number descriptor (<c>0xFF</c>) raw (trimmed by the decoder).
    /// Placeholder judgment belongs to <see cref="MonitorStableKey"/>; this reader only
    /// guarantees a decodable printable-ASCII descriptor existed.
    /// </summary>
    public static bool TryReadDescriptorSerial(ReadOnlySpan<byte> edid, out string serial) =>
        TryReadDescriptor(edid, SerialNumberTag, out serial);

    /// <summary>
    /// Reads the numeric serial from bytes 12–15 as a little-endian uint32. Returns the raw
    /// value (including 0); placeholder rejection belongs to <see cref="MonitorStableKey"/>.
    /// </summary>
    public static bool TryReadNumericSerial(ReadOnlySpan<byte> edid, out uint serial)
    {
        serial = 0;
        if (!IsValid(edid)) return false;
        serial = BinaryPrimitives.ReadUInt32LittleEndian(edid.Slice(12, 4));
        return true;
    }

    private static bool TryReadDescriptor(ReadOnlySpan<byte> edid, byte tag, out string text)
    {
        text = string.Empty;
        if (!IsValid(edid)) return false;

        for (var offset = FirstDescriptorOffset; offset + DescriptorLength <= BlockLength; offset += DescriptorLength)
        {
            if (edid[offset] != 0x00 || edid[offset + 1] != tag) continue;
            if (!TryDecodeDescriptorText(edid[(offset + 2)..(offset + 2 + DescriptorTextLength)], out var decoded)) continue;

            text = decoded;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Decodes the 3-letter EDID manufacturer code (5 bits per letter) and the 16-bit product
    /// code. Returns false when the packed manufacturer field is not three valid letters.
    /// </summary>
    public static bool TryReadIdentity(ReadOnlySpan<byte> edid, out string? manufacturer, out string? product)
    {
        manufacturer = null;
        product = null;
        if (!IsValid(edid)) return false;

        var packed = (edid[8] << 8) | edid[9];
        var first = (packed >> 10) & 0x1F;
        var second = (packed >> 5) & 0x1F;
        var third = packed & 0x1F;
        if (first is 0 or > 26 || second is 0 or > 26 || third is 0 or > 26) return false;

        manufacturer = new string(new[]
        {
            (char)('A' + first - 1),
            (char)('A' + second - 1),
            (char)('A' + third - 1)
        });
        product = (edid[10] | (edid[11] << 8)).ToString("X4", System.Globalization.CultureInfo.InvariantCulture);
        return true;
    }

    private static bool TryDecodeDescriptorText(ReadOnlySpan<byte> data, out string text)
    {
        text = string.Empty;

        var length = 0;
        while (length < data.Length && data[length] is not (0x00 or 0x0A)) length++;
        if (length == 0) return false;

        var builder = new StringBuilder(length);
        for (var index = 0; index < length; index++)
        {
            var value = data[index];
            // Control characters and non-ASCII bytes mean the descriptor is not a name.
            if (value is < 0x20 or > 0x7E) return false;
            builder.Append((char)value);
        }

        text = builder.ToString().Trim();
        return text.Length > 0;
    }
}