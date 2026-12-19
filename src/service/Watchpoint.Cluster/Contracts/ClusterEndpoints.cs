using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Watchpoint.Api.Contracts;

namespace Watchpoint.Cluster.Contracts;

/// <summary>
/// The cluster endpoints (spec CLU §12): the cluster overview and the leases (T9.01), the public node list clients reconnect
/// to (T9.02). Join tokens, node changes, drain and moves come with their tasks (T9.01b, T9.03). Without the cluster module
/// the node answers as a single node.
/// </summary>
public static class ClusterEndpoints
{
    /// <summary>Permission of the reads.</summary>
    public const string ViewPermission = "admin.health.view";

    /// <summary>Maps the endpoints.</summary>
    /// <param name="endpoints">The route builder.</param>
    /// <returns><paramref name="endpoints"/>.</returns>
    public static IEndpointRouteBuilder MapClusterEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var cluster = endpoints.MapGroup("/api/v1/cluster").WithTags("Cluster").RequirePermission(ViewPermission);
        cluster.MapGet("/", GetCluster).WithName("Cluster_GetCluster").WithSummary("Members, roles, states, quorum and a summary of the leases");
        cluster.MapGet("/leases", ListLeases).WithName("Cluster_ListLeases").WithSummary("Lease owners and fencing tokens, optionally by key prefix");
        endpoints.MapGet("/api/v1/cluster/nodes/public", ListPublicNodes).AllowAnonymous().WithTags("Cluster").WithName("Cluster_ListPublicNodes")
            .WithSummary("Front node URLs clients reconnect to (no internal details)");
        return endpoints;
    }

    internal static IResult GetCluster(HttpContext context)
    {
        var services = context.RequestServices;
        if (services.GetService<IClusterMembership>() is not { } membership || services.GetService<ILeaseManager>() is not { } leases)
        {
            return ApiResults.Ok(new ClusterDto(false, null, true, null, [], new LeaseSummaryDto(0, [])));
        }

        var members = membership.Members.OrderBy(m => m.Name, StringComparer.Ordinal).Select(MemberDto.Of).ToList();
        var all = leases.List(string.Empty);
        var byNode = all.GroupBy(l => l.Owner)
            .Select(g => new NodeLeasesDto(
                g.Key.Value,
                g.Count(l => l.Key.TryGetPartition(out _)),
                g.Count(l => l.Key.TryGetConnection(out _)),
                g.Count(l => l.Key.Value.StartsWith(LeaseKey.SingletonPrefix, StringComparison.Ordinal))))
            .OrderBy(n => n.Node)
            .ToList();
        var self = membership.Members.FirstOrDefault(m => m.Id == membership.Self);
        return ApiResults.Ok(new ClusterDto(
            true, membership.Self.Value, membership.HasQuorum, (membership.HasQuorum ? self?.State : NodeState.Isolated)?.ToString().ToLowerInvariant(),
            members, new LeaseSummaryDto(all.Count, byNode)));
    }

    internal static IResult ListPublicNodes(HttpContext context)
    {
        var nodes = context.RequestServices.GetService<IClientNodeList>()?.Nodes ?? [];
        return ApiResults.Ok(new PublicNodesDto([.. nodes.Select(n => new PublicNodeDto(n.Url.ToString(), n.Roles))]));
    }

    internal static IResult ListLeases(HttpContext context, string? prefix)
    {
        var leases = context.RequestServices.GetService<ILeaseManager>()?.List(prefix ?? string.Empty) ?? [];
        return ApiResults.Page([.. leases.Select(l => new LeaseDto(l.Key.Value, l.Owner.Value, l.Token.Value, l.AcquiredAt, l.ExpiresAt))], null);
    }
}

/// <summary>The cluster overview.</summary>
/// <param name="Enabled">Whether the cluster module runs (otherwise a single node owns everything).</param>
/// <param name="Self">This node.</param>
/// <param name="HasQuorum">Whether this node can write to the cluster KV.</param>
/// <param name="State">This node's state (<c>isolated</c> without quorum).</param>
/// <param name="Members">The members.</param>
/// <param name="Leases">The leases per owner.</param>
public sealed record ClusterDto(bool Enabled, Guid? Self, bool HasQuorum, string? State, IReadOnlyList<MemberDto> Members, LeaseSummaryDto Leases);

/// <summary>A member of the cluster.</summary>
/// <param name="Id">The node id.</param>
/// <param name="Name">The node name.</param>
/// <param name="Roles">The roles.</param>
/// <param name="State">The state.</param>
/// <param name="Version">The product version.</param>
/// <param name="Endpoints">The https and nats URLs.</param>
/// <param name="Os">The operating system.</param>
/// <param name="LastHeartbeat">The last heartbeat.</param>
/// <param name="Load">The reported load.</param>
public sealed record MemberDto(
    Guid Id, string Name, IReadOnlyList<string> Roles, string State, string Version, IReadOnlyList<string> Endpoints, string Os, DateTimeOffset LastHeartbeat,
    NodeLoad Load)
{
    internal static MemberDto Of(NodeInfo node) => new(
        node.Id.Value, node.Name, [.. node.Roles.Order().Select(r => r.ToString().ToLowerInvariant())], node.State.ToString().ToLowerInvariant(),
        node.Version, [.. node.Endpoints.Select(e => e.ToString())], node.Os, node.LastHeartbeat, node.Load);
}

/// <summary>The leases per owner.</summary>
/// <param name="Total">The leases known.</param>
/// <param name="ByNode">The counts per owner.</param>
public sealed record LeaseSummaryDto(int Total, IReadOnlyList<NodeLeasesDto> ByNode);

/// <summary>The leases of one node.</summary>
/// <param name="Node">The node id.</param>
/// <param name="Partitions">The partitions owned.</param>
/// <param name="Connections">The connections owned.</param>
/// <param name="Singletons">The singletons owned.</param>
public sealed record NodeLeasesDto(Guid Node, int Partitions, int Connections, int Singletons);

/// <summary>A lease.</summary>
/// <param name="Key">The key (<c>partition.7</c>, <c>connection.&lt;id&gt;</c>, <c>singleton.&lt;name&gt;</c>).</param>
/// <param name="Owner">The owning node.</param>
/// <param name="Token">The fencing token.</param>
/// <param name="AcquiredAt">When it was acquired.</param>
/// <param name="ExpiresAt">When it expires unless renewed.</param>
public sealed record LeaseDto(string Key, Guid Owner, ulong Token, DateTimeOffset AcquiredAt, DateTimeOffset ExpiresAt);

/// <summary>The nodes clients reconnect to (spec CLU §10); empty on a single node.</summary>
/// <param name="Nodes">The front nodes.</param>
public sealed record PublicNodesDto(IReadOnlyList<PublicNodeDto> Nodes);

/// <summary>A front node.</summary>
/// <param name="Url">Its HTTPS address.</param>
/// <param name="Roles">Its roles.</param>
public sealed record PublicNodeDto(string Url, IReadOnlyList<string> Roles);
