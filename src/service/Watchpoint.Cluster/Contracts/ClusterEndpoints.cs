using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Watchpoint.Api.Contracts;
using Watchpoint.Cluster.Internal;
using Watchpoint.Cluster.Internal.Membership;
using Watchpoint.Cluster.Internal.Placement;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Cluster.Contracts;

/// <summary>
/// The cluster endpoints (spec CLU §12): the cluster overview and the leases (T9.01), the public node list clients reconnect
/// to (T9.02), join tokens and the join itself (T9.01b), drain, moves and pins (T9.03). Without the cluster module
/// the node answers as a single node.
/// </summary>
public static class ClusterEndpoints
{
    /// <summary>Permission of the reads.</summary>
    public const string ViewPermission = "admin.health.view";

    /// <summary>Permission of the changes: whoever has it can give a machine every secret of the site.</summary>
    public const string EditPermission = "config.system.cluster";

    /// <summary>The help page about a node that was removed: which secrets to change, and how.</summary>
    public const string RemovedNodeHelp = "health.cluster.removed";

    private const int MaxReasonLength = 1000;

    /// <summary>The largest request to join.</summary>
    public const int MaxJoinBytes = 16 * 1024;

    /// <summary>Maps the endpoints.</summary>
    /// <param name="endpoints">The route builder.</param>
    /// <returns><paramref name="endpoints"/>.</returns>
    public static IEndpointRouteBuilder MapClusterEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var cluster = endpoints.MapGroup("/api/v1/cluster").WithTags("Cluster").RequirePermission(ViewPermission);
        cluster.MapGet("/", GetCluster).Produces<ClusterDto>().WithName("Cluster_GetCluster").WithSummary("Members, roles, states, quorum and a summary of the leases");
        cluster.MapGet("/leases", ListLeases).Produces<PageDto<LeaseDto>>().WithName("Cluster_ListLeases").WithSummary("Lease owners and fencing tokens, optionally by key prefix");
        endpoints.MapGet("/api/v1/cluster/nodes/public", ListPublicNodes).AllowAnonymous().WithTags("Cluster").Produces<PublicNodesDto>().WithName("Cluster_ListPublicNodes")
            .WithSummary("Front node URLs clients reconnect to (no internal details)");
        endpoints.MapPost("/api/v1/cluster/join-tokens", CreateJoinTokenAsync).WithTags("Cluster").RequirePermission(EditPermission).ConfigurationEndpoint().WithName("Cluster_CreateJoinToken")
            .WithSummary("Create a join token, shown once: valid 15 minutes for one node").Produces<JoinTokenDto>(StatusCodes.Status201Created);
        endpoints.MapDelete("/api/v1/cluster/nodes/{id:guid}", RemoveNodeAsync).WithTags("Cluster").RequirePermission(EditPermission).ConfigurationEndpoint().WithName("Cluster_RemoveNode")
            .WithSummary("Remove a node that has left or does not answer; it still knows the secrets of the site").Produces<NodeRemovedDto>();
        endpoints.MapPost("/api/v1/cluster/nodes/{id:guid}/acknowledge-removal", AcknowledgeRemovalAsync).WithTags("Cluster").RequirePermission(EditPermission).ConfigurationEndpoint()
            .WithName("Cluster_AcknowledgeRemoval").WithSummary("Acknowledge that a removed node still knows the secrets of the site").Produces(StatusCodes.Status204NoContent);
        endpoints.MapPost("/api/v1/cluster/nodes/{id:guid}/drain", DrainNodeAsync).WithTags("Cluster").RequirePermission(EditPermission).ConfigurationEndpoint().WithName("Cluster_DrainNode")
            .WithSummary("Give all the work of a node to the others, for maintenance; it takes none until it is let work again").Produces(StatusCodes.Status204NoContent);
        endpoints.MapPost("/api/v1/cluster/nodes/{id:guid}/undrain", UndrainNodeAsync).WithTags("Cluster").RequirePermission(EditPermission).ConfigurationEndpoint().WithName("Cluster_UndrainNode")
            .WithSummary("Let a drained node work again").Produces(StatusCodes.Status204NoContent);
        endpoints.MapPost("/api/v1/cluster/connections/{id:guid}/move", MoveConnectionAsync).WithTags("Cluster").RequirePermission(EditPermission).ConfigurationEndpoint().WithName("Cluster_MoveConnection")
            .WithSummary("Move a connection to a node now, and pin it there if wanted").Produces(StatusCodes.Status204NoContent);
        endpoints.MapDelete("/api/v1/cluster/connections/{id:guid}/pin", UnpinConnectionAsync).WithTags("Cluster").RequirePermission(EditPermission).ConfigurationEndpoint().WithName("Cluster_UnpinConnection")
            .WithSummary("Take the pin of a connection away; it stays where it is for now").Produces(StatusCodes.Status204NoContent);
        endpoints.MapPost("/api/v1/cluster/join", JoinAsync).AllowAnonymous().WithTags("Cluster").WithName("Cluster_Join")
            .WithMetadata(new RequestSizeLimitAttribute(MaxJoinBytes))
            .WithSummary("A new node joins: a proof that it knows a join token, for certificates and secrets encrypted for it").Produces<JoinAnswerDto>();
        return endpoints;
    }

    internal static IResult GetCluster(HttpContext context)
    {
        var services = context.RequestServices;
        if (services.GetService<IClusterMembership>() is not { } membership || services.GetService<ILeaseManager>() is not { } leases)
        {
            return ApiResults.Ok(new ClusterDto(false, null, true, null, [], new LeaseSummaryDto(0, []), [], [], null));
        }

        var drains = services.GetService<PlacementOrders>()?.Drains ?? [];
        var copies = services.GetService<IEventLogCopies>()?.Latest;
        var members = membership.Members.OrderBy(m => m.Name, StringComparer.Ordinal)
            .Select(m => MemberDto.Of(m, drains.FirstOrDefault(d => d.Node == m.Id.Value), NodeStop.Of(copies, m.Id.Value))).ToList();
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
        var noLeader = services.GetService<IEventLogLeader>()?.MissingSince;
        return ApiResults.Ok(new ClusterDto(
            true, membership.Self.Value, membership.HasQuorum && noLeader is null, (membership.HasQuorum ? self?.State : NodeState.Isolated)?.ToString().ToLowerInvariant(),
            members, new LeaseSummaryDto(all.Count, byNode), [.. (services.GetService<PeerDirectory>()?.Removed ?? []).Select(RemovedNodeDto.Of)],
            services.GetService<IPlacementStatus>()?.Pins ?? [], noLeader));
    }

    internal static async Task<IResult> CreateJoinTokenAsync(HttpContext http, JoinTokenBody? body)
    {
        if (http.RequestServices.GetService<ClusterJoin>() is not { } join)
        {
            return HttpResults.Problem(ClusterErrors.Disabled());
        }

        var user = http.CurrentUser();
        var proof = http.RequestServices.GetRequiredService<ClusterStepUp>().Proofs.Consume(body?.StepUpToken, user.SessionId);
        if (!proof.IsSuccess)
        {
            return HttpResults.Problem(proof.Error);
        }

        var created = await join.CreateTokenAsync(user.UserId.Value, body!.WithoutWitness, http.RequestAborted).ConfigureAwait(false);
        http.Response.Headers.CacheControl = "no-store";
        return HttpResults.From(created, t => Results.Json(new JoinTokenDto(t.Id, t.Value, t.ExpiresAt), ApiJson.Options, statusCode: StatusCodes.Status201Created));
    }

    internal static async Task<IResult> JoinAsync(HttpContext http, JoinBody? body)
    {
        if (http.RequestServices.GetService<ClusterJoin>() is not { } join)
        {
            return HttpResults.Problem(ClusterErrors.Disabled());
        }

        var answer = await join.JoinAsync(body?.TokenId ?? Guid.Empty, body?.Payload ?? [], body?.Proof ?? [], http.Connection.RemoteIpAddress, http.RequestAborted)
            .ConfigureAwait(false);
        http.Response.Headers.CacheControl = "no-store";
        if (!answer.IsSuccess && answer.Error.Args.TryGetValue("retryAfterSeconds", out var after))
        {
            http.Response.Headers.RetryAfter = Convert.ToString(after, CultureInfo.InvariantCulture);
        }

        return HttpResults.From(answer, a => ApiResults.Ok(new JoinAnswerDto(a.EphemeralPublicKey, a.Nonce, a.Ciphertext, a.Tag)));
    }

    internal static async Task<IResult> RemoveNodeAsync(HttpContext http, Guid id)
    {
        if (http.RequestServices.GetService<NodeRemoval>() is not { } removal)
        {
            return HttpResults.Problem(ClusterErrors.Disabled());
        }

        var removed = await removal.RemoveAsync(NodeId.From(id), http.CurrentUser().UserId.Value, http.RequestAborted).ConfigureAwait(false);
        return HttpResults.From(removed, counted => ApiResults.Ok(new NodeRemovedDto(id, counted, KnowsSecrets: true, HelpKey: RemovedNodeHelp)));
    }

    internal static async Task<IResult> AcknowledgeRemovalAsync(HttpContext http, Guid id, AcknowledgeRemovalBody? body)
    {
        if (http.RequestServices.GetService<NodeRemoval>() is not { } removal)
        {
            return HttpResults.Problem(ClusterErrors.Disabled());
        }

        if (string.IsNullOrWhiteSpace(body?.Reason))
        {
            return HttpResults.Problem(CommonErrors.ValidationFailed([CommonErrors.RequiredAt("/reason")]));
        }

        if (body.Reason.Length > MaxReasonLength)
        {
            return HttpResults.Problem(CommonErrors.ValidationFailed([CommonErrors.TooLongAt("/reason", MaxReasonLength)]));
        }

        var done = await removal.AcknowledgeAsync(NodeId.From(id), http.CurrentUser().UserId.Value, body.Reason.Trim(), http.RequestAborted).ConfigureAwait(false);
        return done.IsSuccess ? Results.NoContent() : HttpResults.Problem(done.Error);
    }

    internal static Task<IResult> DrainNodeAsync(HttpContext http, Guid id) => OrderAsync(http, (control, user, ct) => control.DrainAsync(NodeId.From(id), user, ct));

    internal static Task<IResult> UndrainNodeAsync(HttpContext http, Guid id) => OrderAsync(http, (control, user, ct) => control.UndrainAsync(NodeId.From(id), user, ct));

    internal static async Task<IResult> MoveConnectionAsync(HttpContext http, Guid id, MoveConnectionBody? body) =>
        body is null || body.ToNode == Guid.Empty
            ? HttpResults.Problem(CommonErrors.ValidationFailed([CommonErrors.RequiredAt("/toNode")]))
            : await OrderAsync(http, (control, user, ct) => control.MoveAsync(ConnectionId.From(id), NodeId.From(body.ToNode), body.Pin, user, ct)).ConfigureAwait(false);

    internal static Task<IResult> UnpinConnectionAsync(HttpContext http, Guid id) => OrderAsync(http, (control, user, ct) => control.UnpinAsync(ConnectionId.From(id), user, ct));

    private static async Task<IResult> OrderAsync(HttpContext http, Func<PlacementControl, Guid, CancellationToken, Task<Result>> order)
    {
        if (http.RequestServices.GetService<PlacementControl>() is not { } control)
        {
            return HttpResults.Problem(ClusterErrors.Disabled());
        }

        var done = await order(control, http.CurrentUser().UserId.Value, http.RequestAborted).ConfigureAwait(false);
        return done.IsSuccess ? Results.NoContent() : HttpResults.Problem(done.Error);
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

/// <summary>Asks for a join token.</summary>
/// <param name="StepUpToken">The step-up proof (IDN §10), used once.</param>
/// <param name="WithoutWitness">Accepts a cluster of two nodes without a witness: while one is stopped, the system works only in part or not at all.</param>
public sealed record JoinTokenBody(string? StepUpToken, bool WithoutWitness = false);

/// <summary>A join token.</summary>
/// <param name="Id">Its id.</param>
/// <param name="Token">The token, for <c>wpctl cluster join</c> on the new node; shown this once.</param>
/// <param name="ExpiresAt">When it expires.</param>
public sealed record JoinTokenDto(Guid Id, string Token, DateTimeOffset ExpiresAt);

/// <summary>A request to join.</summary>
/// <param name="TokenId">The id of the join token.</param>
/// <param name="Payload">The request (<see cref="JoinRequest"/>) as JSON, base64: the proof is about these bytes.</param>
/// <param name="Proof">The proof (<see cref="JoinCrypto.Prove"/>).</param>
public sealed record JoinBody(Guid TokenId, byte[]? Payload, byte[]? Proof);

/// <summary>The answer to a node that joined (<see cref="WrappedJoinBundle"/>).</summary>
/// <param name="EphemeralPublicKey">The answering node's ephemeral key.</param>
/// <param name="Nonce">The nonce.</param>
/// <param name="Ciphertext">The encrypted bundle.</param>
/// <param name="Tag">The tag.</param>
public sealed record JoinAnswerDto(byte[] EphemeralPublicKey, byte[] Nonce, byte[] Ciphertext, byte[] Tag);

/// <summary>Moves a connection.</summary>
/// <param name="ToNode">The node it goes to.</param>
/// <param name="Pin">Whether it is to stay there; replaces a pin to another node.</param>
public sealed record MoveConnectionBody(Guid ToNode, bool Pin = false);

/// <summary>The cluster overview.</summary>
/// <param name="Enabled">Whether the cluster module runs (otherwise a single node owns everything).</param>
/// <param name="Self">This node.</param>
/// <param name="HasQuorum">Whether this node can write to the cluster KV and the event log servers have a leader.</param>
/// <param name="State">This node's state (<c>isolated</c> without quorum).</param>
/// <param name="Members">The members.</param>
/// <param name="Leases">The leases per owner.</param>
/// <param name="Removed">The nodes that were removed.</param>
/// <param name="Pins">The connections that somebody pinned to a node.</param>
/// <param name="NoLogLeaderSince">
/// Since when the event log servers have no leader; null while they have one. This node goes on with the work it has, but work that has to start anew does not:
/// commands and records may be refused although the state is <c>active</c>.
/// </param>
public sealed record ClusterDto(
    bool Enabled, Guid? Self, bool HasQuorum, string? State, IReadOnlyList<MemberDto> Members, LeaseSummaryDto Leases, IReadOnlyList<RemovedNodeDto> Removed,
    IReadOnlyList<PinStatus> Pins, DateTimeOffset? NoLogLeaderSince);

/// <summary>A node that was removed; it still knows the secrets of the site.</summary>
/// <param name="Id">The node id.</param>
/// <param name="Name">Its name.</param>
/// <param name="RemovedAt">When.</param>
/// <param name="Acknowledged">Whether somebody said to know what that means.</param>
public sealed record RemovedNodeDto(Guid Id, string Name, DateTimeOffset RemovedAt, bool Acknowledged)
{
    internal static RemovedNodeDto Of(RemovedNode node) => new(node.Id, node.Name, node.RemovedAt, node.AcknowledgedAt is not null);
}

/// <summary>Somebody knows that a removed node still has the secrets of the site.</summary>
/// <param name="Reason">What was changed, or why nothing needs to be; for the audit.</param>
public sealed record AcknowledgeRemovalBody(string? Reason);

/// <summary>A node was removed.</summary>
/// <param name="Id">The node id.</param>
/// <param name="OutOfMajority">Whether it is out of the majority of the event log too; when not, remove it again.</param>
/// <param name="KnowsSecrets">It still has the master key, the CA key and the database passwords.</param>
/// <param name="HelpKey">The help page that says what to change.</param>
public sealed record NodeRemovedDto(Guid Id, bool OutOfMajority, bool KnowsSecrets, string HelpKey);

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
/// <param name="Drain">Who ordered to drain it, and when, or null.</param>
/// <param name="Stop">Whether it may be stopped now without stopping the event log.</param>
public sealed record MemberDto(
    Guid Id, string Name, IReadOnlyList<string> Roles, string State, string Version, IReadOnlyList<string> Endpoints, string Os, DateTimeOffset LastHeartbeat,
    NodeLoad Load, DrainDto? Drain, NodeStop Stop)
{
    internal static MemberDto Of(NodeInfo node, DrainValue? drain, NodeStop stop) => new(
        node.Id.Value, node.Name, [.. node.Roles.Order().Select(r => r.ToString().ToLowerInvariant())], node.State.ToString().ToLowerInvariant(),
        node.Version, [.. node.Endpoints.Select(e => e.ToString())], node.Os, node.LastHeartbeat, node.Load,
        drain is null ? null : new DrainDto(drain.By, drain.At), stop);
}

/// <summary>An order to drain a node.</summary>
/// <param name="By">Who ordered it.</param>
/// <param name="At">When.</param>
public sealed record DrainDto(Guid By, DateTimeOffset At);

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
