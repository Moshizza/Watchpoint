namespace Watchpoint.Licensing.Format;

/// <summary>The result of matching a licensed footprint against the node's current footprint (spec LIC §5.2).</summary>
/// <param name="MatchedComponents">The components that are present in both and equal.</param>
/// <param name="IsMatch">Whether at least 3 of the 5 components matched.</param>
public sealed record FootprintMatch(IReadOnlyList<FootprintComponentKind> MatchedComponents, bool IsMatch)
{
    /// <summary>Gets the number of matched components, out of <see cref="FootprintComponent.All"/>.Count.</summary>
    public int MatchedCount => MatchedComponents.Count;
}

/// <summary>Compares a node's licensed footprint against its current one (spec LIC §5.2).</summary>
public static class FootprintMatcher
{
    /// <summary>The minimum number of matching components for a footprint to be considered the same node.</summary>
    public const int RequiredMatches = 3;

    /// <summary>
    /// Matches two footprints: a match requires at least <see cref="RequiredMatches"/> of the 5 components to be
    /// present in both and equal (case-sensitive hash comparison); an absent component (in either footprint) never
    /// counts as equal.
    /// </summary>
    /// <param name="licensed">The footprint recorded in the licence.</param>
    /// <param name="current">The node's current footprint.</param>
    /// <returns>The match result.</returns>
    public static FootprintMatch Match(Footprint licensed, Footprint current)
    {
        ArgumentNullException.ThrowIfNull(licensed);
        ArgumentNullException.ThrowIfNull(current);
        var matched = FootprintComponent.All
            .Where(kind => licensed.Get(kind) is { Length: > 0 } a && current.Get(kind) is { Length: > 0 } b
                           && string.Equals(a, b, StringComparison.Ordinal))
            .ToList();
        return new FootprintMatch(matched, matched.Count >= RequiredMatches);
    }
}
