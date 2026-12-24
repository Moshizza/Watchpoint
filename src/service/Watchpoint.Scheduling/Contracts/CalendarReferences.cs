using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Scheduling.Contracts;

/// <summary>One object that uses a calendar (spec SCH §7).</summary>
/// <param name="Calendar">The calendar key.</param>
/// <param name="Kind">What the object is: its configuration object type (<c>alarms.rule</c>), or <c>&lt;module&gt;.&lt;object&gt;</c> when it has none.</param>
/// <param name="Id">The object.</param>
/// <param name="Name">Its name.</param>
/// <param name="Permission">The permission that shows such an object: who does not hold it learns only that there is one more.</param>
public sealed record CalendarReference(string Calendar, string Kind, Guid Id, string Name, string Permission)
{
    /// <summary>
    /// Gets the user whose own setting this is, which nobody else may change (quiet hours). It does not keep the calendar: deleting it is a
    /// warning with the number of these users, and the setting then counts as none.
    /// </summary>
    public Guid? PersonalTo { get; init; }
}

/// <summary>
/// Implemented and registered by every module that stores calendar keys (architecture test ARCH-13): a calendar its objects use is neither
/// deleted nor renamed, and an object whose calendar does not exist is reported as faulty.
/// </summary>
public interface ICalendarReferenceProvider
{
    /// <summary>Gets every use of a calendar by the module's objects in force, one per object and calendar. Reads memory: it is called at every check.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The uses, those of calendars that do not exist included.</returns>
    ValueTask<IReadOnlyList<CalendarReference>> GetReferencesAsync(CancellationToken ct);

    /// <summary>Gets the uses in a document of a draft, for the object types of the module.</summary>
    /// <param name="entry">A draft entry of any type.</param>
    /// <returns>The uses; empty for a type of another module and for a document that cannot be read.</returns>
    IReadOnlyList<CalendarReference> ReferencesIn(DraftEntry entry) => [];
}

/// <summary>
/// What a module that stores calendar keys asks before it saves one (spec SCH §7). A deletion and a change that starts to use the same
/// calendar never both succeed: whichever registers second is refused. Nobody waits, so no order of locks can deadlock.
/// </summary>
public interface ICalendarUsage
{
    /// <summary>Whether a calendar exists once a draft is published.</summary>
    /// <param name="calendarKey">The calendar key.</param>
    /// <param name="draft">The entries of the draft; empty for the calendars in force.</param>
    /// <returns><see langword="true"/> when it exists.</returns>
    bool Exists(string calendarKey, IReadOnlyCollection<DraftEntry> draft);

    /// <summary>
    /// Announces that objects using these calendars are being saved. Keep the lease until the module reports them
    /// (<see cref="ICalendarReferenceProvider.GetReferencesAsync"/>) or gave the change up.
    /// </summary>
    /// <param name="calendarKeys">The calendar keys.</param>
    /// <param name="draft">The entries of the publish the change belongs to, which may create the calendar; empty for a direct change.</param>
    /// <returns>The lease, or <c>scheduling.calendar.not_found</c> when one does not exist or is being deleted.</returns>
    Result<IDisposable> Begin(IEnumerable<string> calendarKeys, IReadOnlyCollection<DraftEntry> draft);
}

/// <summary>Finds the objects whose calendar does not exist (spec SCH §8).</summary>
public interface ICalendarFaults
{
    /// <summary>Gets the uses of calendars that do not exist, personal settings apart: such an alarm rule does not run, such a grant does not apply.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The uses, by calendar, kind and name.</returns>
    ValueTask<IReadOnlyList<CalendarReference>> FindAsync(CancellationToken ct);
}
