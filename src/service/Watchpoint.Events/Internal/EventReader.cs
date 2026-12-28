using EventQuery = Watchpoint.Events.Contracts.EventQuery;
using JournalEvent = Watchpoint.Events.Contracts.JournalEvent;
using Watchpoint.Api.Contracts;
using Watchpoint.Events.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Time;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Events.Internal;

/// <inheritdoc cref="IEventReader"/>
internal sealed class EventReader(IEventJournal journal, IHistoryQueries history, IHistoryWindow? window = null) : IEventReader
{
    public async Task<EventQuery> WithinAsync(ICurrentUser reader, EventQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(query);
        var scope = await reader.GetVisibleScopeAsync(PermissionCode.FromTrusted(EventPermissions.View), ct).ConfigureAwait(false);
        var system = await reader.HasPermissionAsync(PermissionCode.FromTrusted(EventPermissions.SystemEventsView), ct).ConfigureAwait(false);
        var personal = await reader.HasPermissionAsync(PermissionCode.FromTrusted(EventPermissions.PersonalDataView), ct).ConfigureAwait(false);
        return query with { Scope = scope, CanViewSystemEvents = system, CanViewPersonalData = personal };
    }

    public async Task<Result<JournalEvent>> FindAsync(ICurrentUser reader, Guid id, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var scope = await reader.GetVisibleScopeAsync(PermissionCode.FromTrusted(EventPermissions.View), ct).ConfigureAwait(false);
        var result = await journal.GetAsync(id, scope, ct).ConfigureAwait(false);
        if (!result.TryGetValue(out var e, out var error))
        {
            return error;
        }

        if (e.Source is null && !await reader.HasPermissionAsync(PermissionCode.FromTrusted(EventPermissions.SystemEventsView), ct).ConfigureAwait(false))
        {
            return EventErrors.NotFound(id);
        }

        // Asked last, after every "not found": who may not see an event does not learn that an old one exists.
        if (window.Refuse(e.ReceivedTime) is { } old)
        {
            return old;
        }

        return PersonalDataMasker.Apply(e, await reader.HasPermissionAsync(PermissionCode.FromTrusted(EventPermissions.PersonalDataView), ct).ConfigureAwait(false));
    }

    public async Task<Result<Page<JournalEvent>>> QueryAsync(ICurrentUser reader, EventQuery query, PageRequest page, CancellationToken ct)
    {
        if (window.Refuse(query.From) is { } refused)
        {
            return refused;
        }

        query = await WithinAsync(reader, query, ct).ConfigureAwait(false);
        var result = await journal.QueryAsync(query, page, ct).ConfigureAwait(false);
        return result.TryGetValue(out var rows, out var error)
            ? new Page<JournalEvent>([.. rows.Items.Select(e => PersonalDataMasker.Apply(e, query.CanViewPersonalData))], rows.NextCursor)
            : error;
    }

    public async Task<Result<IReadOnlyList<HistoryEventStatsRow>>> StatsAsync(ICurrentUser reader, EventQuery query, string? period, string timeZone,
        IReadOnlyList<HistoryEventGroup> groupBy, int limit, CancellationToken ct)
    {
        if (window.Refuse(query.From) is { } refused)
        {
            return refused;
        }

        query = await WithinAsync(reader, query, ct).ConfigureAwait(false);
        if (query.PersonRef is not null && !query.CanViewPersonalData)
        {
            return CommonErrors.Forbidden(PermissionCode.FromTrusted(EventPermissions.PersonalDataView));
        }

        var mapped = EventJournal.Map(query);
        return mapped.Categories is { Count: 0 }
            ? Array.Empty<HistoryEventStatsRow>()
            : await history.QueryEventStatsAsync(new EventStatsQuery(mapped, !query.CanViewSystemEvents, period, timeZone, groupBy, limit), ct).ConfigureAwait(false);
    }
}
