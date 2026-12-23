using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using MonitorControl.Core.Models;
using MonitorControl.Core.Services;
using MonitorControl.Platform.Windows;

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
        Check.Equal($"{hashA}-0123456789abcdef-80-90-110.icm", defaultName);
        Check.False(defaultName.StartsWith("MonitorControl-", StringComparison.Ordinal));
        Check.True(GeneratedRgbProfileFileName.IsGeneratedFor(defaultName, hashA));
        Check.False(GeneratedRgbProfileFileName.IsGeneratedFor(defaultName, hashB));

        // User-chosen names are kept exactly as typed — no identity segment or other text is appended.
        Check.Equal("My Cal.icc", GeneratedRgbProfileFileName.NormalizeFileName("  My Cal.icc  "));
        Check.Equal("save.icm", GeneratedRgbProfileFileName.NormalizeFileName("save"));
        Check.Equal("dell RGB.icm", GeneratedRgbProfileFileName.NormalizeFileName("dell RGB.icm"));
        Check.Equal($"MonitorControl-RGB-{hashB}-My Cal.icc",
            GeneratedRgbProfileFileName.NormalizeFileName($"MonitorControl-RGB-{hashB}-My Cal.icc"));
        Check.Throws<ArgumentException>(() => GeneratedRgbProfileFileName.NormalizeFileName("bad/name.icc"));
        Check.Throws<ArgumentException>(() => GeneratedRgbProfileFileName.NormalizeFileName("name.png"));
        Check.Throws<ArgumentException>(() => GeneratedRgbProfileFileName.NormalizeFileName("   "));

        // Duplicate names get the first free numeric suffix: save.icc, save1.icc → save2.icc.
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "save.icc", "save1.icc" };
        Check.Equal("save2.icc", GeneratedRgbProfileFileName.ResolveUniqueFileName("save.icc", existing.Contains));
        Check.Equal("fresh.icc", GeneratedRgbProfileFileName.ResolveUniqueFileName("fresh.icc", existing.Contains));
        existing.Add("save2.icc");
        Check.Equal("save3.icc", GeneratedRgbProfileFileName.ResolveUniqueFileName("save.icc", existing.Contains));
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

            // A damaged store must throw, never masquerade as empty (an empty load followed
            // by a save would overwrite every other monitor's backup with one entry).
            await File.WriteAllTextAsync(path, "{not json");
            await Check.ThrowsAsync<InvalidDataException>(() => store.LoadAsync());
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    public static async Task BackupStoreRejectsDamagedFiles()
    {
        var directory = TempDirectory();
        try
        {
            var path = Path.Combine(directory, "color-profile-backups.v2.json");
            var store = new ColorProfileBackupStore(path);

            // Case-duplicate keys (hand-damaged JSON) are corruption, not an empty store.
            await File.WriteAllTextAsync(path,
                "{\"some-id\":{\"Scope\":1,\"OriginalProfilePath\":\"C:/a.icc\",\"OriginalAssociatedProfiles\":[]}," +
                "\"SOME-ID\":{\"Scope\":1,\"OriginalProfilePath\":\"C:/b.icc\",\"OriginalAssociatedProfiles\":[]}}");
            await Check.ThrowsAsync<InvalidDataException>(() => store.LoadAsync());

            // Null entries are dropped instead of crashing later callers.
            await File.WriteAllTextAsync(path, "{\"some-id\":null}");
            Check.Equal(0, (await store.LoadAsync()).Count);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    public static void CandidateChoicePrefersExactKeyAndToleratesMissingEnumeration()
    {
        var targetA = new DisplayColorTarget(MonitorA, @"\\.\DISPLAY1");
        (string GdiName, string? StableKey)[] CloneCandidates =
        [
            (@"\\.\DISPLAY1", MonitorA.Value),
            (@"\\.\DISPLAY1", MonitorB.Value)
        ];
        // Cloned topology: each physical panel has its own key; exact match picks the right one.
        Check.Equal(1, WindowsDisplayColorProfileService.ChooseCandidateIndex(
            new DisplayColorTarget(MonitorB, @"\\.\DISPLAY1"), CloneCandidates));
        Check.Equal(0, WindowsDisplayColorProfileService.ChooseCandidateIndex(targetA, CloneCandidates));

        // Transient enumeration miss: single candidate, no key computed this round → route by name.
        (string GdiName, string? StableKey)[] Unidentified = [(@"\\.\DISPLAY1", null)];
        Check.Equal(0, WindowsDisplayColorProfileService.ChooseCandidateIndex(targetA, Unidentified));

        // A candidate positively identified as a different monitor is a genuine mismatch.
        (string GdiName, string? StableKey)[] Foreign = [(@"\\.\DISPLAY1", MonitorB.Value)];
        Check.Throws<InvalidOperationException>(() => WindowsDisplayColorProfileService.ChooseCandidateIndex(targetA, Foreign));

        // Slot-fallback identity routes to the unique candidate.
        (string GdiName, string? StableKey)[] OneForeign = [(@"\\.\DISPLAY1", MonitorB.Value)];
        Check.Equal(0, WindowsDisplayColorProfileService.ChooseCandidateIndex(
            new DisplayColorTarget(SlotFallback, @"\\.\DISPLAY1"), OneForeign));

        // No candidate at all throws.
        Check.Throws<InvalidOperationException>(() => WindowsDisplayColorProfileService.ChooseCandidateIndex(
            targetA, Array.Empty<(string GdiName, string? StableKey)>()));
    }

    public static void StableKeyJoinUsesTargetSideIdentity()
    {
        // Two cloned paths share GDI name and adapter but target different panels; the join
        // must key on target id, not on the (shared) source.
        TargetKeyInputs Entry(uint targetId, string keyMarker) => new(
            @"\\.\DISPLAY1", null, null, null, null, null, null, null, "AAAA0001:00000001", targetId, 0);
        var keyed = new (TargetKeyInputs Inputs, string StableKey)[]
        {
            (Entry(5, "a"), MonitorA.Value),
            (Entry(9, "b"), MonitorB.Value)
        };

        Check.Equal(MonitorA.Value, WindowsDisplayColorProfileService.FindStableKey(@"\\.\DISPLAY1", "AAAA0001:00000001", 5, keyed));
        Check.Equal(MonitorB.Value, WindowsDisplayColorProfileService.FindStableKey(@"\\.\DISPLAY1", "AAAA0001:00000001", 9, keyed));
        Check.True(WindowsDisplayColorProfileService.FindStableKey(@"\\.\DISPLAY1", "AAAA0001:00000001", 7, keyed) is null);
    }

    public static void GeneratedOriginGateFailsClosed()
    {
        var directory = TempDirectory();
        try
        {
            var targetA = new DisplayColorTarget(MonitorA, @"\\.\DISPLAY1");
            var source = WriteMinimalIcc(directory, "base.icc");

            // Own-origin v2 file passes.
            var own = Path.Combine(directory, "own.icc");
            IccRgbGainProfileWriter.Create(source, own, new RgbGainAdjustment(80, 90, 110), MonitorA);
            WindowsDisplayColorProfileService.EnsureGeneratedProfileOrigin(own, targetA);

            // Foreign-origin v2 file is refused.
            var foreign = Path.Combine(directory, "foreign.icc");
            IccRgbGainProfileWriter.Create(source, foreign, new RgbGainAdjustment(80, 90, 110), MonitorB);
            Check.Throws<InvalidOperationException>(() =>
                WindowsDisplayColorProfileService.EnsureGeneratedProfileOrigin(foreign, targetA));

            // Stripped-metadata copy (mcRG shrunk to v1 shape, generated-looking name) is refused.
            var stripped = Path.Combine(directory, "MonitorControl-RGB-stripped.icc");
            File.Copy(own, stripped);
            var bytes = File.ReadAllBytes(stripped);
            var tagCount = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(128, 4));
            for (var i = 0; i < tagCount; i++)
            {
                var entry = 132 + i * 12;
                if (Encoding.ASCII.GetString(bytes.AsSpan(entry, 4)) == "mcRG")
                    BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(entry + 8, 4), 16);
            }
            File.WriteAllBytes(stripped, bytes);
            Check.Throws<InvalidOperationException>(() =>
                WindowsDisplayColorProfileService.EnsureGeneratedProfileOrigin(stripped, targetA));

            // Unreadable file with a generated-looking name fails closed; a plain unreadable
            // user file passes the gate (and fails later at its own validation).
            var garbageGenerated = Path.Combine(directory, "MonitorControl-RGB-garbage.icc");
            File.WriteAllBytes(garbageGenerated, [1, 2, 3]);
            Check.Throws<InvalidOperationException>(() =>
                WindowsDisplayColorProfileService.EnsureGeneratedProfileOrigin(garbageGenerated, targetA));
            var garbagePlain = Path.Combine(directory, "user.icc");
            File.WriteAllBytes(garbagePlain, [1, 2, 3]);
            WindowsDisplayColorProfileService.EnsureGeneratedProfileOrigin(garbagePlain, targetA);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    /// <summary>Patches a generated file's mcRG tag size down to the legacy v1 shape (16 bytes).</summary>
    private static void StripToLegacyV1(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var tagCount = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(128, 4));
        for (var i = 0; i < tagCount; i++)
        {
            var entry = 132 + i * 12;
            if (Encoding.ASCII.GetString(bytes.AsSpan(entry, 4)) == "mcRG")
                BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(entry + 8, 4), 16);
        }
        File.WriteAllBytes(path, bytes);
    }

    public static void BaseGateAllowsLegacyActiveBaseButRefusesForeign()
    {
        var directory = TempDirectory();
        try
        {
            var targetA = new DisplayColorTarget(MonitorA, @"\\.\DISPLAY1");
            var source = WriteMinimalIcc(directory, "base.icc");

            // Legacy v1 file that IS the current active profile: allowed as adjustment base.
            var legacyActive = Path.Combine(directory, "MonitorControl-RGB-legacy.icc");
            IccRgbGainProfileWriter.Create(source, legacyActive, new RgbGainAdjustment(80, 90, 110), MonitorA);
            StripToLegacyV1(legacyActive);
            WindowsDisplayColorProfileService.EnsureBaseProfileOrigin(legacyActive, legacyActive, targetA);

            // Same legacy file arriving via a backup record (not the current active) is refused.
            var otherActive = Path.Combine(directory, "plain.icc");
            File.Copy(source, otherActive);
            Check.Throws<InvalidOperationException>(() =>
                WindowsDisplayColorProfileService.EnsureBaseProfileOrigin(legacyActive, otherActive, targetA));

            // Positively foreign v2 base is refused even when it is the current active profile.
            var foreignActive = Path.Combine(directory, "MonitorControl-RGB-foreign.icc");
            IccRgbGainProfileWriter.Create(source, foreignActive, new RgbGainAdjustment(80, 90, 110), MonitorB);
            Check.Throws<InvalidOperationException>(() =>
                WindowsDisplayColorProfileService.EnsureBaseProfileOrigin(foreignActive, foreignActive, targetA));

            // Own v2 active base passes; plain profiles pass anywhere.
            var ownActive = Path.Combine(directory, "MonitorControl-RGB-own.icc");
            IccRgbGainProfileWriter.Create(source, ownActive, new RgbGainAdjustment(80, 90, 110), MonitorA);
            WindowsDisplayColorProfileService.EnsureBaseProfileOrigin(ownActive, ownActive, targetA);
            WindowsDisplayColorProfileService.EnsureBaseProfileOrigin(otherActive, foreignActive, targetA);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    public static void DeletableGeneratedProfileValidation()
    {
        var directory = TempDirectory();
        try
        {
            var targetA = new DisplayColorTarget(MonitorA, @"\\.\DISPLAY1");
            var source = WriteMinimalIcc(directory, "base.icc");

            var own = Path.Combine(directory, "MonitorControl-RGB-own.icc");
            IccRgbGainProfileWriter.Create(source, own, new RgbGainAdjustment(80, 90, 110), MonitorA);
            var ownGains = WindowsDisplayColorProfileService.ValidateDeletableGeneratedProfile(
                IccProfileInspector.Inspect(own), Path.GetFileName(own), targetA);
            Check.Equal(new RgbGainAdjustment(80, 90, 110), ownGains);

            var foreign = Path.Combine(directory, "MonitorControl-RGB-foreign.icc");
            IccRgbGainProfileWriter.Create(source, foreign, new RgbGainAdjustment(80, 90, 110), MonitorB);
            Check.Throws<InvalidOperationException>(() =>
                WindowsDisplayColorProfileService.ValidateDeletableGeneratedProfile(
                    IccProfileInspector.Inspect(foreign), Path.GetFileName(foreign), targetA));

            // Legacy v1 generated file: deletable as cleanup (null gains; association and
            // protection guards in the caller still apply).
            var legacy = Path.Combine(directory, "MonitorControl-RGB-legacy.icc");
            IccRgbGainProfileWriter.Create(source, legacy, new RgbGainAdjustment(80, 90, 110), MonitorA);
            StripToLegacyV1(legacy);
            Check.True(WindowsDisplayColorProfileService.ValidateDeletableGeneratedProfile(
                IccProfileInspector.Inspect(legacy), Path.GetFileName(legacy), targetA) is null);

            // A plain imported profile (no metadata at all) is deletable as cleanup too;
            // the caller's association/protection/activity guards still apply.
            Check.True(WindowsDisplayColorProfileService.ValidateDeletableGeneratedProfile(
                IccProfileInspector.Inspect(source), Path.GetFileName(source), targetA) is null);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    public static void CanAcceptBaseRejectsUnusableProfiles()
    {
        var directory = TempDirectory();
        try
        {
            var source = WriteMinimalIcc(directory, "base.icc");
            var withMhc2 = Path.Combine(directory, "mhc2.icc");
            IccRgbGainProfileWriter.Create(source, withMhc2, new RgbGainAdjustment(100, 100, 100), MonitorA);
            // Minimal fixture has no MHC2 tag; fabricate the rejection via a synthesized
            // inspection record instead of a file: formula VCGT and MHC2-tagged profiles.
            var formula = new IccProfileInspection(
                source, 256, "Monitor (mntr)", "RGB", "XYZ", "", "", [],
                new IccVcgtSummary("Formula", 3, 0, 0, true, null), null, null);
            Check.False(IccRgbGainProfileWriter.CanAcceptBase(formula));
            var mhc2 = new IccProfileInspection(
                source, 256, "Monitor (mntr)", "RGB", "XYZ", "", "",
                [new IccProfileTag("MHC2", 132, 36)], null, null, null);
            Check.False(IccRgbGainProfileWriter.CanAcceptBase(mhc2));
            Check.True(IccRgbGainProfileWriter.CanAcceptBase(IccProfileInspector.Inspect(source)));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    public static void BaseCandidateFilterAcceptsOwnAndPlainRejectsForeign()
    {
        var directory = TempDirectory();
        try
        {
            var source = WriteMinimalIcc(directory, "sRGB.icc");
            var plain = IccProfileInspector.Inspect(source);
            Check.True(WindowsDisplayColorProfileService.IsUsableBaseCandidate(plain, "sRGB.icc", MonitorA),
                "plain system-style profile must be a usable base candidate");

            var spac = new IccProfileInspection(
                source, 256, "Color space (spac)", "RGB", "XYZ", "", "", [], null, null, null);
            Check.False(WindowsDisplayColorProfileService.IsUsableBaseCandidate(spac, "preference.icc", MonitorA),
                "spac-class profiles can never be derivation bases");

            var hashA = MonitorColorIdentity.Hash16(MonitorA);
            var hashB = MonitorColorIdentity.Hash16(MonitorB);
            var gains = new RgbGainAdjustment(100, 100, 100);

            var foreignName = GeneratedRgbProfileFileName.DefaultName(hashB, "0123456789abcdef", gains);
            var foreignPath = Path.Combine(directory, foreignName);
            IccRgbGainProfileWriter.Create(source, foreignPath, gains, MonitorB);
            var foreign = IccProfileInspector.Inspect(foreignPath);
            Check.False(WindowsDisplayColorProfileService.IsUsableBaseCandidate(foreign, foreignName, MonitorA),
                "another monitor's generated profile must not be offered as this monitor's base");
            Check.True(WindowsDisplayColorProfileService.IsUsableBaseCandidate(foreign, foreignName, MonitorB),
                "the owning monitor may pick its own generated profile");

            var ownName = $"custom-{hashA}.icm";
            var ownPath = Path.Combine(directory, ownName);
            IccRgbGainProfileWriter.Create(source, ownPath, gains, MonitorA);
            Check.True(WindowsDisplayColorProfileService.IsUsableBaseCandidate(IccProfileInspector.Inspect(ownPath), ownName, MonitorA),
                "own custom-named generated profile must be usable");

            Check.False(WindowsDisplayColorProfileService.IsUsableBaseCandidate(plain, $"x-{hashB}.icm", MonitorA),
                "a foreign generated-looking filename must be excluded even without origin metadata");
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    public static void LocalGeneratedProfilesMergeIntoListing()
    {
        var directory = TempDirectory();
        try
        {
            var hashA = MonitorColorIdentity.Hash16(MonitorA);
            var hashB = MonitorColorIdentity.Hash16(MonitorB);
            var localDir = Path.Combine(directory, "GeneratedProfiles", hashA);
            var colorDir = Path.Combine(directory, "color");
            Directory.CreateDirectory(localDir);
            Directory.CreateDirectory(colorDir);

            // Own files in the identity subdir and the color dir; foreign and synthetic-base files must stay out.
            // A plain user-imported name (no identity segment) in the local folder must be included:
            // imports copy their original filename into the folder.
            File.WriteAllBytes(Path.Combine(localDir, $"mine-{hashA}.icm"), [1]);
            File.WriteAllBytes(Path.Combine(localDir, "imported.icc"), [1]);
            File.WriteAllBytes(Path.Combine(localDir, $"other-{hashB}.icm"), [1]);
            File.WriteAllBytes(Path.Combine(localDir, "system-srgb-base.icc"), [1]);
            File.WriteAllBytes(Path.Combine(colorDir, $"MonitorControl-RGB-{hashA}-100-100-100.icm"), [1]);
            File.WriteAllBytes(Path.Combine(colorDir, $"MonitorControl-RGB-{hashB}-100-100-100.icm"), [1]);
            File.WriteAllBytes(Path.Combine(colorDir, "sRGB2014.icc"), [1]);

            var wcsActive = Path.Combine(colorDir, $"MonitorControl-RGB-{hashA}-100-100-100.icm");
            var wcsProfiles = new List<DisplayColorProfile>
            {
                new("wcs-entry", wcsActive, true)
            };

            var merged = WindowsDisplayColorProfileService.MergeLocalGeneratedProfiles(
                wcsProfiles, wcsActive, localDir, colorDir, hashA);

            // WCS entry deduped against the color-dir copy; local own + plain imported files added; foreign/synthetic/stock stay out.
            Check.Equal(3, merged.Count);
            Check.True(merged.Any(p => p.Path.EndsWith($"mine-{hashA}.icm", StringComparison.OrdinalIgnoreCase)));
            Check.True(merged.Any(p => p.Path.EndsWith("imported.icc", StringComparison.OrdinalIgnoreCase)));
            Check.True(merged.Any(p => p.Path == wcsActive && p.IsDefault));
            Check.False(merged.Any(p => p.Path.Contains(hashB, StringComparison.OrdinalIgnoreCase)));
            Check.False(merged.Any(p => p.Path.Contains("system-srgb-base", StringComparison.OrdinalIgnoreCase)));
            Check.False(merged.Any(p => p.Path.Contains("sRGB2014", StringComparison.OrdinalIgnoreCase)));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    public static void LocalListingMarksActiveByFileName()
    {
        var directory = TempDirectory();
        try
        {
            var hashA = MonitorColorIdentity.Hash16(MonitorA);
            var localDir = Path.Combine(directory, "GeneratedProfiles", hashA);
            var colorDir = Path.Combine(directory, "color");
            Directory.CreateDirectory(localDir);
            Directory.CreateDirectory(colorDir);
            File.WriteAllBytes(Path.Combine(localDir, "active.icm"), [1]);
            File.WriteAllBytes(Path.Combine(localDir, "other.icm"), [1]);
            // WCS reports the installed COLOR-directory path; the listing holds the local copy.
            var installedActive = Path.Combine(colorDir, "active.icm");
            File.WriteAllBytes(installedActive, [1]);

            var merged = WindowsDisplayColorProfileService.MergeLocalGeneratedProfiles(
                new List<DisplayColorProfile>(), installedActive, localDir, null, hashA);

            Check.Equal(2, merged.Count);
            Check.True(merged.First(p => p.Path.EndsWith("active.icm", StringComparison.OrdinalIgnoreCase)).IsDefault,
                "local-folder entry whose filename matches the active installed profile must be marked default");
            Check.False(merged.First(p => p.Path.EndsWith("other.icm", StringComparison.OrdinalIgnoreCase)).IsDefault);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    public static void VcgtRampParsingMatchesWriterOutput()
    {
        var directory = TempDirectory();
        try
        {
            var source = WriteMinimalIcc(directory, "base.icc");
            var generated = Path.Combine(directory, "generated.icc");
            var gains = new RgbGainAdjustment(80, 90, 110);
            IccRgbGainProfileWriter.Create(source, generated, gains, MonitorA);

            var ramp = WindowsDisplayColorProfileService.TryReadVcgtRamp(generated);
            Check.True(ramp is not null && ramp.Length == 768);
            // No source vcgt in the minimal base: expected ramp is identity scaled by gains.
            Check.Equal((ushort)52428, ramp![255]);   // red 1.0 * 0.80
            Check.Equal((ushort)58982, ramp[511]);    // green 1.0 * 0.90 (away-from-zero midpoint)
            Check.Equal((ushort)65535, ramp[767]);    // blue 1.0 * 1.10 clamped
            Check.True(ramp[128] < ramp[255], "ramp must be monotonic within a channel");
            Check.True(WindowsDisplayColorProfileService.TryReadVcgtRamp(source) is null, "base without vcgt parses as null");
            Check.True(WindowsDisplayColorProfileService.TryReadVcgtRamp(Path.Combine(directory, "missing.icc")) is null);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    /// <summary>Minimal mntr ICC carrying one fake LUT tag (A2B0), for writer stripping tests.</summary>
    private static string WriteIccWithLutTag(string directory)
    {
        var bytes = new byte[256];
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(0, 4), 256);
        Encoding.ASCII.GetBytes("mntr", bytes.AsSpan(12, 4));
        Encoding.ASCII.GetBytes("RGB ", bytes.AsSpan(16, 4));
        Encoding.ASCII.GetBytes("Lab ", bytes.AsSpan(20, 4));
        Encoding.ASCII.GetBytes("acsp", bytes.AsSpan(36, 4));
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(128, 4), 1);
        Encoding.ASCII.GetBytes("A2B0", bytes.AsSpan(132, 4));
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(136, 4), 144);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(140, 4), 16);
        var path = Path.Combine(directory, "lut-base.icc");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    public static void WriterStripsLutTagsAndInjectsMissingTrcs()
    {
        var directory = TempDirectory();
        try
        {
            var source = WriteIccWithLutTag(directory);
            var destination = Path.Combine(directory, "generated.icc");
            IccRgbGainProfileWriter.Create(source, destination, new RgbGainAdjustment(80, 90, 110), MonitorA);

            var inspection = IccProfileInspector.Inspect(destination);
            Check.False(inspection.Tags.Any(tag => tag.Signature.StartsWith("A2B", StringComparison.Ordinal)),
                "LUT transform tags must be stripped so Windows loads the vcgt curves");
            Check.Equal("XYZ", inspection.ConnectionSpace);
            Check.True(inspection.Tags.Any(tag => tag.Signature == "rTRC") &&
                       inspection.Tags.Any(tag => tag.Signature == "gTRC") &&
                       inspection.Tags.Any(tag => tag.Signature == "bTRC"),
                "missing TRC trio must be injected");
            Check.Equal(new RgbGainAdjustment(80, 90, 110), inspection.RgbGainAdjustment);
            Check.Equal(MonitorColorIdentity.Hash16(MonitorA), inspection.RgbGainOriginIdentityHash);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    public static void SelfLoadGammaRampFailsSoftForUnknownDisplay()
    {
        // Diagnostic path must never throw: an unknown display (or non-Windows host) yields false.
        Check.False(WindowsDisplayColorProfileService.TrySetGammaRamp("nonexistent-display-xyz", new ushort[768]));
    }

    public static void CopyProfileToLocalFolderCopiesAndRefusesConflicts()
    {
        var directory = TempDirectory();
        try
        {
            var source = Path.Combine(directory, "external.icc");
            File.WriteAllBytes(source, [1, 2, 3]);
            var localDir = Path.Combine(directory, "GeneratedProfiles", "hash");
            Directory.CreateDirectory(localDir);

            var copied = WindowsDisplayColorProfileService.CopyProfileToLocalFolder(source, localDir);
            Check.Equal(Path.Combine(localDir, "external.icc"), copied);
            Check.True(File.Exists(copied));

            // Same content again: idempotent reuse.
            Check.Equal(copied, WindowsDisplayColorProfileService.CopyProfileToLocalFolder(source, localDir));

            // Different content under the same name: refused, original copy untouched.
            var conflicting = Path.Combine(directory, "other");
            Directory.CreateDirectory(conflicting);
            var conflictSource = Path.Combine(conflicting, "external.icc");
            File.WriteAllBytes(conflictSource, [9, 9, 9]);
            Check.Throws<IOException>(() => WindowsDisplayColorProfileService.CopyProfileToLocalFolder(conflictSource, localDir));
            Check.Equal((byte)1, File.ReadAllBytes(copied)[0]);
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
