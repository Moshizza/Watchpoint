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
public sealed record NodeFootprint(string NodeId, Footprint Footprint);
