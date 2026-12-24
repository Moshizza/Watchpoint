namespace Watchpoint.Identity.Contracts;

/// <summary>Read-only figures of the sign-ins this node refused: counts only, no names or addresses (spec HLT §5).</summary>
public interface IIdentityStatistics
{
    /// <summary>The password sign-ins this node refused in the last hour, since its start at the earliest.</summary>
    /// <returns>The count.</returns>
    long FailedSignInsLastHour();
}
