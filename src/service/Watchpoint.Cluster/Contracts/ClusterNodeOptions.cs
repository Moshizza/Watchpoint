using Watchpoint.Kernel.Ids;

namespace Watchpoint.Cluster.Contracts;

/// <summary>What the host tells the cluster module about its node (spec CLU §4, HST §4 <c>Node</c> and <c>Site</c>).</summary>
/// <param name="Id">The node id (<c>Node:Id</c>).</param>
/// <param name="Name">The node name (<c>Node:Name</c>).</param>
/// <param name="Roles">The roles (<c>Node:Roles</c>).</param>
/// <param name="Version">The product version.</param>
/// <param name="Endpoints">The node's https and nats URLs.</param>
/// <param name="SiteId">The site id (<c>Site:Id</c>).</param>
public sealed record ClusterNodeOptions(NodeId Id, string Name, IReadOnlySet<NodeRole> Roles, string Version, IReadOnlyList<Uri> Endpoints, Guid SiteId);

/// <summary>Starts and stops the cluster loops; run by the host (spec CLU §4–§6, HST §6).</summary>
public interface IClusterLifecycle
{
    /// <summary>Opens the cluster buckets and starts heartbeats, lease renewal, watches and ownership. Does not wait for quorum.</summary>
    /// <param name="ct">Cancels the start.</param>
    /// <returns>A task that completes when the loops run.</returns>
    Task StartAsync(CancellationToken ct);

    /// <summary>Releases the held leases, leaves the cluster and stops the loops (graceful shutdown).</summary>
    /// <param name="ct">Bounds the stop.</param>
    /// <returns>A task that completes when stopped.</returns>
    Task StopAsync(CancellationToken ct);
}
