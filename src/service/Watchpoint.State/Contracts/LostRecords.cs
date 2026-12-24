namespace Watchpoint.State.Contracts;

/// <summary>Whether stored snapshots still hold positions of an event log that was lost or restored (spec STA §8.4).</summary>
public interface ILostRecordsStatus
{
    /// <summary>Gets a value indicating whether a partition of this node has not written a snapshot against the new stream yet.</summary>
    bool Pending { get; }
}

/// <summary>Told once per recovery and stream that stored positions are not in it (spec STA §8.4); implemented by the system events.</summary>
public interface ILostRecordsReport
{
    /// <summary>Records for the operator that records may be missing.</summary>
    /// <param name="stream">The stream, <c>WP_LOG</c> or <c>WP_SYS</c>.</param>
    /// <param name="oldPosition">The highest stored position that is not in it.</param>
    /// <param name="newPosition">Where that one goes on.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task.</returns>
    ValueTask ReportAsync(string stream, long oldPosition, long newPosition, CancellationToken ct);
}
