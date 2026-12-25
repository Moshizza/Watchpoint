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

    [LoggerMessage(EventId = 3521, Level = LogLevel.Warning, Message = "Stale fencing token {Token} rejected for {Key}")]
    public static partial void StaleToken(ILogger logger, ulong token, string key);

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
}
