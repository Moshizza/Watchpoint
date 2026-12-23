namespace Watchpoint.Health.Contracts;

/// <summary>The status of a health item, a node or the whole site (spec HLT §4).</summary>
public enum HealthStatus
{
    /// <summary>Within every threshold.</summary>
    Ok,

    /// <summary>A warning threshold is breached, or the item reports a degraded state.</summary>
    Warning,

    /// <summary>An error threshold is breached, or the item reports a failed state.</summary>
    Error,

    /// <summary>The item could not be measured (collector failure, stale node snapshot).</summary>
    Unknown,
}

/// <summary>Ordering and combination of <see cref="HealthStatus"/> values.</summary>
public static class HealthStatuses
{
    /// <summary>The severity rank used to combine statuses: Ok &lt; Unknown &lt; Warning &lt; Error.</summary>
    /// <param name="status">The status.</param>
    /// <returns>The rank, 0 for <see cref="HealthStatus.Ok"/> up to 3 for <see cref="HealthStatus.Error"/>.</returns>
    public static int Rank(this HealthStatus status) => status switch
    {
        HealthStatus.Ok => 0,
        HealthStatus.Unknown => 1,
        HealthStatus.Warning => 2,
        HealthStatus.Error => 3,
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, null),
    };

    /// <summary>The worst of two statuses by <see cref="Rank"/>.</summary>
    /// <param name="a">The first status.</param>
    /// <param name="b">The second status.</param>
    /// <returns>The status with the higher rank.</returns>
    public static HealthStatus Worst(HealthStatus a, HealthStatus b) => a.Rank() >= b.Rank() ? a : b;

    /// <summary>The worst status of a set, <see cref="HealthStatus.Ok"/> when empty.</summary>
    /// <param name="statuses">The statuses.</param>
    /// <returns>The worst status.</returns>
    public static HealthStatus Worst(IEnumerable<HealthStatus> statuses)
    {
        ArgumentNullException.ThrowIfNull(statuses);
        return statuses.Aggregate(HealthStatus.Ok, Worst);
    }
}
