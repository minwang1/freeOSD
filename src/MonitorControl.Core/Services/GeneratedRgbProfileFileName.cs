using MonitorControl.Core.Models;

namespace MonitorControl.Core.Services;

/// <summary>
/// Naming scheme for freeOSD-generated RGB profiles. Every generated filename carries the
/// owning monitor's <see cref="MonitorColorIdentity.Hash16"/> segment right after the
/// <c>MonitorControl-RGB-</c> prefix, so files for different monitors can never collide in
/// the shared Windows COLOR directory (and a file's owner is visible from its name alone).
/// Normalization is idempotent: the name shown in the save prompt normalizes to the same
/// string again at install time.
/// </summary>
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
        return $"{Prefix}{identityHash16.ToLowerInvariant()}-{baseContentHash16[..16].ToLowerInvariant()}-{gains.RedPercent}-{gains.GreenPercent}-{gains.BluePercent}.icm";
    }

    /// <summary>
    /// Validates a user-chosen name (same rules the platform service applied before this
    /// helper existed) and guarantees the identity segment: inserts it after the prefix when
    /// absent, replaces a stale/wrong 16-hex segment, keeps a correct one.
    /// </summary>
    public static string NormalizeCustom(string fileName, string identityHash16)
    {
        ValidateHash16(identityHash16, nameof(identityHash16));
        var hash16 = identityHash16.ToLowerInvariant();
        var normalized = fileName.Trim();
        if (normalized.Length == 0 || Path.GetFileName(normalized) != normalized || normalized.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("Enter a valid file name without a folder path.", nameof(fileName));
        if (!normalized.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
            normalized = Prefix + normalized;
        var remainder = normalized[Prefix.Length..];
        if (remainder.StartsWith(hash16 + "-", StringComparison.OrdinalIgnoreCase))
        {
            // Already carries this monitor's segment; normalize its casing only.
            remainder = hash16 + remainder[hash16.Length..];
        }
        else if (HasHashSegment(remainder))
        {
            // Carries some other 16-hex segment (another monitor's, or a stale one): replace it.
            remainder = hash16 + remainder[16..];
        }
        else
        {
            remainder = hash16 + "-" + remainder;
        }
        normalized = Prefix + remainder;
        if (string.IsNullOrEmpty(Path.GetExtension(normalized))) normalized += ".icm";
        var extension = Path.GetExtension(normalized);
        if (!extension.Equals(".icm", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".icc", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("RGB profile file names must use the .icm or .icc extension.", nameof(fileName));
        return normalized;
    }

    /// <summary>True when the filename is a freeOSD RGB name carrying exactly this monitor's segment.</summary>
    public static bool IsGeneratedFor(string fileName, string identityHash16)
    {
        var name = Path.GetFileName(fileName);
        return name.StartsWith(Prefix + identityHash16 + "-", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasHashSegment(string remainder)
    {
        if (remainder.Length <= 16 || remainder[16] != '-') return false;
        for (var index = 0; index < 16; index++)
        {
            var c = remainder[index];
            var isHex = c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F';
            if (!isHex) return false;
        }
        return true;
    }

    private static void ValidateHash16(string hash16, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(hash16) || hash16.Length != 16 ||
            hash16.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F')))
            throw new ArgumentException("The monitor identity hash must be 16 hexadecimal characters.", parameterName);
    }
}
