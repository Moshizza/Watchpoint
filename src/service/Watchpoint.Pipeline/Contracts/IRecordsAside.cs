namespace Watchpoint.Pipeline.Contracts;

/// <summary>
/// The records of devices and servers this node does not know yet (spec PIP §7.6): they wait beside their partition, which goes on.
/// </summary>
public interface IRecordsAside
{
    /// <summary>Gets the number of records that wait on this node.</summary>
    int Count { get; }

    /// <summary>Gets the values that were given up because too many records waited, since this node started.</summary>
    long Dropped { get; }

    /// <summary>
    /// Whether records of a partition wait. No position of the partition may be stored meanwhile: after a stop the log must give them again.
    /// </summary>
    /// <param name="partition">The partition.</param>
    /// <returns><see langword="true"/> when some wait.</returns>
    bool Any(int partition);

    /// <summary>
    /// The stored snapshots of a gained partition replaced everything this node held of it: its recovery reads what waits from the log, or the
    /// snapshot has it. Not called when the memory was kept: that went past the records that wait, and the log does not give them again.
    /// </summary>
    /// <param name="partition">The partition; its worker does not run.</param>
    void Loaded(int partition);
}
