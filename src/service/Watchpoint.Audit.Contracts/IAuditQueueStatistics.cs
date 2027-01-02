namespace Watchpoint.Audit.Contracts;

/// <summary>What a module of this node has still to hand to the audit (<see cref="AuditOutbox"/>).</summary>
/// <param name="Waiting">The records that wait.</param>
/// <param name="Since">When the oldest of them was made, if any waits.</param>
/// <param name="Lost">The records given up since the start of the service: the queue was full, or the service stopped and the audit took nothing.</param>
public sealed record AuditQueueBacklog(int Waiting, DateTimeOffset? Since, long Lost);

/// <summary>Reads the backlog of a module with a queue of its own before the audit, for the health dashboard. Each such module registers one.</summary>
public interface IAuditQueueStatistics
{
    /// <summary>Reads it now.</summary>
    /// <returns>The backlog.</returns>
    AuditQueueBacklog Read();
}
