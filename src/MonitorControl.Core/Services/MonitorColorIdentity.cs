using System.Security.Cryptography;
using System.Text;
using MonitorControl.Core.Models;

namespace MonitorControl.Core.Services;

/// <summary>
/// The single provenance token for color files: the first 16 lowercase hex characters of
/// SHA-256 over the monitor's stable identity string (<see cref="MonitorId.Value"/>).
/// The same token is embedded in generated filenames, the per-monitor local-copy directory,
/// and the <c>mcRG</c> v2 ICC tag, so every layer compares the same value. The full
/// <see cref="MonitorId.Value"/> (including any <c>+cN</c> twin suffix) is hashed, following
/// preset/curve keying exactly: co-present serial-less twins get distinct tokens and cannot
/// use each other's files; a lone unit uses the bare key and therefore shares the token any
/// lone unit of that model would produce (see docs/monitor-identity-and-isolation.md).
/// This is a provenance token, not a secret: it proves which monitor a file was generated
/// for, it does not authenticate the file.
/// </summary>
public static class MonitorColorIdentity
{
    public static string Hash16(MonitorId monitorId) => Hash16(monitorId.Value);

    public static string Hash16(string identityValue)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identityValue);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(identityValue.Trim().ToLowerInvariant()));
        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }

    /// <summary>
    /// True only when an origin token is present and equals this monitor's token.
    /// A null origin (legacy v1 files, which carry no identity) never matches: since the
    /// isolation work there is no compatibility adoption of unprovenanced generated files.
    /// </summary>
    public static bool MatchesOrigin(string? originHash16, MonitorId monitorId) =>
        originHash16 is not null &&
        string.Equals(originHash16.Trim(), Hash16(monitorId), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when the identity is an EDID stable key (Guid-shaped, optional <c>+cN</c> twin
    /// suffix) rather than a session slot string. Diagnostic only — slot-fallback monitors
    /// still hash their slot string and stay self-consistent within the session.
    /// </summary>
    public static bool IsVerifiable(MonitorId monitorId)
    {
        var value = monitorId.Value.Trim();
        var suffixIndex = value.IndexOf('+');
        var core = suffixIndex >= 0 ? value[..suffixIndex] : value;
        return Guid.TryParse(core, out _);
    }
}
