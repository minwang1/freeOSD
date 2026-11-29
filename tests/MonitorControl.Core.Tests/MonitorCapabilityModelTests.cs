using MonitorControl.Core.Services;

namespace MonitorControl.Core.Tests;

/// <summary>
/// Hardware-independent checks for the <c>model(...)</c> section of a DDC/CI capability response.
/// The example response is the one reported from a real monitor; the rest pin the rejection rules
/// (empty, placeholder, oversized, nested, missing) so a malformed reply can never become a model.
/// </summary>
internal static class MonitorCapabilityModelTests
{
    private const string ExampleResponse =
        "prot=ddc1;wakeup=(0A 0B);vcp(10 12 14 60 62 6E 70 86 87 8A 8D 8E 8F 90 91 92 93 94 95 96 97 98 99 9A 9B 9C 9D 9E 9F A0 A1 A2 A3 A4 A5 A6 A7 A8 A9 AA AC AE B2 B4 B6 C0 C1 C2 C3 C4 C5 C6 C7 C8 C9 CA CC D0 D2 D4 D5 D6 D7 D8 D9 DA DB DC DD DE DF E0 E1 E2 E3 E4 E5 E6 E7 E8 E9 EA EB EC ED EE EF F0 F1 F2 F3 F4 F5 F6 F7 F8 F9 FA FB FC FD FE FF);type=LCD;model(Model: Mi Monitor);serial(0x00000000)";

    /// <summary>The supplied real response yields exactly the model name.</summary>
    public static void ExampleResponseYieldsTheModel()
    {
        Check.True(MonitorCapabilityModel.TryRead(ExampleResponse, out var model));
        Check.Equal("Mi Monitor", model);
    }

    /// <summary>The <c>Model:</c> label is optional and matched case-insensitively.</summary>
    public static void LabelIsOptionalAndCaseInsensitive()
    {
        Check.True(MonitorCapabilityModel.TryRead("vcp(10);model(Mi Monitor)", out var withoutLabel));
        Check.Equal("Mi Monitor", withoutLabel);

        Check.True(MonitorCapabilityModel.TryRead("MODEL(Model: Mi Monitor)", out var upperToken));
        Check.Equal("Mi Monitor", upperToken);
    }

    /// <summary>Runs of whitespace inside and around the value are ignored.</summary>
    public static void WhitespaceIsIgnored()
    {
        Check.True(MonitorCapabilityModel.TryRead("model(  Model :  Mi   Monitor  )", out var model));
        Check.Equal("Mi Monitor", model);
    }

    /// <summary>Empty values and values without a parenthesised section are rejected.</summary>
    public static void EmptyOrMalformedSectionsAreRejected()
    {
        Check.False(MonitorCapabilityModel.TryRead("model()", out _));
        Check.False(MonitorCapabilityModel.TryRead("model(Model: )", out _));
        Check.False(MonitorCapabilityModel.TryRead("model Mi Monitor", out _));
        Check.False(MonitorCapabilityModel.TryRead("model(", out _));
        Check.False(MonitorCapabilityModel.TryRead(null, out _));
        Check.False(MonitorCapabilityModel.TryRead("   ", out _));
    }

    /// <summary>Windows placeholders are never accepted as a model.</summary>
    public static void PlaceholderValuesAreRejected()
    {
        Check.False(MonitorCapabilityModel.TryRead("model(Generic PnP Monitor)", out _));
        Check.False(MonitorCapabilityModel.TryRead("model(PnP Monitor)", out _));
        Check.False(MonitorCapabilityModel.TryRead("model(Generic Non-PnP Monitor)", out _));
    }

    /// <summary>A missing model section, or one that only carries a serial number, yields nothing.</summary>
    public static void MissingModelSectionYieldsNothing()
    {
        Check.False(MonitorCapabilityModel.TryRead("prot=ddc1;vcp(10 12 14);type=LCD", out var model));
        Check.Equal(string.Empty, model);
        Check.False(MonitorCapabilityModel.TryRead("serial(0x00000000)", out _));
    }

    /// <summary>Structure inside the value and oversized text are rejected, not scraped.</summary>
    public static void NestedOrOversizedValuesAreRejected()
    {
        Check.False(MonitorCapabilityModel.TryRead("model(Foo (bar))", out _));
        Check.False(MonitorCapabilityModel.TryRead("model(" + new string('X', 80) + ")", out _));
    }

    /// <summary>A word that merely starts with "model" is not the model section.</summary>
    public static void TokenMustBeAWholeWord()
    {
        Check.False(MonitorCapabilityModel.TryRead("modelx(Mi Monitor)", out _));
    }

    /// <summary>When the first section is unusable, a later valid one is used.</summary>
    public static void LaterValidSectionIsUsed()
    {
        Check.True(MonitorCapabilityModel.TryRead("model(Generic PnP Monitor);model(Model: Mi Monitor)", out var model));
        Check.Equal("Mi Monitor", model);
    }
}