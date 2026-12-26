namespace Watchpoint.Storage.Contracts;

/// <summary>
/// What this installation knows about the streams of its event log (spec PIP §5.6): kept in the database, so that a lost or restored
/// log is noticed by running nodes and by a node that was off meanwhile.
/// </summary>
public interface IEventLogIdentityStore
{
    /// <summary>Returns the row of a stream, or <see langword="null"/> when there is none.</summary>
    /// <param name="stream">The stream name.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The row.</returns>
    Task<EventLogIdentity?> ReadAsync(string stream, CancellationToken ct);

    /// <summary>
    /// Writes the row of <paramref name="row"/>'s stream if its generation is still <paramref name="expectedGeneration"/> (<see langword="null"/>:
    /// there is none yet) and, within one generation, its sequence does not go back.
    /// </summary>
    /// <param name="row">The new row.</param>
    /// <param name="expectedGeneration">The generation read before.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns><see langword="true"/> when written: another node did not get there first.</returns>
    Task<bool> TryWriteAsync(EventLogIdentity row, int? expectedGeneration, CancellationToken ct);

    /// <summary>Claims the recreation of a missing stream for one node, until <paramref name="until"/>.</summary>
    /// <param name="stream">The stream name.</param>
    /// <param name="now">The present time.</param>
    /// <param name="until">When the claim ends.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns><see langword="true"/> when this caller holds the claim.</returns>
    Task<bool> TryClaimRecreationAsync(string stream, DateTimeOffset now, DateTimeOffset until, CancellationToken ct);

    /// <summary>Acknowledges the replacement that led to a generation of a stream.</summary>
    /// <param name="stream">The stream name.</param>
    /// <param name="generation">The generation the operator saw.</param>
    /// <param name="by">Who acknowledged it.</param>
    /// <param name="at">When.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns><see langword="false"/> when there is nothing of that generation to acknowledge.</returns>
    Task<bool> AcknowledgeAsync(string stream, int generation, string by, DateTimeOffset at, CancellationToken ct);
}

/// <summary>A stream of the event log as last seen.</summary>
/// <param name="Stream">The stream name.</param>
/// <param name="Generation">How many times the stream was found replaced.</param>
/// <param name="Created">The ticks of the stream's creation time.</param>
/// <param name="Sequence">The sequence of the newest record seen (0: none).</param>
/// <param name="RecordId">The message id of that record.</param>
/// <param name="RecordTime">When the log stored that record.</param>
/// <param name="Replaced">The last replacement, if there was one.</param>
/// <param name="KnownAs">
/// The creation time positions in this stream were stored with, when the stream moved to another store since then: the same stream, with another creation time.
/// </param>
public sealed record EventLogIdentity(
    string Stream, int Generation, long Created, long Sequence, string? RecordId, DateTimeOffset? RecordTime, EventLogReplacement? Replaced, long? KnownAs = null);

/// <summary>A replacement of a stream.</summary>
/// <param name="At">When it was noticed.</param>
/// <param name="NewestHad">The time of the newest record seen before (the oldest one of the replacements not yet acknowledged).</param>
/// <param name="NewestNow">The time of the newest record of the new stream, if it has one.</param>
/// <param name="AcknowledgedAt">When an operator acknowledged it.</param>
/// <param name="AcknowledgedBy">Who did.</param>
/// <param name="ResumeFrom">
/// The sequence of the new stream from which followers go on: the first record that is newer than what was known before the replacement.
/// </param>
public sealed record EventLogReplacement(
    DateTimeOffset At, DateTimeOffset? NewestHad, DateTimeOffset? NewestNow, DateTimeOffset? AcknowledgedAt = null, string? AcknowledgedBy = null,
    long ResumeFrom = 1);
