using System.Buffers.Binary;
using System.Text;

namespace MonitorControl.Core.Services;

/// <summary>
/// Writes a minimal, structurally valid sRGB monitor profile used only as the last-resort
/// RGB-derivation base when a display has no active profile and no usable system sRGB file
/// exists. The profile carries standard sRGB primaries/white point and a single 2.2 gamma
/// curve — the same assumptions Windows itself makes for an unprofiled display. It is a
/// derivation source only: it is never installed or associated as a display profile.
/// </summary>
public static class SyntheticSrgbProfile
{
    private const int HeaderSize = 128;
    private const int TagEntrySize = 12;

    public static string WriteTo(string destinationPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        var fullPath = Path.GetFullPath(destinationPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllBytes(fullPath, CreateBytes());
        return fullPath;
    }

    public static byte[] CreateBytes()
    {
        var tags = new List<(string Signature, byte[] Data)>
        {
            ("desc", CreateDescription()),
            ("cprt", CreateText("freeOSD synthetic sRGB base")),
            ("wtpt", CreateXyz(0.9505, 1.0, 1.0890)),
            ("rXYZ", CreateXyz(0.4360657, 0.2224884, 0.0139160)),
            ("gXYZ", CreateXyz(0.3851472, 0.7168738, 0.0970764)),
            ("bXYZ", CreateXyz(0.1430664, 0.0606079, 0.7140963)),
            ("rTRC", CreateGammaCurve()),
            ("gTRC", CreateGammaCurve()),
            ("bTRC", CreateGammaCurve()),
        };

        using var output = new MemoryStream();
        var header = new byte[HeaderSize];
        Encoding.ASCII.GetBytes("mntr", header.AsSpan(12, 4));
        Encoding.ASCII.GetBytes("RGB ", header.AsSpan(16, 4));
        Encoding.ASCII.GetBytes("XYZ ", header.AsSpan(20, 4));
        Encoding.ASCII.GetBytes("acsp", header.AsSpan(36, 4));
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(8, 4), 0x04300000);
        output.Write(header);
        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(word, (uint)tags.Count);
        output.Write(word);
        output.Position = HeaderSize + 4L + (long)tags.Count * TagEntrySize;

        var entries = new List<(string Signature, uint Offset, uint Size)>(tags.Count);
        foreach (var (signature, data) in tags)
        {
            Align4(output);
            var offset = checked((uint)output.Position);
            output.Write(data);
            entries.Add((signature, offset, (uint)data.Length));
        }

        var bytes = output.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(0, 4), (uint)bytes.Length);
        for (var index = 0; index < entries.Count; index++)
        {
            var entryOffset = HeaderSize + 4 + index * TagEntrySize;
            Encoding.ASCII.GetBytes(entries[index].Signature, bytes.AsSpan(entryOffset, 4));
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(entryOffset + 4, 4), entries[index].Offset);
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(entryOffset + 8, 4), entries[index].Size);
        }
        return bytes;
    }

    private static byte[] CreateDescription()
    {
        const string text = "Synthetic sRGB base (freeOSD)";
        var utf16 = Encoding.BigEndianUnicode.GetBytes(text);
        var data = new byte[28 + utf16.Length];
        Encoding.ASCII.GetBytes("mluc", data.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(8, 4), 1);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(12, 4), 12);
        Encoding.ASCII.GetBytes("enUS", data.AsSpan(16, 4));
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(20, 4), (uint)utf16.Length);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(24, 4), 28);
        utf16.CopyTo(data.AsSpan(28));
        return data;
    }

    private static byte[] CreateText(string text)
    {
        var ascii = Encoding.ASCII.GetBytes(text);
        var data = new byte[8 + ascii.Length];
        Encoding.ASCII.GetBytes("text", data.AsSpan(0, 4));
        ascii.CopyTo(data.AsSpan(8));
        return data;
    }

    private static byte[] CreateXyz(double x, double y, double z)
    {
        var data = new byte[20];
        Encoding.ASCII.GetBytes("XYZ ", data.AsSpan(0, 4));
        WriteS15Fixed16(data.AsSpan(8, 4), x);
        WriteS15Fixed16(data.AsSpan(12, 4), y);
        WriteS15Fixed16(data.AsSpan(16, 4), z);
        return data;
    }

    /// <summary>The shared 2.2 gamma curveType payload (also injected by the writer when a LUT base carries no TRC tags).</summary>
    internal static byte[] Gamma22CurveData() => CreateGammaCurve();

    private static byte[] CreateGammaCurve()
    {
        var data = new byte[14];
        Encoding.ASCII.GetBytes("curv", data.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(8, 4), 1);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(12, 2), 563); // u8Fixed8 2.2
        return data;
    }

    private static void WriteS15Fixed16(Span<byte> destination, double value) =>
        BinaryPrimitives.WriteInt32BigEndian(destination, checked((int)Math.Round(value * 65536.0)));

    private static void Align4(Stream stream)
    {
        while ((stream.Position & 3) != 0) stream.WriteByte(0);
    }
}
