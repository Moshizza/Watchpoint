namespace Watchpoint.Pipeline.Contracts;

/// <summary>Reports of devices the event log did not take in time.</summary>
/// <param name="Id">The id of the record that says it: the same at every attempt.</param>
/// <param name="Count">How many.</param>
/// <param name="From">When the first was refused.</param>
/// <param name="To">When the last was refused.</param>
public sealed record UnrecordedObservations(Guid Id, long Count, DateTimeOffset From, DateTimeOffset To);

/// <summary>A stream that does not take records from this node.</summary>
/// <param name="Stream">The stream name.</param>
/// <param name="Since">When the first record after the last one it took was sent.</param>
public sealed record StreamRefusal(string Stream, DateTimeOffset Since);

/// <summary>What the event log takes from this node, from memory (spec PIP §7.3): it also answers while the log does not.</summary>
public interface IEventLogWriteStatus
{
    /// <summary>Gets the streams that refuse records now, by name: each stays until it takes a record, also when nobody writes meanwhile.</summary>
    IReadOnlyList<StreamRefusal> Refused { get; }

    /// <summary>Gets the reports that were not recorded and of which the log knows nothing yet.</summary>
    UnrecordedObservations? Unrecorded { get; }

    /// <summary>Gets what the log can be told now: nothing was refused for a minute. It stays the same until <see cref="Told"/>.</summary>
    /// <returns>The reports, or <see langword="null"/>.</returns>
    UnrecordedObservations? ToTell();

    /// <summary>The log has the record about them.</summary>
    /// <param name="id">The id of the record.</param>
    void Told(Guid id);
}
