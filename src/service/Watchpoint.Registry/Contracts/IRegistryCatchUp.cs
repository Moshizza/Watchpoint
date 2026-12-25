namespace Watchpoint.Registry.Contracts;

/// <summary>
/// Brings the registry of this node to what the other nodes of the cluster wrote (REG §7.1), for whoever meets something the node does not know
/// and cannot wait for the next comparison.
/// </summary>
public interface IRegistryCatchUp
{
    /// <summary>Gets whether other nodes write the registry too. Alone, what is unknown does not exist.</summary>
    bool HasOtherNodes { get; }

    /// <summary>
    /// Compares the revision and reads what is missing. The comparison begins after the call; callers at the same time share one, so a flood of
    /// calls costs one small query after the other.
    /// </summary>
    /// <param name="ct">Cancels waiting.</param>
    /// <returns>A task that completes when this node knows everything written before the call; it fails when the database cannot be read.</returns>
    Task CatchUpAsync(CancellationToken ct);
}
