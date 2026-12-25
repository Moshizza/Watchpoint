namespace Watchpoint.Commands.Contracts;

/// <summary>What this node has still to write to the audit trail about commands (spec CMD §6.1).</summary>
/// <param name="Waiting">The records that wait.</param>
/// <param name="Since">When the oldest of them was made, if any waits.</param>
/// <param name="Lost">The records given up since the start of the service: the queue was full, or the service stopped and the audit took nothing.</param>
public sealed record CommandAuditBacklog(int Waiting, DateTimeOffset? Since, long Lost);

/// <summary>Reads the backlog of the audit of commands, for the health dashboard.</summary>
public interface ICommandAuditStatistics
{
    /// <summary>Reads it now.</summary>
    /// <returns>The backlog.</returns>
    CommandAuditBacklog Read();
}
