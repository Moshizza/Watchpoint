namespace Watchpoint.Pipeline.Contracts;

/// <summary>
/// Which stream the event log is (spec PIP §5.6). A stream that was lost or restored is another one: whoever keeps a position in it
/// compares the generation, and starts again when it changed.
/// </summary>
public interface IEventLogIdentity
{
    /// <summary>Looks at the streams once, then goes on watching them.</summary>
    /// <param name="ct">The cancellation token of the first look.</param>
    /// <returns>A task.</returns>
    Task StartWatchingAsync(CancellationToken ct);

    /// <summary>Stops watching.</summary>
    /// <returns>A task.</returns>
    Task StopWatchingAsync();

    /// <summary>Returns how many times the stream was found replaced, as far as this node knows.</summary>
    /// <param name="stream">The stream.</param>
    /// <returns>The generation.</returns>
    int Generation(LogStream stream);

    /// <summary>
    /// Returns what tells the present stream from another one of the same name, as positions are stamped with it (spec STA §8.4): it
    /// changes with a new creation time and with every replacement. The same value as <see cref="LogStreamEnd.Stream"/>.
    /// </summary>
    /// <param name="stream">The stream.</param>
    /// <returns>The value, or <see langword="null"/> before the stream was looked at.</returns>
    long? Stream(LogStream stream);

    /// <summary>
    /// Returns when the stream was last found replaced, acknowledged or not: a reader that reads it again meets records from before that
    /// time, which are not new.
    /// </summary>
    /// <param name="stream">The stream.</param>
    /// <returns>The time, or <see langword="null"/> when it never was.</returns>
    DateTimeOffset? ReplacedAt(LogStream stream);

    /// <summary>
    /// Returns where a follower of the stream goes on after the last replacement: the first record that is newer, by the time the log
    /// server gave it, than what was known before (less a margin). What is older was shown already, or is gone.
    /// </summary>
    /// <param name="stream">The stream.</param>
    /// <returns>The sequence; 1 when the stream never was replaced.</returns>
    long ResumeFrom(LogStream stream);

    /// <summary>
    /// Looks at the stream now, for a caller that has a reason to doubt it: <paramref name="seen"/> is a record it has read, which the
    /// stream must still have at that sequence unless retention removed it.
    /// </summary>
    /// <param name="stream">The stream.</param>
    /// <param name="seen">A record the caller read in the present generation, or <see langword="null"/>.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The generation. When the log or the database cannot be read, the known one: nothing is decided on doubt.</returns>
    ValueTask<int> CheckAsync(LogStream stream, LogAnchor? seen, CancellationToken ct);

    /// <summary>Gets the replacements no operator has acknowledged, as of the last check.</summary>
    IReadOnlyList<LogReplacement> Unacknowledged { get; }

    /// <summary>Acknowledges a replacement.</summary>
    /// <param name="stream">The stream name, as in <see cref="LogReplacement.Stream"/>.</param>
    /// <param name="generation">The generation the operator saw.</param>
    /// <param name="by">Who acknowledges.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns><see langword="false"/> when there is nothing of that generation to acknowledge.</returns>
    Task<bool> AcknowledgeAsync(string stream, int generation, string by, CancellationToken ct);
}

/// <summary>A record as a reader saw it.</summary>
/// <param name="Sequence">Its sequence.</param>
/// <param name="RecordId">Its envelope id.</param>
public readonly record struct LogAnchor(long Sequence, Guid RecordId);

/// <summary>A replaced stream.</summary>
/// <param name="Stream">The stream name.</param>
/// <param name="Generation">The generation it began.</param>
/// <param name="At">When it was noticed.</param>
/// <param name="NewestHad">The time of the newest record known before.</param>
/// <param name="NewestNow">The time of the newest record of the new stream, if any.</param>
public sealed record LogReplacement(string Stream, int Generation, DateTimeOffset At, DateTimeOffset? NewestHad, DateTimeOffset? NewestNow);

/// <summary>Tells the journal about a replaced stream (spec PIP §5.6).</summary>
public interface ILogReplacedReport
{
    /// <summary>Reports one replacement, once for the installation.</summary>
    /// <param name="replacement">The replacement.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task.</returns>
    ValueTask ReportAsync(LogReplacement replacement, CancellationToken ct);
}
