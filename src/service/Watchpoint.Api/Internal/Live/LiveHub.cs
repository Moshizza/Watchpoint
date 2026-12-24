using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Identity.Contracts;

namespace Watchpoint.Api.Internal.Live;

/// <summary>The SignalR hub at <c>/hub/v1</c> (spec API §8): a thin shell over <see cref="LiveConnection"/>.</summary>
internal sealed class LiveHub(
    LiveConnections connections,
    IHubContext<LiveHub, ILiveHubClient> context,
    IEnumerable<ILiveTopic> topics,
    IOptions<LiveOptions> options,
    TimeProvider time,
    ISessionRegistry sessions,
    ITokenService tokens,
    LiveMetrics metrics,
    IEnumerable<IApiWriteGate> gates,
    ILoggerFactory loggers) : Hub<ILiveHubClient>, ILiveHubServer
{
    public const string Path = "/hub/v1";

    public override Task OnConnectedAsync()
    {
        var http = Context.GetHttpContext() ?? throw new InvalidOperationException("The live hub needs HTTP.");
        var user = http.CurrentUser();
        var deps = new LiveDependencies(
            topics.ToDictionary(t => t.Name, StringComparer.Ordinal), options.Value, time, sessions, loggers.CreateLogger("Watchpoint.Api.Live"), metrics, connections.FeedEpoch, [.. gates]);
        var expires = (user as Auth.CurrentUser)?.Claims?.ExpiresAt ?? DateTimeOffset.MaxValue;
        var connection = new LiveConnection(Context.ConnectionId, user, expires, context.Clients.Client(Context.ConnectionId), Context.Abort, deps);
        if (!user.IsAuthenticated || !connections.TryAdd(connection))
        {
            // The gate refuses these before they get here; this covers a race between two connects.
            Context.Abort();
            return Task.CompletedTask;
        }

        var session = user.SessionId.ToString();
        var kind = user.ClientKind.ToString();
        ApiLog.LiveOpened(deps.Logger, Context.ConnectionId, session, kind);
        connection.Start();
        return Task.CompletedTask;
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        if (connections.Remove(Context.ConnectionId) is { } connection)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    public Task<SubscribeResult> Subscribe(SubscriptionRequest request) => Current().SubscribeAsync(request, Context.ConnectionAborted);

    public Task<SubscribeResult> UpdateSubscription(string subscriptionId, SubscriptionRequest request) =>
        Current().UpdateAsync(subscriptionId, request, Context.ConnectionAborted);

    public Task Unsubscribe(string subscriptionId) => Current().UnsubscribeAsync(subscriptionId);

    public async Task RenewToken(string accessToken)
    {
        var user = Current().User;
        var validated = await tokens.ValidateAccessTokenAsync(accessToken).ConfigureAwait(false);
        if (!validated.TryGetValue(out var claims, out var error))
        {
            throw new HubException(error.Code.Value);
        }

        if (claims.SessionId != user.SessionId || claims.UserId != user.UserId)
        {
            throw new HubException(IdentityErrors.TokenInvalid().Code.Value);
        }

        Current().RenewToken(claims.ExpiresAt);
    }

    public Task<long> Ping(long clientTime) => Task.FromResult(time.GetUtcNow().ToUnixTimeMilliseconds());

    // A connection that is being closed does no more work for its session.
    private LiveConnection Current() =>
        connections.Get(Context.ConnectionId) is { IsClosing: false } connection ? connection : throw new HubException("api.live.connection_closed");
}
