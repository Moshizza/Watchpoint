using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Cluster.Internal.Kv;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Cluster.Internal.Membership;

/// <summary>A node in <c>wp_nodes</c>: known, or removed.</summary>
internal sealed record PeerValue(Guid Id, string Name, string? Key, string Server, DateTimeOffset? RemovedAt = null, Guid? RemovedBy = null, DateTimeOffset? AcknowledgedAt = null);

/// <summary>
/// The known nodes of the cluster (spec CLU §4.2), in the KV bucket <c>wp_nodes</c>, and what the server of this node lets in because of it. A node is let in
/// when the bucket names it, and shut out only when the bucket says that it was removed: a bucket that is read half, or is empty, cuts nobody off.
/// </summary>
internal sealed class PeerDirectory(IClusterKv nodes, IClusterPeers? link, ClusterNodeIdentity self, ClusterSettings settings, TimeProvider time, ILogger logger) : IClusterNodesStatus, IDisposable
{
    /// <summary>How often the age of the certificate is looked at.</summary>
    public static readonly TimeSpan RenewInterval = TimeSpan.FromDays(1);

    private const int MaxAttempts = 5;
    private readonly SemaphoreSlim _applying = new(1, 1);
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, PeerValue> _nodes = [];
    private readonly Channel<bool> _again = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private bool _shutOut;
    private bool _refused;

    /// <summary>Gets the removed nodes.</summary>
    public IReadOnlyList<RemovedNode> Removed
    {
        get
        {
            lock (_gate)
            {
                return [.. _nodes.Values.Where(n => n.RemovedAt is not null).OrderBy(n => n.RemovedAt).Select(n => new RemovedNode(n.Id, n.Name, n.RemovedAt!.Value, n.AcknowledgedAt))];
            }
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<RemovedNode> Unacknowledged => [.. Removed.Where(n => n.AcknowledgedAt is null)];

    /// <summary>Gets a value indicating whether the server of this node can let in another one: it checks keys, and its log is the one of a cluster (CLU §4.3).</summary>
    public bool CanLetIn => link is null || link.Self is not null;

    /// <summary>Gets the nodes to let in: those of before and of the bucket, without the removed ones.</summary>
    public IReadOnlyList<ClusterPeer> Peers
    {
        get
        {
            lock (_gate)
            {
                var peers = (link?.Known ?? []).Where(p => !(_nodes.TryGetValue(p.Id, out var n) && n.RemovedAt is not null)).ToDictionary(p => p.Id);
                foreach (var node in _nodes.Values.Where(n => n is { RemovedAt: null, Key: not null }))
                {
                    peers[node.Id] = new ClusterPeer(node.Id, node.Name, node.Key!, node.Server);
                }

                return [.. peers.Values.OrderBy(p => p.Id)];
            }
        }
    }

    /// <inheritdoc />
    public async Task<int?> CountServersAsync(CancellationToken ct) => link is null ? null : await link.CountServersAsync(ct).ConfigureAwait(false);

    /// <summary>Enters a node that joins; one that was removed before under the same id is known again.</summary>
    /// <param name="peer">The node.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>Success or <c>cluster.no_quorum</c>.</returns>
    public Task<Result> AddAsync(ClusterPeer peer, CancellationToken ct) =>
        WriteAsync(peer.Id, _ => new PeerValue(peer.Id, peer.Name, peer.Key, peer.Server), ct);

    /// <summary>Shuts a node out.</summary>
    /// <param name="id">The node.</param>
    /// <param name="name">Its name, when it is not in the bucket.</param>
    /// <param name="by">Who removed it.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>Success or <c>cluster.no_quorum</c>.</returns>
    public Task<Result> RemoveAsync(Guid id, string name, Guid by, CancellationToken ct) => WriteAsync(
        id, before => before?.RemovedAt is not null ? before : new PeerValue(id, before?.Name ?? name, null, before?.Server ?? id.ToString(), time.GetUtcNow(), by), ct);

    /// <summary>Notes that somebody knows what a removed node still has.</summary>
    /// <param name="id">The node.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>Success, <c>cluster.node.not_found</c> when no removed node waits for it, or <c>cluster.no_quorum</c>.</returns>
    public async Task<Result> AcknowledgeAsync(Guid id, CancellationToken ct) =>
        Unacknowledged.Any(n => n.Id == id)
            ? await WriteAsync(id, before => before is { RemovedAt: not null, AcknowledgedAt: null } ? before with { AcknowledgedAt = time.GetUtcNow() } : before, ct).ConfigureAwait(false)
            : ClusterErrors.NodeNotFound(Kernel.Ids.NodeId.From(id));

    /// <summary>The name of a node's event log server.</summary>
    /// <param name="id">The node.</param>
    /// <returns>The name.</returns>
    public string ServerOf(Guid id)
    {
        lock (_gate)
        {
            return _nodes.TryGetValue(id, out var node) ? node.Server : link?.Known.FirstOrDefault(p => p.Id == id)?.Server ?? id.ToString();
        }
    }

    /// <summary>Tries again what a change could not apply at once.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task that completes when cancelled.</returns>
    public async Task RetryAsync(CancellationToken ct)
    {
        await foreach (var _ in _again.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            await ApplyToServerAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>Once a day: the certificate of this node may have been renewed, also when it runs for years and the list never changes.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task that completes when cancelled.</returns>
    public async Task RenewAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(RenewInterval, time);
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            await ApplyToServerAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>Follows the bucket until cancelled, and lets the server of this node in line with it.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task that completes when cancelled.</returns>
    public async Task FollowAsync(CancellationToken ct)
    {
        await PublishSelfAsync(ct).ConfigureAwait(false);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await foreach (var entry in nodes.WatchAsync(">", ct).ConfigureAwait(false))
                {
                    if (Apply(entry))
                    {
                        await ApplyToServerAsync(ct).ConfigureAwait(false);
                    }
                }
            }
            catch (KvUnavailableException)
            {
                await Task.Delay(settings.HeartbeatInterval, time, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Takes an entry of the bucket.</summary>
    /// <param name="entry">The entry.</param>
    /// <returns>Whether it says something new.</returns>
    internal bool Apply(KvEntry entry)
    {
        if (entry.Deleted || Decode(entry) is not { } value || !Guid.TryParse(entry.Key, out var id) || id != value.Id)
        {
            return false;
        }

        lock (_gate)
        {
            if (_nodes.TryGetValue(id, out var before) && before == value)
            {
                return false;
            }

            _nodes[id] = value;
            return true;
        }
    }

    /// <summary>Applies the list to the server of this node; tried again until it takes it. One at a time: the last list wins.</summary>
    internal async Task ApplyToServerAsync(CancellationToken ct)
    {
        await _applying.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await ApplyInTurnAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _applying.Release();
        }
    }

    public void Dispose() => _applying.Dispose();

    private async Task ApplyInTurnAsync(CancellationToken ct)
    {
        if (link?.Self is not { } own)
        {
            return;
        }

        while (true)
        {
            var peers = Peers;
            if (peers.All(p => p.Id != own.Id))
            {
                // Removed by the others. Its routes are cut from their side; what it does alone, the quorum monitor stops.
                if (!_shutOut)
                {
                    _shutOut = true;
                    ClusterLog.SelfRemoved(logger, own.Id);
                }

                return;
            }

            _shutOut = false;
            try
            {
                await link.ApplyAsync(peers, ct).ConfigureAwait(false);
                if (_refused)
                {
                    _refused = false;
                    ClusterLog.PeersApplied(logger, peers.Count);
                }

                return;
            }
#pragma warning disable CA1031 // Whatever the server answers: a removed node must not stay connected because of one failed attempt.
            catch (Exception ex) when (!ct.IsCancellationRequested)
#pragma warning restore CA1031
            {
                if (!_refused)
                {
                    _refused = true;
                    ClusterLog.PeersNotApplied(logger, ex);
                }

                await Task.Delay(settings.HeartbeatInterval, time, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>For whoever changed the list and waits for the answer: when the server does not take it at once, the loop goes on trying.</summary>
    private async Task ApplyOnceAsync(CancellationToken ct)
    {
        try
        {
            if (link?.Self is { } own && Peers is var peers && peers.Any(p => p.Id == own.Id))
            {
                await _applying.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await link.ApplyAsync(peers, ct).ConfigureAwait(false);
                }
                finally
                {
                    _applying.Release();
                }
            }
        }
#pragma warning disable CA1031 // As above.
        catch (Exception ex) when (!ct.IsCancellationRequested)
#pragma warning restore CA1031
        {
            ClusterLog.PeersNotApplied(logger, ex);
            _again.Writer.TryWrite(true);
        }
    }

    /// <summary>The nodes that were there before anybody joined are in the bucket too.</summary>
    private async Task PublishSelfAsync(CancellationToken ct)
    {
        while (link?.Self is { } own)
        {
            try
            {
                await nodes.CreateAsync(own.Id.ToString("D"), Encode(new PeerValue(own.Id, self.Name, own.Key, own.Server)), ct).ConfigureAwait(false);
                return;
            }
            catch (KvConflictException)
            {
                return;
            }
            catch (KvUnavailableException)
            {
                await Task.Delay(settings.HeartbeatInterval, time, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<Result> WriteAsync(Guid id, Func<PeerValue?, PeerValue?> change, CancellationToken ct)
    {
        var key = id.ToString("D");
        try
        {
            for (var attempt = 0; attempt < MaxAttempts; attempt++)
            {
                var entry = await nodes.GetAsync(key, ct).ConfigureAwait(false);
                var before = entry is null || entry.Deleted ? null : Decode(entry);
                if (change(before) is not { } value || value == before)
                {
                    return Result.Success();
                }

                try
                {
                    var revision = entry is null || entry.Deleted
                        ? await nodes.CreateAsync(key, Encode(value), ct).ConfigureAwait(false)
                        : await nodes.UpdateAsync(key, Encode(value), entry.Revision, ct).ConfigureAwait(false);
                    Apply(new KvEntry(key, Encode(value), revision, Deleted: false));
                    await ApplyOnceAsync(ct).ConfigureAwait(false);
                    return Result.Success();
                }
                catch (KvConflictException)
                {
                    // Changed on another node meanwhile: again, on what is there now.
                }
            }
        }
        catch (KvUnavailableException)
        {
        }

        return ClusterErrors.NoQuorum();
    }

    private static byte[] Encode(PeerValue value) => JsonSerializer.SerializeToUtf8Bytes(value, ClusterJsonContext.Default.PeerValue);

    private static PeerValue? Decode(KvEntry entry)
    {
        try
        {
            return JsonSerializer.Deserialize(entry.Value.Span, ClusterJsonContext.Default.PeerValue);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
