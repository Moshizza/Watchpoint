namespace Watchpoint.Api.Contracts;

/// <summary>A node clients can connect to (spec CLU §10): its HTTPS address and roles.</summary>
/// <param name="Url">The HTTPS base address.</param>
/// <param name="Roles">The node roles (lowercase, e.g. <c>front</c>).</param>
public sealed record ClientNode(Uri Url, IReadOnlyList<string> Roles);

/// <summary>
/// The nodes clients reconnect to when theirs is lost (spec CLU §10): sent in the sign-in and refresh responses
/// (<c>nodes</c>) and by <c>GET /api/v1/cluster/nodes/public</c>. The cluster module registers it; a single node has none
/// (clients keep the address they use).
/// </summary>
public interface IClientNodeList
{
    /// <summary>Gets the reachable active front nodes, in a stable order.</summary>
    IReadOnlyList<ClientNode> Nodes { get; }
}
