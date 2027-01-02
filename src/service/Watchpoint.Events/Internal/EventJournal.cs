using Watchpoint.Events.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using HistoryQuery = Watchpoint.History.Contracts.EventQuery;
using JournalEvent = Watchpoint.Events.Contracts.JournalEvent;

namespace Watchpoint.Events.Internal;

/// <summary>The journal over history plus operator notes (spec EVT §7).</summary>
internal sealed class EventJournal(IHistoryQueries history, OperatorNotes notes) : IEventJournal
{
    /// <summary>How far the time of an id may be from the time of receipt.</summary>
    private static readonly TimeSpan _around = TimeSpan.FromMinutes(10);

    public async Task<Result<Page<JournalEvent>>> QueryAsync(Contracts.EventQuery query, PageRequest page, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(page);
        if (query.To - query.From > TimeSpan.FromDays(EventJournalLimits.MaxQueryDays))
        {
            return EventErrors.RangeTooLarge(EventJournalLimits.MaxQueryDays);
        }

        if (query.PersonRef is not null && !query.SeesPersonalData)
        {
            return CommonErrors.Forbidden(PermissionCode.FromTrusted(EventPermissions.PersonalDataView));
        }

        var mapped = Map(query);
        if (mapped.Categories is { Count: 0 } && query.Categories is { Count: > 0 })
        {
            return new Page<JournalEvent>([], null);
        }

        var result = await history.QueryEventsAsync(mapped, page, ct).ConfigureAwait(false);
        if (!result.TryGetValue(out var rows, out var error))
        {
            return error;
        }

        var items = rows.Items.Select(JournalProjector.Project).Where(e => Visible(query, e)).ToList();
        return new Page<JournalEvent>(items, rows.NextCursor);
    }

    public async Task<Result<JournalEvent>> GetAsync(Guid eventId, Watchpoint.Api.Contracts.IVisibleScope? scope, CancellationToken ct)
    {
        if (eventId.Version is not (7 or 8))
        {
            return EventErrors.NotFound(eventId);
        }

        // The time part of an id bounds the search to a small window: the append time of a UUID v7. That of a v8 is the time of the
        // integrated system (INT S7), which the node may have received days later. No further than one query goes: compressed history has
        // no index by id, so a look at all of it takes longer with each year.
        var time = TimeOf(eventId);
        var near = await GetAsync(eventId, time - _around, time + _around, scope, ct).ConfigureAwait(false);
        return near.IsSuccess || eventId.Version == 7 || near.Error.Code.Value != EventErrors.NotFoundCode
            ? near
            : await GetAsync(eventId, time - _around, time - _around + TimeSpan.FromDays(EventJournalLimits.MaxQueryDays), scope, ct).ConfigureAwait(false);
    }

    private async Task<Result<JournalEvent>> GetAsync(Guid eventId, DateTimeOffset from, DateTimeOffset to, Watchpoint.Api.Contracts.IVisibleScope? scope, CancellationToken ct)
    {
        var window = new Contracts.EventQuery(from, to, Scope: scope) { CanViewSystemEvents = true };
        var mapped = Map(window) with { IncludeAlarmActivity = true, IncludeCommandActivity = true, Id = eventId };
        string? cursor = null;
        while (true)
        {
            var result = await history.QueryEventsAsync(mapped, new PageRequest(PageRequest.MaxLimit, cursor), ct).ConfigureAwait(false);
            if (!result.TryGetValue(out var rows, out var error))
            {
                return error;
            }

            if (rows.Items.FirstOrDefault(r => r.Id == eventId) is { } found)
            {
                return JournalProjector.Project(found);
            }

            if (rows.NextCursor is null)
            {
                return EventErrors.NotFound(eventId);
            }

            cursor = rows.NextCursor;
        }
    }

    public Task<Result<Guid>> AddOperatorNoteAsync(OperatorNoteRequest request, CancellationToken ct) => notes.AddAsync(request, ct);

    internal static HistoryQuery Map(Contracts.EventQuery q)
    {
        var categories = q.Categories?.Select(c => (Watchpoint.History.Contracts.EventCategory)c).ToList();
        if (!q.CanViewSystemEvents)
        {
            var allowed = categories ?? [.. Enum.GetValues<Watchpoint.History.Contracts.EventCategory>()];
            categories = [.. allowed.Where(c => c != Watchpoint.History.Contracts.EventCategory.System)];
        }

        // Who looks for a person finds, and counts, only events whose personal data they may see (spec EVT §7.1).
        HistoryScope? scope = (DevicesOf(q.Scope), q.PersonRef is null ? null : DevicesOf(q.PersonalDataOf)) switch
        {
            (null, null) => null,
            ({ } seen, { } personal) => new HistoryScope(null, [.. seen.Intersect(personal)]),
            var (seen, personal) => new HistoryScope(null, [.. (seen ?? personal)!]),
        };
        return new HistoryQuery(
            q.From, q.To, categories, q.Kinds, q.MinSeverity, q.LocationsSubtree, q.Servers, q.Entities, q.Tags, q.PersonRef, q.Operator, q.Text,
            q.IncludeAlarmActivity, q.IncludeCommandActivity, scope, q.Descending);
    }

    /// <summary>Whether the caller may see an event: events without a source are system events (spec EVT §7).</summary>
    /// <param name="q">The query carrying the caller's permissions.</param>
    /// <param name="e">The event.</param>
    /// <returns><see langword="true"/> when visible.</returns>
    internal static bool Visible(Contracts.EventQuery q, JournalEvent e) =>
        q.CanViewSystemEvents || e.Source is not null;

    private static IReadOnlySet<DeviceId>? DevicesOf(Watchpoint.Api.Contracts.IVisibleScope? scope) =>
        scope is { IsEverything: false } ? scope.Devices ?? new HashSet<DeviceId>() : null;

    private static DateTimeOffset TimeOf(Guid id)
    {
        Span<byte> bytes = stackalloc byte[16];
        id.TryWriteBytes(bytes, bigEndian: true, out _);
        long ms = 0;
        for (var i = 0; i < 6; i++)
        {
            ms = (ms << 8) | bytes[i];
        }

        return DateTimeOffset.FromUnixTimeMilliseconds(ms);
    }
}
