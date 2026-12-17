using Watchpoint.Api.Contracts;
using Watchpoint.Cluster.Contracts;

namespace Watchpoint.Cluster.Internal;

/// <summary>
/// The nodes clients reconnect to (spec CLU §10): the active members with the <see cref="NodeRole.Front"/> role (an unreachable,
/// isolated, draining or left node is not active), with their HTTPS endpoints, ordered by name. Nothing internal is exposed.
/// </summary>
internal sealed class ClusterClientNodeList(IClusterMembership membership) : IClientNodeList
{
    public IReadOnlyList<ClientNode> Nodes =>
    [
        .. membership.Members
            .Where(m => m.State == NodeState.Active && m.Roles.Contains(NodeRole.Front))
            .OrderBy(m => m.Name, StringComparer.Ordinal)
            .ThenBy(m => m.Id.Value)
            .SelectMany(m => m.Endpoints
                .Where(e => e.Scheme == Uri.UriSchemeHttps)
                .Select(e => new ClientNode(e, [.. m.Roles.Order().Select(r => r.ToString().ToLowerInvariant())]))),
    ];
}
