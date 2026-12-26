namespace Watchpoint.Pipeline.Contracts;

/// <summary>
/// Knows streams of the event log that were copied to another store, record by record with their numbers (spec CLU §4.3): the same stream with another creation
/// time, not a replaced one (PIP §5.6).
/// </summary>
public interface IEventLogMoves
{
    /// <summary>Tells whether a stream is the one known before, in its new store.</summary>
    /// <param name="stream">The stream name.</param>
    /// <param name="before">The ticks of the creation time known before.</param>
    /// <param name="now">The ticks of the creation time now.</param>
    /// <returns>Whether it was moved, and nothing else.</returns>
    bool IsSameStream(string stream, long before, long now);
}
