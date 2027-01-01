namespace Watchpoint.Pipeline.Contracts;

/// <summary>
/// Replays the event log (spec PIP §5.4). A replay yields the records that existed when it started, in sequence order,
/// without gaps or duplicates, and resumes by itself after a connection loss. Records that cannot be decoded are
/// logged and skipped; records of unknown kinds are yielded (see <see cref="ILogRecordTypeRegistry.CanRead"/>).
/// </summary>
public interface IEventLogReader
{
    /// <summary>Replays one partition from a sequence (inclusive) until the current end.</summary>
    /// <param name="partition">The partition, 0 to 63.</param>
    /// <param name="fromSequence">The first sequence wanted (values below 1 mean the beginning).</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The records of the partition in sequence order.</returns>
    IAsyncEnumerable<LogRecord> ReadPartitionAsync(int partition, long fromSequence, CancellationToken ct);

    /// <summary>Replays several partitions in global sequence order with one consumer (recovery, §7.4).</summary>
    /// <param name="partitions">The partitions.</param>
    /// <param name="fromSequence">The first sequence wanted (values below 1 mean the beginning).</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The records of these partitions in sequence order.</returns>
    IAsyncEnumerable<LogRecord> ReadPartitionsAsync(IReadOnlySet<int> partitions, long fromSequence, CancellationToken ct);

    /// <summary>The same up to an end the caller already has from <see cref="GetLastSequenceAsync"/>, so that a cluster proves it once only.</summary>
    /// <param name="partitions">The partitions.</param>
    /// <param name="fromSequence">The first sequence wanted (values below 1 mean the beginning).</param>
    /// <param name="toSequence">The last sequence wanted, not after the end of the log.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The records of these partitions in sequence order.</returns>
    IAsyncEnumerable<LogRecord> ReadPartitionsAsync(IReadOnlySet<int> partitions, long fromSequence, long toSequence, CancellationToken ct) =>
        ReadPartitionsAsync(partitions, fromSequence, ct).TakeWhile(r => r.Sequence <= toSequence);

    /// <summary>Replays a global stream from a sequence (inclusive) until the current end.</summary>
    /// <param name="stream"><see cref="LogStream.Cfg"/>, <see cref="LogStream.Sys"/> or <see cref="LogStream.Aut"/>.</param>
    /// <param name="fromSequence">The first sequence wanted (values below 1 mean the beginning).</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The records in sequence order.</returns>
    IAsyncEnumerable<LogRecord> ReadGlobalAsync(LogStream stream, long fromSequence, CancellationToken ct);

    /// <summary>The same up to an end the caller already has from <see cref="GetRecoverySequenceAsync"/>.</summary>
    /// <param name="stream"><see cref="LogStream.Cfg"/>, <see cref="LogStream.Sys"/> or <see cref="LogStream.Aut"/>.</param>
    /// <param name="fromSequence">The first sequence wanted (values below 1 mean the beginning).</param>
    /// <param name="toSequence">The last sequence wanted, not after the end of the stream.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The records in sequence order.</returns>
    IAsyncEnumerable<LogRecord> ReadGlobalAsync(LogStream stream, long fromSequence, long toSequence, CancellationToken ct) =>
        ReadGlobalAsync(stream, fromSequence, ct).TakeWhile(r => r.Sequence <= toSequence);

    /// <summary>Replays the records of some kinds of a stream, of all partitions, up to an end the caller already has from <see cref="GetRecoverySequenceAsync"/>.</summary>
    /// <param name="stream">The stream.</param>
    /// <param name="kinds">The kinds wanted, as in <see cref="ILogConsumerFactory.CreateDurable"/>; empty for all.</param>
    /// <param name="fromSequence">The first sequence wanted (values below 1 mean the beginning).</param>
    /// <param name="toSequence">The last sequence wanted, not after the end of the stream.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The records in sequence order.</returns>
    IAsyncEnumerable<LogRecord> ReadKindsAsync(LogStream stream, IReadOnlyList<string> kinds, long fromSequence, long toSequence, CancellationToken ct) =>
        throw new NotSupportedException("This reader cannot select kinds.");

    /// <summary>
    /// The last sequence of a stream, for a recovery only: nobody serves meanwhile, so in a cluster a quiet stream is not waited for but gets a mark
    /// (spec PIP §5.4). Everything that was acknowledged before the call is up to there. Never for a question that is asked again and again.
    /// </summary>
    /// <param name="stream">The stream.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The last sequence.</returns>
    ValueTask<long> GetRecoverySequenceAsync(LogStream stream, CancellationToken ct) => GetLastSequenceAsync(ct);

    /// <summary>Returns the sequence of the last record of <see cref="LogStream.Log"/> (0 when it never held a record).</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The last sequence.</returns>
    ValueTask<long> GetLastSequenceAsync(CancellationToken ct);

    /// <summary>
    /// A sequence of <see cref="LogStream.Log"/> that is not after its end, without waiting for a proof that it is the end itself: for a search that has
    /// to begin somewhere before what comes now (spec PIP §5.4). Never for the question whether there is more.
    /// </summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The sequence; also one of a leader that is behind.</returns>
    ValueTask<long> GetKnownSequenceAsync(CancellationToken ct) => GetLastSequenceAsync(ct);

    /// <summary>Returns the first sequence of <see cref="LogStream.Log"/> still available after retention (last + 1 when empty).</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The first available sequence.</returns>
    ValueTask<long> GetFirstAvailableSequenceAsync(CancellationToken ct);

    /// <summary>The first record of a stream stored at or after a time, by the clock of the log.</summary>
    /// <param name="stream">The stream.</param>
    /// <param name="partition">Only of this partition; <see langword="null"/> for the whole stream.</param>
    /// <param name="from">The time.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Its sequence; <see langword="null"/> when there is none.</returns>
    ValueTask<long?> FindSequenceAsync(LogStream stream, int? partition, DateTimeOffset from, CancellationToken ct) => ValueTask.FromResult<long?>(1);

    /// <summary>The same up to an end the caller already has from <see cref="GetRecoverySequenceAsync"/>.</summary>
    /// <param name="stream">The stream.</param>
    /// <param name="partition">Only of this partition; <see langword="null"/> for the whole stream.</param>
    /// <param name="from">The time.</param>
    /// <param name="toSequence">The last sequence wanted, not after the end of the stream.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Its sequence; <see langword="null"/> when there is none.</returns>
    ValueTask<long?> FindSequenceAsync(LogStream stream, int? partition, DateTimeOffset from, long toSequence, CancellationToken ct) =>
        FindSequenceAsync(stream, partition, from, ct);

    /// <summary>
    /// Returns which stream this is and where it ends, as its leader says (spec PIP §5.4): a recovery compares the stored
    /// positions with it.
    /// </summary>
    /// <param name="stream">The stream.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The end, or <see langword="null"/> when this reader cannot tell: then nothing is decided.</returns>
    /// <exception cref="PipelineException"><c>pipeline.log.unavailable</c>: the leader cannot be read.</exception>
    ValueTask<LogStreamEnd?> GetEndAsync(LogStream stream, CancellationToken ct) => ValueTask.FromResult<LogStreamEnd?>(null);

    /// <summary>The same for a recovery only, as <see cref="GetRecoverySequenceAsync"/>.</summary>
    /// <param name="stream">The stream.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The end, or <see langword="null"/> when this reader cannot tell: then nothing is decided.</returns>
    /// <exception cref="PipelineException"><c>pipeline.log.unavailable</c>: the leader cannot be read.</exception>
    ValueTask<LogStreamEnd?> GetRecoveryEndAsync(LogStream stream, CancellationToken ct) => GetEndAsync(stream, ct);
}

/// <summary>A stream and its end (spec PIP §5.4).</summary>
/// <param name="Stream">What tells this stream from another one of the same name: the ticks of its creation time, plus its generation.</param>
/// <param name="LastSequence">The sequence of its last record.</param>
public sealed record LogStreamEnd(long Stream, long LastSequence)
{
    /// <summary>
    /// Gets the sequence from which the records of this stream are new to one who has a position of an earlier one (spec PIP §5.6): 1 unless
    /// it was found replaced.
    /// </summary>
    public long ResumeFrom { get; init; } = 1;
}
