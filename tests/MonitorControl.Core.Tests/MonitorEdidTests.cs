using System;
using System.Text;
using MonitorControl.Core.Services;

namespace MonitorControl.Core.Tests;

/// <summary>
/// Hardware-independent checks for the EDID fallback and the model/description decision. They use
/// synthetic 128-byte EDID blobs, so a real monitor is never required: what matters is that a
/// corrupt or textless blob yields "no model" and that a Windows placeholder is never shown as one.
/// </summary>
internal static class MonitorEdidTests
{
    private const int DescriptorTextLength = 13;
    private const int DescriptorLength = 18;
    private const int FirstDescriptorOffset = 54;

    private static byte[] CreateEdid(string? monitorName = null, string? manufacturer = "DEL", int productCode = 0x4123, string? serial = null, uint numericSerial = 0)
    {
        var edid = new byte[MonitorEdid.BlockLength];
        edid[0] = 0x00;
        for (var index = 1; index < 7; index++) edid[index] = 0xFF;
        edid[18] = 1;
        edid[19] = 4;

        if (manufacturer is { Length: 3 })
        {
            var packed = (manufacturer[0] - 'A' + 1) << 10 |
                         (manufacturer[1] - 'A' + 1) << 5 |
                         (manufacturer[2] - 'A' + 1);
            edid[8] = (byte)(packed >> 8);
            edid[9] = (byte)(packed & 0xFF);
        }

        edid[10] = (byte)(productCode & 0xFF);
        edid[11] = (byte)(productCode >> 8);
        edid[12] = (byte)(numericSerial & 0xFF);
        edid[13] = (byte)((numericSerial >> 8) & 0xFF);
        edid[14] = (byte)((numericSerial >> 16) & 0xFF);
        edid[15] = (byte)((numericSerial >> 24) & 0xFF);

        if (monitorName is not null)
        {
            WriteDescriptor(edid, FirstDescriptorOffset, 0xFC, monitorName);
        }

        if (serial is not null)
        {
            WriteDescriptor(edid, FirstDescriptorOffset + DescriptorLength, 0xFF, serial);
        }

        return edid;
    }

    private static void WriteDescriptor(byte[] edid, int offset, byte tag, string text)
    {
        edid[offset] = 0x00;
        edid[offset + 1] = tag;
        var bytes = Encoding.ASCII.GetBytes(text);
        for (var index = 0; index < DescriptorTextLength; index++)
        {
            edid[offset + 2 + index] = index < bytes.Length ? bytes[index] : (byte)0x0A;
        }
    }

    /// <summary>A monitor-name descriptor is decoded as the model candidate.</summary>
    public static void MonitorNameDescriptorIsParsed()
    {
        var edid = CreateEdid("DELL U2415");
        Check.True(MonitorEdid.TryReadMonitorName(edid, out var name));
        Check.Equal("DELL U2415", name);
        Check.Equal("DELL U2415", MonitorModelName.Resolve(name));
    }

    /// <summary>The 13-byte field is padded with 0x0A; parsing stops at the first terminator.</summary>
    public static void NameStopsAtThePaddingTerminator()
    {
        var edid = CreateEdid("ABC");
        Check.True(MonitorEdid.TryReadMonitorName(edid, out var name));
        Check.Equal("ABC", name);
    }

    /// <summary>An EDID without a name descriptor reports "no name" rather than inventing one.</summary>
    public static void EdidWithoutNameDescriptorHasNoName()
    {
        Check.False(MonitorEdid.TryReadMonitorName(CreateEdid(), out var name));
        Check.Equal(string.Empty, name);
    }

    /// <summary>
    /// A generic Windows placeholder must never be treated as a model, even when the EDID really
    /// contains that text; the caller then shows the description instead.
    /// </summary>
    public static void GenericPlaceholderIsNotAModel()
    {
        // EDID name descriptors hold 13 text bytes, so use a real placeholder that fits in the field.
        var edid = CreateEdid("PnP Monitor");
        Check.True(MonitorEdid.TryReadMonitorName(edid, out var name));
        Check.True(MonitorModelName.IsPlaceholder(name));
        Check.Equal(null, MonitorModelName.Resolve(name));

        foreach (var placeholder in new[]
                 {
                     "PnP Monitor", "Generic Monitor", "Generic Non-PnP Monitor", "Default Monitor", "  none  "
                 })
            Check.Equal(null, MonitorModelName.Resolve(placeholder));
    }

    /// <summary>Real names are trimmed and returned; blank input is not a model.</summary>
    public static void RealNamesResolveAndBlankDoesNot()
    {
        Check.Equal("LG HDR 4K", MonitorModelName.Resolve("  LG HDR 4K  "));
        Check.Equal(null, MonitorModelName.Resolve(null));
        Check.Equal(null, MonitorModelName.Resolve("   "));
    }

    /// <summary>
    /// The label rule: a real model wins, and only when no real model exists does the description
    /// (which may itself be the generic DXVA2 name) stand in for it.
    /// </summary>
    public static void MissingOrGenericModelFallsBackToTheDescription()
    {
        string Label(string? model, string description) => MonitorModelName.Resolve(model) ?? description;

        Check.Equal("DELL U2415", Label("DELL U2415", "Generic PnP Monitor"));
        Check.Equal("Generic PnP Monitor", Label("Generic PnP Monitor", "Generic PnP Monitor"));
        Check.Equal("Generic PnP Monitor", Label(null, "Generic PnP Monitor"));
    }

    /// <summary>Manufacturer and product codes are decoded from the fixed EDID fields.</summary>
    public static void IdentityDecodesManufacturerAndProduct()
    {
        var edid = CreateEdid("DELL U2415", "DEL", 0x4123);
        Check.True(MonitorEdid.TryReadIdentity(edid, out var manufacturer, out var product));
        Check.Equal("DEL", manufacturer);
        Check.Equal("4123", product);
    }

    /// <summary>A packed manufacturer field that is not three letters is rejected.</summary>
    public static void IdentityRejectsAnInvalidManufacturerField()
    {
        var edid = CreateEdid("DELL U2415", null);
        Check.False(MonitorEdid.TryReadIdentity(edid, out var manufacturer, out var product));
        Check.Equal(null, manufacturer);
        Check.Equal(null, product);
    }

    /// <summary>The 0xFF descriptor serial is decoded raw (validity is the key algorithm's job).</summary>
    public static void DescriptorSerialIsRead()
    {
        Check.True(MonitorEdid.TryReadDescriptorSerial(CreateEdid(serial: "CN0X91K47"), out var serial));
        Check.Equal("CN0X91K47", serial);
        Check.False(MonitorEdid.TryReadDescriptorSerial(CreateEdid(), out _));
    }

    /// <summary>The numeric serial is bytes 12–15 little-endian, read regardless of placeholder shape.</summary>
    public static void NumericSerialIsRead()
    {
        Check.True(MonitorEdid.TryReadNumericSerial(CreateEdid(numericSerial: 0x0A3F9C21), out var serial));
        Check.Equal(0x0A3F9C21u, serial);
        Check.True(MonitorEdid.TryReadNumericSerial(CreateEdid(), out var zero));
        Check.Equal(0u, zero);
        Check.False(MonitorEdid.TryReadNumericSerial(CreateEdid()[..96], out _));
    }

    /// <summary>Bad headers, short blobs and non-printable descriptor text are all rejected.</summary>
    public static void MalformedEdidIsRejected()
    {
        var badHeader = CreateEdid("DELL U2415");
        badHeader[0] = 0x01;
        Check.False(MonitorEdid.TryReadMonitorName(badHeader, out _));

        var truncated = CreateEdid("DELL U2415")[..96];
        Check.False(MonitorEdid.TryReadMonitorName(truncated, out _));

        var nonPrintable = CreateEdid("DELL U2415");
        nonPrintable[FirstDescriptorOffset + 2] = 0x07;
        Check.False(MonitorEdid.TryReadMonitorName(nonPrintable, out _));

        var emptyName = CreateEdid();
        emptyName[FirstDescriptorOffset + 2] = 0x00;
        Check.False(MonitorEdid.TryReadMonitorName(emptyName, out _));
    }
}
