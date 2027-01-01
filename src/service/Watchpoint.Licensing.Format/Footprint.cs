using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace Watchpoint.Licensing.Format;

/// <summary>
/// The hashed hardware footprint of one node (spec LIC §5): five component hashes, keyed by
/// <see cref="FootprintComponent.WireName"/>. A component missing from the dictionary (or mapped to
/// <see langword="null"/>) is absent (counts as not equal when matching).
/// </summary>
/// <param name="V">The footprint format version (currently 1).</param>
/// <param name="Components">The component hashes, keyed by wire name; absent components are omitted or null.</param>
public sealed record Footprint(int V, IReadOnlyDictionary<string, string?> Components)
{
    /// <summary>The current footprint format version.</summary>
    public const int CurrentVersion = 1;

    /// <summary>Gets the hash of a component, or <see langword="null"/> when absent.</summary>
    /// <param name="kind">The component.</param>
    /// <returns>The hash, or <see langword="null"/>.</returns>
    public string? Get(FootprintComponentKind kind) =>
        Components.TryGetValue(kind.WireName(), out var value) ? value : null;

    /// <summary>Builds a footprint (version 1) from hashes keyed by <see cref="FootprintComponentKind"/>.</summary>
    /// <param name="components">The component hashes; a missing or null entry means absent.</param>
    /// <returns>The footprint.</returns>
    public static Footprint Create(IReadOnlyDictionary<FootprintComponentKind, string?> components) =>
        new(CurrentVersion, components.ToDictionary(kv => kv.Key.WireName(), kv => kv.Value));
}

/// <summary>A node's id and footprint, as listed in <see cref="LicenceDocument"/>'s <c>payload.nodes</c> (spec LIC §4).</summary>
/// <param name="NodeId">The node identifier.</param>
/// <param name="Footprint">The node's footprint at the time the licence was issued or renewed.</param>
/// <param name="ChipKey">The key in the chip of the node (<see cref="ChipKeyOf"/>), or <see langword="null"/> when it has none (ADR-005).</param>
public sealed record NodeFootprint(string NodeId, Footprint Footprint,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ChipKey = null)
{
    /// <summary>How a key in a chip is named: the SHA-256 of its public part.</summary>
    /// <param name="subjectPublicKeyInfo">The public key (X.509 <c>SubjectPublicKeyInfo</c>).</param>
    /// <returns>64 lower-case hexadecimal digits.</returns>
    public static string ChipKeyOf(ReadOnlySpan<byte> subjectPublicKeyInfo) => Convert.ToHexStringLower(SHA256.HashData(subjectPublicKeyInfo));

    /// <summary>Whether a text is the name of a key as <see cref="ChipKeyOf"/> writes it.</summary>
    /// <param name="text">The text.</param>
    /// <returns><see langword="true"/> when it is.</returns>
    public static bool IsChipKey(string? text) => text is { Length: SHA256.HashSizeInBytes * 2 } && text.All(char.IsAsciiHexDigitLower);

    /// <summary>Whether this entry of a licence names a machine: by the key in its chip when the entry has one, by three of the five parts when not.</summary>
    /// <param name="footprint">The machine's parts.</param>
    /// <param name="chipKey">The key in the machine's chip, or <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when it does.</returns>
    public bool Names(Footprint footprint, string? chipKey) =>
        ChipKey is null ? FootprintMatcher.Match(Footprint, footprint).IsMatch : string.Equals(ChipKey, chipKey, StringComparison.Ordinal);
}
