using MonitorControl.Core.Models;

namespace MonitorControl.Core.Services;

/// <summary>
/// Naming scheme for freeOSD-generated RGB profiles. Every generated filename carries the
/// owning monitor's <see cref="MonitorColorIdentity.Hash16"/> segment, so files for different
/// monitors can never collide in the shared Windows COLOR directory (and a file's owner is
/// visible from its name alone). Default names START with the identity segment (no product
/// prefix — the save dialog's default name belongs to the monitor, not the app brand);
/// legacy prefixed names are still recognized when reading. User-chosen names are kept
/// as typed (no identity segment appended); duplicates are resolved by a numeric suffix
/// (save.icc, save1.icc → save2.icc).</summary>
public static class GeneratedRgbProfileFileName
{
    public const string Prefix = "MonitorControl-RGB-";

    public static string DefaultName(string identityHash16, string baseContentHash16, RgbGainAdjustment gains)
    {
        ValidateHash16(identityHash16, nameof(identityHash16));
        ArgumentNullException.ThrowIfNull(gains);
        gains.Validate();
        if (string.IsNullOrWhiteSpace(baseContentHash16) || baseContentHash16.Length < 16)
            throw new ArgumentException("The base profile content hash must have at least 16 characters.", nameof(baseContentHash16));
        return $"{identityHash16.ToLowerInvariant()}-{baseContentHash16[..16].ToLowerInvariant()}-{gains.RedPercent}-{gains.GreenPercent}-{gains.BluePercent}.icm";
    }

    /// <summary>
    /// Validates a user-chosen file name and returns it trimmed with a normalized extension
    /// (.icm when no extension was typed; only .icm/.icc are accepted). The user's name is
    /// kept exactly as typed — no identity segment or other text is appended (isolation is
    /// carried by the mcRG origin token and the per-monitor folder, not the filename).
    /// </summary>
    public static string NormalizeFileName(string fileName)
    {
        // Exception messages are the localization keys (the UI translates exception.Message
        // verbatim), so they carry no parameter-name suffix and blank input uses the same
        // message as other invalid names.
        var normalized = (fileName ?? string.Empty).Trim();
        if (normalized.Length == 0 || Path.GetFileName(normalized) != normalized || normalized.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("Enter a valid file name without a folder path.");
        if (string.IsNullOrEmpty(Path.GetExtension(normalized))) normalized += ".icm";
        var extension = Path.GetExtension(normalized);
        if (!extension.Equals(".icm", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".icc", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("RGB profile file names must use the .icm or .icc extension.");
        return normalized;
    }

    /// <summary>
    /// Returns <paramref name="fileName"/> when free, otherwise appends the first numeric
    /// suffix that makes it free: existing save.icc and save1.icc yield save2.icc.
    /// </summary>
    public static string ResolveUniqueFileName(string fileName, Func<string, bool> exists)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(exists);
        if (!exists(fileName)) return fileName;
        var extension = Path.GetExtension(fileName);
        var stem = Path.GetFileNameWithoutExtension(fileName);
        for (var index = 1; index <= 100000; index++)
        {
            var candidate = $"{stem}{index}{extension}";
            if (!exists(candidate)) return candidate;
        }
        throw new IOException($"Could not find a free file name for '{fileName}'.");
    }

    /// <summary>
    /// True when the filename carries exactly this monitor's identity segment — either the
    /// canonical prefixed shape or the custom-name shape (segment before the extension).
    /// </summary>
    public static bool IsGeneratedFor(string fileName, string identityHash16)
    {
        var name = Path.GetFileName(fileName);
        return name.StartsWith(identityHash16 + "-", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith(Prefix + identityHash16 + "-", StringComparison.OrdinalIgnoreCase)
            || name.Contains("-" + identityHash16 + "-", StringComparison.OrdinalIgnoreCase)
            || name.Contains("-" + identityHash16 + ".", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// True when a filename looks like a freeOSD-generated profile regardless of owner:
    /// canonical prefix, or any 16-hex identity segment (followed by '-' or the extension).
    /// Used to fail closed on stripped/unreadable copies whose owner cannot be proven.
    /// </summary>
    public static bool LooksGenerated(string fileName)
    {
        var name = Path.GetFileName(fileName);
        if (name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)) return true;
        for (var i = 0; i + 17 <= name.Length; i++)
        {
            if (name[i] != '-') continue;
            var end = i + 17;
            if (end >= name.Length || name[end] is not ('-' or '.')) continue;
            var allHex = true;
            for (var j = i + 1; j < end; j++)
            {
                var c = name[j];
                if (c is not (>= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F')) { allHex = false; break; }
            }
            if (allHex) return true;
        }
        return false;
    }

    private static void ValidateHash16(string hash16, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(hash16) || hash16.Length != 16 ||
            hash16.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F')))
            throw new ArgumentException("The monitor identity hash must be 16 hexadecimal characters.", parameterName);
    }
}
