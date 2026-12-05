using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Events.Contracts;

/// <summary>Reads the journal through history and writes operator notes (spec EVT §7).</summary>
public interface IEventJournal
{
    /// <summary>Queries the journal; ordered by received time, keyset paged.</summary>
    /// <param name="query">The query.</param>
    /// <param name="page">The page request.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The page, or an error (<see cref="EventErrors"/>, history errors, forbidden person filter).</returns>
    Task<Result<Page<JournalEvent>>> QueryAsync(EventQuery query, PageRequest page, CancellationToken ct);

    /// <summary>Gets one event.</summary>
    /// <param name="eventId">The envelope id.</param>
    /// <param name="scope">The visible scope of the caller, or <see langword="null"/>.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The event, or <c>events.not_found</c>.</returns>
    Task<Result<JournalEvent>> GetAsync(Guid eventId, Watchpoint.Api.Contracts.IVisibleScope? scope, CancellationToken ct);

    /// <summary>Appends an operator note.</summary>
    /// <param name="request">The note.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The id of the record, or a validation error.</returns>
    Task<Result<Guid>> AddOperatorNoteAsync(OperatorNoteRequest request, CancellationToken ct);
}

/// <summary>A request to add an operator note.</summary>
/// <param name="Author">The author.</param>
/// <param name="Text">The text, 1 to 2,000 characters.</param>
/// <param name="Device">The device the note is about; without one the note goes to the system stream.</param>
/// <param name="Location">The location the note is about.</param>
/// <param name="Attachments">The attached files (from milestone M5).</param>
public sealed record OperatorNoteRequest(UserId Author, string Text, DeviceId? Device, LocationId? Location, IReadOnlyList<Guid>? Attachments = null);
