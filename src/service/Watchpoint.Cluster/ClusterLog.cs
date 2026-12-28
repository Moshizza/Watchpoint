using Microsoft.Extensions.Logging;

namespace Watchpoint.Cluster;

/// <summary>Log events of the cluster module (spec CLU §12, ids 3500–3599).</summary>
internal static partial class ClusterLog
{
    [LoggerMessage(EventId = 3500, Level = LogLevel.Information, Message = "Node {Node} joined with roles {Roles} (version {Version})")]
    public static partial void NodeJoined(ILogger logger, Guid node, string roles, string version);

    [LoggerMessage(EventId = 3501, Level = LogLevel.Warning, Message = "Node {Node} unreachable")]
    public static partial void NodeUnreachable(ILogger logger, Guid node);

    [LoggerMessage(EventId = 3502, Level = LogLevel.Critical, Message = "Quorum lost; node isolated, all owned work stopped")]
    public static partial void QuorumLost(ILogger logger);

    [LoggerMessage(EventId = 3503, Level = LogLevel.Information, Message = "Quorum regained")]
    public static partial void QuorumRegained(ILogger logger);

    [LoggerMessage(EventId = 3504, Level = LogLevel.Error, Message = "Node does not join the cluster: {Reason}")]
    public static partial void JoinBlocked(ILogger logger, string reason);

    [LoggerMessage(EventId = 3505, Level = LogLevel.Information, Message = "Node {Node} left the cluster")]
    public static partial void NodeLeft(ILogger logger, Guid node);

    [LoggerMessage(EventId = 3506, Level = LogLevel.Warning, Message = "Heartbeat failed: {Reason}")]
    public static partial void HeartbeatFailed(ILogger logger, string reason);

    [LoggerMessage(EventId = 3507, Level = LogLevel.Warning, Message = "No cluster quorum {Seconds} s after the start: the node waits for the KV and is read-only")]
    public static partial void QuorumNotReached(ILogger logger, long seconds);

    [LoggerMessage(EventId = 3510, Level = LogLevel.Information, Message = "Lease {Key} acquired by {Node} token {Token}")]
    public static partial void LeaseAcquired(ILogger logger, string key, Guid node, ulong token);

    [LoggerMessage(EventId = 3511, Level = LogLevel.Warning, Message = "Lease {Key} lost by {Node}")]
    public static partial void LeaseLost(ILogger logger, string key, Guid node);

    [LoggerMessage(EventId = 3512, Level = LogLevel.Warning, Message = "Lease {Key} reached its local deadline without renewal; its work is stopped")]
    public static partial void LeaseDeadline(ILogger logger, string key);

    [LoggerMessage(EventId = 3513, Level = LogLevel.Information, Message = "Lease {Key} released")]
    public static partial void LeaseReleased(ILogger logger, string key);

    [LoggerMessage(EventId = 3520, Level = LogLevel.Information, Message = "Failover of {Partitions} partitions and {Connections} connections completed in {ElapsedMs} ms")]
    public static partial void FailoverCompleted(ILogger logger, int partitions, int connections, long elapsedMs);

    [LoggerMessage(EventId = 3530, Level = LogLevel.Information, Message = "Rebalance moves {Key} from {From} to {To}")]
    public static partial void MoveDecided(ILogger logger, string key, Guid from, Guid to);

    [LoggerMessage(EventId = 3531, Level = LogLevel.Information, Message = "Lease {Key} handed over after {ElapsedMs} ms")]
    public static partial void HandedOver(ILogger logger, string key, double elapsedMs);

    [LoggerMessage(EventId = 3532, Level = LogLevel.Warning, Message = "The work of {Key} did not finish within {Seconds} s; it is given away as after a failure")]
    public static partial void HandoverTimedOut(ILogger logger, string key, double seconds);

    [LoggerMessage(EventId = 3533, Level = LogLevel.Warning, Message = "A module could not finish the work of {Key}; it is given away as after a failure")]
    public static partial void HandoverFailed(ILogger logger, string key, Exception exception);

    [LoggerMessage(EventId = 3521, Level = LogLevel.Warning, Message = "Stale fencing token {Token} rejected for {Key}")]
    public static partial void StaleToken(ILogger logger, ulong token, string key);

    [LoggerMessage(EventId = 3534, Level = LogLevel.Information, Message = "Move of {Key} from {From} to {To} ordered by {User}")]
    public static partial void MoveOrdered(ILogger logger, string key, Guid from, Guid to, Guid user);

    [LoggerMessage(EventId = 3535, Level = LogLevel.Information, Message = "Node {Node} is {State} now")]
    public static partial void NodeWorks(ILogger logger, Guid node, Contracts.NodeState state);

    [LoggerMessage(EventId = 3540, Level = LogLevel.Error, Message = "Cluster loop {Loop} failed; restarting")]
    public static partial void LoopFailed(ILogger logger, string loop, Exception exception);

    [LoggerMessage(EventId = 3541, Level = LogLevel.Warning, Message = "The NATS connection of the cluster did not close cleanly: {Reason}")]
    public static partial void ConnectionCloseFailed(ILogger logger, string reason);

    [LoggerMessage(EventId = 3550, Level = LogLevel.Information, Message = "Join token {Token} created by {User}, valid until {ExpiresAt}")]
    public static partial void JoinTokenCreated(ILogger logger, Guid token, DateTimeOffset expiresAt, Guid user);

    [LoggerMessage(EventId = 3551, Level = LogLevel.Information, Message = "Node {Node} ({Name}) at {Address} got its certificates and the secrets of the cluster")]
    public static partial void JoinAnswered(ILogger logger, Guid node, string name, string address);

    [LoggerMessage(EventId = 3552, Level = LogLevel.Warning, Message = "Request to join from {Address} refused: {Reason}")]
    public static partial void JoinRefused(ILogger logger, string address, string reason);

    [LoggerMessage(EventId = 3553, Level = LogLevel.Warning, Message = "The event log server did not take the list of the known nodes: the one of before stays in force, tried again")]
    public static partial void PeersNotApplied(ILogger logger, Exception exception);

    /// <summary>Says that the licence does not cover this node, or does again.</summary>
    public static void StandbyChanged(ILogger logger, bool standby, DateTimeOffset? until)
    {
        if (standby)
        {
            Standby(logger, until);
        }
        else
        {
            StandbyEnded(logger);
        }
    }

    /// <summary>Says that a node on standby works, or does not any more.</summary>
    public static void StandbyCovers(ILogger logger, bool covers)
    {
        if (covers)
        {
            StandbyWorks(logger);
        }
        else
        {
            StandbyRests(logger);
        }
    }

    [LoggerMessage(EventId = 3557, Level = LogLevel.Warning, Message = "The licence does not cover this node: it is on standby and works only when no other node can; it has until {Until} to get a licence")]
    private static partial void Standby(ILogger logger, DateTimeOffset? until);

    [LoggerMessage(EventId = 3558, Level = LogLevel.Information, Message = "The licence covers this node: it is not on standby any more")]
    private static partial void StandbyEnded(ILogger logger);

    [LoggerMessage(EventId = 3559, Level = LogLevel.Warning, Message = "No other node can work: this one takes over although it is on standby")]
    private static partial void StandbyWorks(ILogger logger);

    [LoggerMessage(EventId = 3560, Level = LogLevel.Information, Message = "This node is on standby and has given its work back")]
    private static partial void StandbyRests(ILogger logger);

    [LoggerMessage(EventId = 3556, Level = LogLevel.Information, Message = "The event log server took the list of the known nodes: {Count}")]
    public static partial void PeersApplied(ILogger logger, int count);

    [LoggerMessage(EventId = 3554, Level = LogLevel.Critical, Message = "This node {Node} was removed from the cluster: the others do not let it in any more")]
    public static partial void SelfRemoved(ILogger logger, Guid node);

    [LoggerMessage(EventId = 3555, Level = LogLevel.Warning, Message = "Node {Node} ({Name}) removed from the cluster, out of the majority of the event log: {Counted}. It still knows the secrets of the site")]
    public static partial void NodeRemoved(ILogger logger, Guid node, string name, bool counted);

    [LoggerMessage(EventId = 3561, Level = LogLevel.Warning, Message = "The bucket {Bucket} that carries files between the nodes does not answer, it is made again: {Reason}")]
    public static partial void FileBucketRenewed(ILogger logger, string bucket, string reason);

    [LoggerMessage(EventId = 3562, Level = LogLevel.Information, Message = "Parts of a file that was not sent stay in the bucket {Bucket} for an hour at most: {Reason}")]
    public static partial void FilePartsLeft(ILogger logger, string bucket, string reason);

    [LoggerMessage(EventId = 3563, Level = LogLevel.Information, Message = "Node joins the cluster as soon as its registry is loaded")]
    public static partial void JoinWaits(ILogger logger);
}
