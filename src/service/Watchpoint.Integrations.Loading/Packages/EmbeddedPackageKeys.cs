namespace Watchpoint.Integrations.Loading.Packages;

/// <summary>The package signing keys built into the product: trusted by the node (IRT §4.4) and by remote hosts (IHO §9).</summary>
public static class EmbeddedPackageKeys
{
    /// <summary>
    /// Gets the release keys. None exists yet: production signature checks are complete (a package signed with a key listed here
    /// verifies), but until the release process (wppack, key ceremony) adds the first key every package is untrusted outside
    /// Development. Tests inject their own list.
    /// </summary>
    public static IReadOnlyList<PackageKey> Release { get; } = [];
}
