using Watchpoint.Cluster.Contracts;

namespace Watchpoint.Cluster.Internal.Membership;

/// <summary>
/// Compares the time a heartbeat was written with the time it arrived. On its way a heartbeat only gets older, so the youngest one of the last
/// <see cref="Window"/> is nearest to the truth: a slow moment of the event log is no offset, unless it lasts that long.
/// </summary>
internal sealed class PeerClocks(ClusterSettings settings, TimeProvider time) : IClusterClocks
{
    /// <summary>How many heartbeats of a node count.</summary>
    internal const int Window = 15;

    /// <summary>Fewer say nothing: the first ones after a start or a cut can be old.</summary>
    internal const int Needed = 5;

    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Peer> _peers = [];

    public IReadOnlyList<PeerClock> Offsets
    {
        get
        {
            lock (_gate)
            {
                return [.. _peers.Values.Where(p => p.Offsets.Count >= Needed && time.GetElapsedTime(p.SeenAt) < settings.UnreachableAfter)
                    .OrderBy(p => p.Name, StringComparer.Ordinal).Select(p => new PeerClock(p.Name, p.Offsets.Max()))];
            }
        }
    }

    /// <summary>Takes a heartbeat of another node.</summary>
    /// <param name="node">What it says.</param>
    /// <param name="received">When it arrived, by the clock of this node.</param>
    public void Seen(NodeInfo node, DateTimeOffset received)
    {
        lock (_gate)
        {
            if (node.State == NodeState.Left)
            {
                _peers.Remove(node.Id.Value);
                return;
            }

            if (!_peers.TryGetValue(node.Id.Value, out var peer) || node.LastHeartbeat < peer.Sent)
            {
                // New, or its clock was set back: what was measured before is over.
                _peers[node.Id.Value] = peer = new Peer(node.Name);
            }
            else if (node.LastHeartbeat == peer.Sent)
            {
                // The same one again, after the watch was opened anew.
                return;
            }

            peer.Sent = node.LastHeartbeat;
            peer.SeenAt = time.GetTimestamp();
            peer.Offsets.Enqueue(node.LastHeartbeat - received);
            if (peer.Offsets.Count > Window)
            {
                peer.Offsets.Dequeue();
            }
        }
    }

    private sealed class Peer(string name)
    {
        public string Name { get; } = name;

        public DateTimeOffset Sent { get; set; }

        public long SeenAt { get; set; }

        public Queue<TimeSpan> Offsets { get; } = new();
    }
}
