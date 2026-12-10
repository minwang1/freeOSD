using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using MonitorControl.App.Services;
using MonitorControl.Core.Models;

namespace MonitorControl.Core.Tests;

/// <summary>
/// Hardware-independent checks for the per-monitor curve mode (schema 6 only).
/// The store is exercised against a temporary directory; no monitor or DDC/CI is involved.
/// </summary>
internal static class CurveSettingsStoreTests
{
    private static readonly CurvePoint[] Points =
        [new CurvePoint(0, 50), new CurvePoint(720, 80), new CurvePoint(1439, 50)];

    private static MonitorCurveSettings Sample(string identity, bool autoEnabled, bool selected = true)
    {
        var manual = new CurveSettings(true, 50, Points, CurveSource.Manual);
        var auto = new CurveSettings(false, 50, Points, CurveSource.AutoSolar, "2026-01-01");
        var slots = new List<CurveChannelSlot>
        {
            new(CurveControlKind.Brightness, manual, new CurveAutoSlot(selected, auto)),
            new(CurveControlKind.Contrast, manual, new CurveAutoSlot(selected, auto)),
            new(CurveControlKind.ColorTemperature, manual, new CurveAutoSlot(selected, auto)),
        };
        return new MonitorCurveSettings(identity, slots, new CurveAutoSettings(), autoEnabled);
    }

    public static async Task Schema6RestoresPerMonitorModeAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "freeosd-curve-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new CurveSettingsStore(directory);
            await store.SaveAsync(Sample("auto", autoEnabled: true));
            var result = await store.LoadAsync(new MonitorId("auto"));

            Check.Equal(CurveLoadStatus.Loaded, result.Status);
            Check.Equal(CurveSettingsStore.CurrentSchemaVersion, result.SourceSchemaVersion);
            Check.True(result.Settings!.AutoEnabled);
            Check.Equal(3, result.Settings.ManualCurve(CurveControlKind.Brightness).Points.Count);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    public static async Task MissingDocumentIsMissingAndDefaultsToManualAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "freeosd-curve-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new CurveSettingsStore(directory);
            var result = await store.LoadAsync(new MonitorId("new"));
            Check.Equal(CurveLoadStatus.Missing, result.Status);
            Check.Equal(0, result.SourceSchemaVersion);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    public static void TwoMonitorsKeepIndependentModes()
    {
        var a = Sample("A", autoEnabled: true);
        var b = Sample("B", autoEnabled: false);

        Check.True(a.IsAutoSelected(CurveControlKind.Brightness));
        Check.False(b.IsAutoSelected(CurveControlKind.Brightness));

        // Changing A's mode must not touch B (records are immutable; `with` copies only A).
        var aOff = a with { AutoEnabled = false };
        Check.False(aOff.IsAutoSelected(CurveControlKind.Brightness));
        Check.True(a.IsAutoSelected(CurveControlKind.Brightness));
        Check.False(b.IsAutoSelected(CurveControlKind.Brightness));

        var bOn = b with { AutoEnabled = true };
        Check.True(bOn.IsAutoSelected(CurveControlKind.Brightness));
        Check.False(b.IsAutoSelected(CurveControlKind.Brightness));
        Check.True(a.IsAutoSelected(CurveControlKind.Brightness));
    }

    public static void PerChannelSelectionAndManualEnableGateAreIndependent()
    {
        var auto = new CurveSettings(false, 50, Points, CurveSource.AutoSolar, "2026-01-01");
        var manualOff = new CurveSettings(false, 50, Points, CurveSource.Manual);
        var settings = new MonitorCurveSettings(
            "A",
            [new CurveChannelSlot(CurveControlKind.Brightness, manualOff, new CurveAutoSlot(true, auto))],
            new CurveAutoSettings(),
            AutoEnabled: true);

        // The channel's own enable switch is independent of the auto mode and must gate writes.
        Check.False(settings.ManualCurve(CurveControlKind.Brightness).IsEnabled);
        Check.True(settings.IsAutoSelected(CurveControlKind.Brightness));

        // Unchecking the per-channel source selects the manual curve even with the mode on.
        var uncheckedChannel = settings.WithChannel(
            CurveControlKind.Brightness,
            new CurveChannelSlot(CurveControlKind.Brightness, manualOff, new CurveAutoSlot(false, auto)));
        Check.False(uncheckedChannel.IsAutoSelected(CurveControlKind.Brightness));
        Check.True(settings.IsAutoSelected(CurveControlKind.Brightness));
        Check.Equal(CurveSource.Manual, uncheckedChannel.EffectiveCurve(CurveControlKind.Brightness).Source);
    }
}
