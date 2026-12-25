namespace Watchpoint.Audit.Contracts;

/// <summary>The records this node has taken and that are not in the trail yet.</summary>
/// <param name="Waiting">In memory, until the database takes them.</param>
/// <param name="Since">Since when they wait, if any does.</param>
/// <param name="InFiles">Written to a fallback file since the start of the service: read in at its next start (spec AUD §5).</param>
public sealed record AuditBacklog(int Waiting, DateTimeOffset? Since, int InFiles);

/// <summary>What the health dashboard shows of the audit: the last verification of the chain, and what waits to be written (spec HLT §5).</summary>
public interface IAuditStatistics
{
    /// <summary>
    /// Whether the last verification found the chains intact; null when none ran yet, or the last one is older than three
    /// verification intervals.
    /// </summary>
    bool? ChainValid { get; }

    /// <summary>Gets what waits to be written.</summary>
    AuditBacklog Backlog { get; }
}
