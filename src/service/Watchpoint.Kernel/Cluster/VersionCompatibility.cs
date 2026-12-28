namespace Watchpoint.Kernel.Cluster;

/// <summary>
/// Which versions of the product work side by side (spec CLU §10, STO §6.3): the same minor version or its neighbour. A migration only adds, and what it
/// makes useless is removed one minor version later at the earliest, so the version before still finds everything it uses.
/// </summary>
public static class VersionCompatibility
{
    /// <summary>Whether nodes of these versions can work in one cluster and on one database.</summary>
    /// <param name="one">A version.</param>
    /// <param name="other">Another version.</param>
    /// <returns><see langword="true"/> for the same or a neighbouring minor version of the same major version.</returns>
    public static bool WorkTogether(Version one, Version other)
    {
        ArgumentNullException.ThrowIfNull(one);
        ArgumentNullException.ThrowIfNull(other);
        return one.Major == other.Major && Math.Abs(one.Minor - other.Minor) <= 1;
    }

    /// <summary>The same for versions as text.</summary>
    /// <param name="one">A version.</param>
    /// <param name="other">Another version.</param>
    /// <returns><see langword="false"/> also when one of them is no version.</returns>
    public static bool WorkTogether(string? one, string? other) =>
        Version.TryParse(one, out var first) && Version.TryParse(other, out var second) && WorkTogether(first, second);
}
