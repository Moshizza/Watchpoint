namespace Watchpoint.Audit.Contracts;

/// <summary>Read-only result of the last verification of the audit chain (spec HLT §5).</summary>
public interface IAuditStatistics
{
    /// <summary>
    /// Whether the last verification found the chains intact; null when none ran yet, or the last one is older than three
    /// verification intervals.
    /// </summary>
    bool? ChainValid { get; }
}
