namespace Watchpoint.Health.Contracts;

/// <summary>What the health module needs to know about where it runs; the host adapts the cluster to it.</summary>
public interface IHealthEnvironment
{
    /// <summary>Gets this node.</summary>
    HealthNode Self { get; }

    /// <summary>Gets the cluster members as configured (spec CLU), this node included.</summary>
    IReadOnlyList<HealthNode> Members { get; }

    /// <summary>Gets the site id (hashed in bundle manifests).</summary>
    Guid SiteId { get; }

    /// <summary>Gets the product version.</summary>
    string Version { get; }
}
