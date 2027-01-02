using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Events.Contracts;

/// <summary>Reads a record of the log as the journal shows it (spec EVT §8), for a module that follows the log itself.</summary>
public interface IEventProjector
{
    /// <summary>Projects a record.</summary>
    /// <param name="record">The record.</param>
    /// <returns>The event with everything in it, or <see langword="null"/> when the record is not part of the journal. Who passes it on removes what its reader may not see.</returns>
    JournalEvent? Project(LogRecord record);
}
