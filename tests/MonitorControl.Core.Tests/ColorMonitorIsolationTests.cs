using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using MonitorControl.Core.Models;
using MonitorControl.Core.Services;

namespace MonitorControl.Core.Tests;

/// <summary>
/// Headless checks for the color-file monitor isolation primitives: identity token,
/// mcRG v2 provenance round-trip (and v1 rejection), generated filename scheme, and the
/// identity-keyed backup store. Pure Core logic only — no Windows color APIs.
/// </summary>
internal static class ColorMonitorIsolationTests
{
    private static readonly MonitorId MonitorA = new("eaebfa67-ad10-5240-91a2-803b9b4015ea");
    private static readonly MonitorId MonitorB = new("fd99a37c-5111-5db5-86a7-21707034d82b");
    private static readonly MonitorId SlotFallback = new(@"\\.\DISPLAY1|0|Some Slot Description");

    private static string TempDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "freeosd-isolation-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    /// <summary>Minimal structurally valid RGB monitor ICC (header + empty tag table).</summary>
    private static string WriteMinimalIcc(string directory, string fileName)
    {
        var bytes = new byte[256];
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(0, 4), 256);
        Encoding.ASCII.GetBytes("mntr", bytes.AsSpan(12, 4));
        Encoding.ASCII.GetBytes("RGB ", bytes.AsSpan(16, 4));
        Encoding.ASCII.GetBytes("XYZ ", bytes.AsSpan(20, 4));
        Encoding.ASCII.GetBytes("acsp", bytes.AsSpan(36, 4));
        var path = Path.Combine(directory, fileName);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    public static void Hash16IsDeterministicCaseInsensitiveAndSuffixSensitive()
    {
        var hash = MonitorColorIdentity.Hash16(MonitorA);
        Check.Equal(16, hash.Length);
        Check.Equal(hash, MonitorColorIdentity.Hash16(MonitorA));
        Check.Equal(hash, MonitorColorIdentity.Hash16(new MonitorId(MonitorA.Value.ToUpperInvariant())));
        Check.True(hash != MonitorColorIdentity.Hash16(MonitorB), "different monitors must hash differently");
        Check.True(hash != MonitorColorIdentity.Hash16(new MonitorId(MonitorA.Value + "+c1")),
            "co-present twin suffix is part of the identity token");
    }

    public static void VerifiabilityDistinguishesStableKeysFromSlots()
    {
        Check.True(MonitorColorIdentity.IsVerifiable(MonitorA));
        Check.True(MonitorColorIdentity.IsVerifiable(new MonitorId(MonitorA.Value + "+c2")));
        Check.False(MonitorColorIdentity.IsVerifiable(SlotFallback));
    }

    public static void MatchesOriginIsStrict()
    {
        var hashA = MonitorColorIdentity.Hash16(MonitorA);
        Check.True(MonitorColorIdentity.MatchesOrigin(hashA, MonitorA));
        Check.True(MonitorColorIdentity.MatchesOrigin(hashA.ToUpperInvariant(), MonitorA));
        Check.False(MonitorColorIdentity.MatchesOrigin(null, MonitorA), "unprovenanced (v1) files never match");
        Check.False(MonitorColorIdentity.MatchesOrigin(MonitorColorIdentity.Hash16(MonitorB), MonitorA));
    }

    public static async Task WriterInspectorRoundTripsOriginV2()
    {
        var directory = TempDirectory();
        try
        {
            var source = WriteMinimalIcc(directory, "base.icc");
            var destination = Path.Combine(directory, "generated.icc");
            var gains = new RgbGainAdjustment(80, 90, 110);

            IccRgbGainProfileWriter.Create(source, destination, gains, MonitorA);

            var inspection = IccProfileInspector.Inspect(destination);
            Check.Equal(gains, inspection.RgbGainAdjustment);
            Check.Equal(MonitorColorIdentity.Hash16(MonitorA), inspection.RgbGainOriginIdentityHash);

            await Task.CompletedTask;
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    public static void InspectorRejectsV1Metadata()
    {
        var directory = TempDirectory();
        try
        {
            var source = WriteMinimalIcc(directory, "base.icc");
            var destination = Path.Combine(directory, "generated.icc");
            IccRgbGainProfileWriter.Create(source, destination, new RgbGainAdjustment(80, 90, 110), MonitorA);

            // Rewrite the mcRG tag header to the legacy 16-byte size: a v1-shaped tag must
            // yield neither gains nor provenance (no compatibility adoption anymore).
            var bytes = File.ReadAllBytes(destination);
            var tagCount = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(128, 4));
            var patched = false;
            for (var i = 0; i < tagCount; i++)
            {
                var entry = 132 + i * 12;
                if (Encoding.ASCII.GetString(bytes.AsSpan(entry, 4)) == "mcRG")
                {
                    BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(entry + 8, 4), 16);
                    patched = true;
                }
            }
            Check.True(patched, "generated file must contain an mcRG tag");
            File.WriteAllBytes(destination, bytes);

            var inspection = IccProfileInspector.Inspect(destination);
            Check.True(inspection.RgbGainAdjustment is null);
            Check.True(inspection.RgbGainOriginIdentityHash is null);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    public static void GeneratedFilenameScheme()
    {
        var hashA = MonitorColorIdentity.Hash16(MonitorA);
        var hashB = MonitorColorIdentity.Hash16(MonitorB);
        var gains = new RgbGainAdjustment(80, 90, 110);

        var defaultName = GeneratedRgbProfileFileName.DefaultName(hashA, "0123456789ABCDEFextra", gains);
        Check.Equal($"MonitorControl-RGB-{hashA}-0123456789abcdef-80-90-110.icm", defaultName);
        Check.True(GeneratedRgbProfileFileName.IsGeneratedFor(defaultName, hashA));
        Check.False(GeneratedRgbProfileFileName.IsGeneratedFor(defaultName, hashB));

        // Custom names gain the identity segment; normalization is idempotent.
        var custom = GeneratedRgbProfileFileName.NormalizeCustom("My Cal.icc", hashA);
        Check.Equal($"MonitorControl-RGB-{hashA}-My Cal.icc", custom);
        Check.Equal(custom, GeneratedRgbProfileFileName.NormalizeCustom(custom, hashA));

        // Another monitor's segment is replaced, not kept.
        var foreign = GeneratedRgbProfileFileName.NormalizeCustom($"MonitorControl-RGB-{hashB}-My Cal.icc", hashA);
        Check.Equal($"MonitorControl-RGB-{hashA}-My Cal.icc", foreign);

        Check.Throws<ArgumentException>(() => GeneratedRgbProfileFileName.NormalizeCustom("bad/name.icc", hashA));
        Check.Throws<ArgumentException>(() => GeneratedRgbProfileFileName.NormalizeCustom("name.png", hashA));
    }

    public static async Task BackupStoreKeysByIdentity()
    {
        var directory = TempDirectory();
        try
        {
            var path = Path.Combine(directory, "color-profile-backups.v2.json");
            var store = new ColorProfileBackupStore(path);
            Check.Equal(0, (await store.LoadAsync()).Count);

            var backups = new Dictionary<string, ColorProfileBackup>
            {
                [MonitorA.Value] = new ColorProfileBackup(1, @"C:\color\a-original.icc", [@"C:\color\a-original.icc"]),
                [MonitorB.Value] = new ColorProfileBackup(1, @"C:\color\b-original.icc", [@"C:\color\b-original.icc"])
            };
            await store.SaveAsync(backups);

            var loaded = await new ColorProfileBackupStore(path).LoadAsync();
            Check.Equal(2, loaded.Count);
            Check.Equal(@"C:\color\a-original.icc", loaded[MonitorA.Value].OriginalProfilePath);
            Check.Equal(@"C:\color\b-original.icc", loaded[MonitorB.Value.ToUpperInvariant()].OriginalProfilePath);

            // A damaged store loads empty instead of throwing (page must stay usable).
            await File.WriteAllTextAsync(path, "{not json");
            Check.Equal(0, (await store.LoadAsync()).Count);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    public static void DisplayColorTargetFromDescriptor()
    {
        var monitor = new MonitorDescriptor(MonitorA, "DELL U2415", ConnectionDescription: @"\\.\DISPLAY1");
        var target = DisplayColorTarget.FromDescriptor(monitor);
        Check.True(target is not null);
        Check.Equal(MonitorA, target.Value.Id);
        Check.Equal(@"\\.\DISPLAY1", target.Value.DisplayName);

        Check.True(DisplayColorTarget.FromDescriptor(new MonitorDescriptor(MonitorA, "X")) is null);
        Check.True(DisplayColorTarget.FromDescriptor(null) is null);
    }
}
