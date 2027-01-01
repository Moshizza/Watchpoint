namespace Watchpoint.State.Contracts;

/// <summary>
/// The states of one partition (spec STA §5), for a partition subscriber that remembers what was before: after a restart, and when a node
/// gains a partition, it takes its memory from here in <c>OnRecoveryCompleted</c> (spec PIP §7.4). The states are then those after the replay.
/// </summary>
public interface IPartitionStates
{
    /// <summary>Gets the state of every device and server of a partition.</summary>
    /// <param name="partition">The partition, 0…63.</param>
    /// <returns>The states, in no particular order.</returns>
    IEnumerable<DeviceState> OfPartition(int partition);
}
