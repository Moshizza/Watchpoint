using System.Security.Cryptography;
using System.Text;

namespace Watchpoint.Licensing.Format;

/// <summary>
/// One of the five hardware components a footprint is built from (spec LIC §5.1). The wire name (used as the JSON
/// property name under <c>components</c>) is the lower-case enum name.
/// </summary>
public enum FootprintComponentKind
{
    /// <summary>Board/chassis identifier (WMI product UUID / DMI product UUID).</summary>
    Board,

    /// <summary>CPU name and id.</summary>
    Cpu,

    /// <summary>OS installation identifier (machine GUID / machine id).</summary>
    Os,

    /// <summary>Serial of the disk holding the system volume.</summary>
    Disk,

    /// <summary>MAC address of the primary network interface.</summary>
    Nic,
}

/// <summary>Helpers for <see cref="FootprintComponentKind"/>: wire names and the normalise-then-hash rule.</summary>
public static class FootprintComponent
{
    /// <summary>The five components in the fixed order used by <see cref="Watchpoint.Licensing.Format.Footprint"/>.</summary>
    public static readonly IReadOnlyList<FootprintComponentKind> All =
    [
        FootprintComponentKind.Board, FootprintComponentKind.Cpu, FootprintComponentKind.Os,
        FootprintComponentKind.Disk, FootprintComponentKind.Nic,
    ];

    /// <summary>Gets the JSON property name of a component (lower-case).</summary>
    /// <param name="kind">The component.</param>
    /// <returns>The wire name.</returns>
    public static string WireName(this FootprintComponentKind kind) => kind switch
    {
        FootprintComponentKind.Board => "board",
        FootprintComponentKind.Cpu => "cpu",
        FootprintComponentKind.Os => "os",
        FootprintComponentKind.Disk => "disk",
        FootprintComponentKind.Nic => "nic",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown footprint component."),
    };

    /// <summary>
    /// Values a raw collected value is rejected for: the component is then treated as absent. Comparison is
    /// case-insensitive, after the same trim/upper-case normalisation <see cref="Hash"/> applies.
    /// </summary>
    private static readonly IReadOnlyList<string> _invalidValues =
    [
        string.Empty,
        "00000000-0000-0000-0000-000000000000",
        "FFFFFFFF-FFFF-FFFF-FFFF-FFFFFFFFFFFF",
        "TO BE FILLED BY O.E.M.",
        "TOBEFILLEDBYOEM",
        "NONE",
        "DEFAULT STRING",
        "0",
    ];

    /// <summary>
    /// Normalises a raw collected value (trim, upper-case) and reports whether it is usable: placeholder values
    /// (all-zero/<c>FFFFFFFF…</c>/<c>To be filled by O.E.M.</c> and similar) make the component absent.
    /// </summary>
    /// <param name="rawValue">The raw value collected from the OS.</param>
    /// <param name="normalized">The normalised value when usable.</param>
    /// <returns><see langword="true"/> when the value is usable.</returns>
    public static bool TryNormalize(string? rawValue, out string normalized)
    {
        var trimmed = rawValue?.Trim().ToUpperInvariant() ?? string.Empty;
        // All-zero and all-hex-F placeholders of any length (boards sometimes report shorter/longer runs).
        var isAllZero = trimmed.Length > 0 && trimmed.All(c => c is '0' or '-');
        var isAllF = trimmed.Length > 0 && trimmed.All(c => c is 'F' or '-');
        if (_invalidValues.Contains(trimmed) || isAllZero || isAllF)
        {
            normalized = string.Empty;
            return false;
        }

        normalized = trimmed;
        return true;
    }

    /// <summary>
    /// Computes the component hash: <c>hex(SHA-256("wp-fp-v1|" + componentName + "|" + value))[0..32]</c> (spec LIC
    /// §5.1). The raw value never leaves this method (not logged, not returned).
    /// </summary>
    /// <param name="kind">The component.</param>
    /// <param name="normalizedValue">The normalised value (see <see cref="TryNormalize"/>).</param>
    /// <returns>The 32 lower-case hex character hash.</returns>
    public static string Hash(FootprintComponentKind kind, string normalizedValue)
    {
        var input = "wp-fp-v1|" + kind.WireName() + "|" + normalizedValue;
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexStringLower(digest)[..32];
    }

    /// <summary>Normalises and hashes a raw value in one step; <see langword="null"/> when the value is unusable.</summary>
    /// <param name="kind">The component.</param>
    /// <param name="rawValue">The raw value collected from the OS.</param>
    /// <returns>The hash, or <see langword="null"/> when the component is absent.</returns>
    public static string? NormalizeAndHash(FootprintComponentKind kind, string? rawValue) =>
        TryNormalize(rawValue, out var normalized) ? Hash(kind, normalized) : null;
}
