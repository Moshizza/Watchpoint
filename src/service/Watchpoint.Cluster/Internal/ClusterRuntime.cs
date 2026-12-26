using Microsoft.Extensions.Logging;
using NATS.Client.Core;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Cluster.Internal.Kv;
using Watchpoint.Cluster.Internal.Leases;
using Watchpoint.Cluster.Internal.Membership;
using Watchpoint.Cluster.Internal.Ownership;
using Watchpoint.Cluster.Internal.Placement;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Cluster.Internal;

/// <summary>The cluster buckets (spec CLU §4–§5), opened by <see cref="ClusterRuntime"/>.</summary>
/// <param name="Leases"><c>wp_leases</c>.</param>
/// <param name="Members"><c>wp_members</c>.</param>
/// <param name="JoinTokens"><c>wp_join_tokens</c>.</param>
/// <param name="Nodes"><c>wp_nodes</c>.</param>
/// <param name="Placement"><c>wp_placement</c>.</param>
internal sealed record ClusterBuckets(DeferredClusterKv Leases, DeferredClusterKv Members, DeferredClusterKv JoinTokens, DeferredClusterKv Nodes, DeferredClusterKv Placement)
{
    public static ClusterBuckets For(ClusterSettings settings) => new(
        new DeferredClusterKv(settings.BucketPrefix + "leases"),
        new DeferredClusterKv(settings.BucketPrefix + "members"),
        new DeferredClusterKv(settings.BucketPrefix + "join_tokens"),
        new DeferredClusterKv(settings.BucketPrefix + "nodes"),
        new DeferredClusterKv(settings.BucketPrefix + "placement"));

    public IEnumerable<DeferredClusterKv> All => [Leases, Members, JoinTokens, Nodes, Placement];
}

/// <summary>
/// Runs the cluster on its own NATS connection, so that renewals do not queue behind log traffic (spec CLU §4–§6): opens
/// the buckets (retrying until JetStream answers), then heartbeats, both watches, lease renewal and ownership. Until the
/// buckets are open every write fails, which the quorum monitor counts like any other failure.
/// </summary>
internal sealed class ClusterRuntime(
    Func<NatsOpts> natsOptions,
    ClusterSettings settings,
    ClusterBuckets buckets,
    JetStreamLeaseManager leases,
    LeaseRenewer renewer,
    MembershipService membership,
    OwnershipService ownership,
    PeerDirectory peers,
    PlacementMoves moves,
    PlacementOrders orders,
    Func<CancellationToken, Task> rebalance,
    TimeProvider time,
    ILogger<ClusterRuntime> logger,
    IEventLogServers? servers = null) : IClusterLifecycle, IAsyncDisposable
{
    private readonly CancellationTokenSource _stopping = new();
    private readonly CancellationTokenSource _ownershipStopping = new();
    private readonly List<Task> _loops = [];
    private Task? _ownershipLoop;
    private NatsConnection? _connection;
    private int _started;

    public Task StartAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _started, 1) == 1)
        {
            return Task.CompletedTask;
        }

        _connection = new NatsConnection(natsOptions());
        var stop = _stopping.Token;
        _loops.Add(Loop("open", OpenAsync, stop, untilDone: true));
        _loops.Add(Loop("membership", membership.RunAsync, stop));
        _loops.Add(Loop("members-watch", membership.FollowAsync, stop));
        _loops.Add(Loop("leases-watch", leases.FollowAsync, stop));
        _loops.Add(Loop("nodes-watch", peers.FollowAsync, stop));
        _loops.Add(Loop("nodes-retry", peers.RetryAsync, stop));
        _loops.Add(Loop("nodes-renew", peers.RenewAsync, stop));
        _loops.Add(Loop("renewal", renewer.RunAsync, stop));
        _loops.Add(Loop("moves-watch", moves.FollowAsync, stop));
        _loops.Add(Loop("orders-watch", orders.FollowAsync, stop));
        _ownershipLoop = Task.WhenAll(
            Loop("ownership", ownership.RunAsync, _ownershipStopping.Token), Loop("handover", ownership.RunHandoversAsync, _ownershipStopping.Token), Loop("rebalance", rebalance, _ownershipStopping.Token));
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _started) == 0 || _stopping.IsCancellationRequested)
        {
            return;
        }

        // No new acquisitions, then hand the leases over at once instead of letting them expire (spec CLU §10 drain order).
        await _ownershipStopping.CancelAsync().ConfigureAwait(false);
        await WhenStopped([_ownershipLoop!]).ConfigureAwait(false);
        if (buckets.Leases.IsOpen)
        {
            try
            {
                await ownership.ReleaseAllAsync(ct).ConfigureAwait(false);
                await membership.LeaveAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Out of time: the leases expire on their own.
            }
        }

        await _stopping.CancelAsync().ConfigureAwait(false);
        await WhenStopped(_loops).ConfigureAwait(false);
        if (_connection is not null)
        {
            try
            {
                await _connection.DisposeAsync().ConfigureAwait(false);
            }
            catch (NatsException ex)
            {
                // The client could not write its last messages; it closed the socket already.
                ClusterLog.ConnectionCloseFailed(logger, ex.Message);
            }

            _connection = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        _stopping.Dispose();
        _ownershipStopping.Dispose();
    }

    private async Task OpenAsync(CancellationToken ct)
    {
        foreach (var bucket in buckets.All)
        {
            while (!bucket.IsOpen)
            {
                try
                {
                    bucket.Open(await JetStreamClusterKv.OpenAsync(_connection!, bucket.Bucket, settings.Replicas, ct, servers).ConfigureAwait(false));
                }
                catch (KvUnavailableException)
                {
                    await Task.Delay(settings.RenewInterval, time, ct).ConfigureAwait(false);
                }
            }
        }
    }

    private Task Loop(string name, Func<CancellationToken, Task> body, CancellationToken ct, bool untilDone = false) => Task.Run(
        async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await body(ct).ConfigureAwait(false);
                    if (untilDone)
                    {
                        return;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    ClusterLog.LoopFailed(logger, name, ex);
                    try
                    {
                        await Task.Delay(settings.RenewInterval, time, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                }
            }
        },
        CancellationToken.None);

    private static async Task WhenStopped(IEnumerable<Task> tasks)
    {
        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }
}
