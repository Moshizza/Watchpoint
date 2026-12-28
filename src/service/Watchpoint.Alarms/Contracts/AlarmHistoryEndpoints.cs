using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Alarms.Internal.Service;
using Watchpoint.Api.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;

namespace Watchpoint.Alarms.Contracts;

/// <summary>
/// <c>GET /api/v1/history/alarms</c> and <c>/history/alarms/{id}</c> (spec HIS §7, ALM §13): the alarms of a time range, also
/// those closed for more than the 24 h that <c>GET /api/v1/alarms/{id}</c> remembers, for the same viewers.
/// </summary>
internal static class AlarmHistoryEndpoints
{
    /// <summary>The most values of a list filter.</summary>
    private const int MaxValues = 100;

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        var g = endpoints.MapGroup("/api/v1/history/alarms").WithTags("History");
        g.MapGet("/", ListAsync).RequirePermission(AlarmPermissions.View).WithPaging().Heavy().Produces<PageDto<HistoryAlarmDto>>().WithName("History_Alarms").WithSummary("Alarms raised in a time range");
        g.MapGet("/{id:guid}", GetAsync).RequirePermission(AlarmPermissions.View).Heavy().Produces<HistoryAlarmDetailDto>().WithName("History_Alarm").WithSummary("An alarm of the history with its timeline");
    }

    /// <summary>An alarm in history. <paramref name="RuleName"/> is the name of the rule today, <see langword="null"/> once it is deleted.</summary>
    internal sealed record HistoryAlarmDto(
        Guid Id, DateTimeOffset RaisedAt, Guid RuleId, string RuleKey, LocalizedName? RuleName, Guid? Device, string? SourceName, Guid? LocationId, AlarmState State,
        int Priority, string Band, int InitialPriority, int Count, DateTimeOffset LastOccurrenceAt, DateTimeOffset? AcknowledgedAt, Guid? AcknowledgedBy,
        string? AcknowledgedByName, DateTimeOffset? ResolvedAt, DateTimeOffset? ClosedAt, Guid? ClosedBy, string? ClosedByName, string? Report, int EscalationLevel, bool? FalseAlarm);

    /// <summary>An alarm in history with its timeline, oldest entry first.</summary>
    internal sealed record HistoryAlarmDetailDto(HistoryAlarmDto Alarm, IReadOnlyList<AlarmEndpoints.AlarmTimelineDto> Timeline);

    private static async Task<IResult> ListAsync(HttpContext http, [FromServices] IAlarmHistoryReader alarms, [FromServices] AlarmRuleService rules,
        [FromServices] PriorityBands bands, [FromServices] IUserNames names, [FromServices] TimeProvider time, CancellationToken ct)
    {
        if (!http.Paging().TryGetValue(out var paging, out var error) || !Bind(http.Request.Query, time.GetUtcNow()).TryGetValue(out var query, out error))
        {
            return HttpResults.Problem(error);
        }

        var page = await alarms.QueryAsync(http.CurrentUser(), query, paging.Page, ct).ConfigureAwait(false);
        return HttpResults.From(page, p => ApiResults.Page([.. p.Items.Select(r => ToDto(r, rules, bands, names))], p.NextCursor));
    }

    private static async Task<IResult> GetAsync(Guid id, HttpContext http, [FromServices] IAlarmHistoryReader alarms, [FromServices] IHistoryQueries history, [FromServices] AlarmRuleService rules,
        [FromServices] PriorityBands bands, [FromServices] IUserNames names, [FromServices] IWorkstationService workstations,
        CancellationToken ct)
    {
        var q = new QueryReader(http.Request.Query);
        var raisedAt = q.RequiredTime("raisedAt");
        if (q.Errors.Count > 0)
        {
            return HttpResults.Problem(CommonErrors.ValidationFailed(q.Errors));
        }

        // Times of the API are whole milliseconds.
        var query = new AlarmHistoryQuery(raisedAt, raisedAt.AddMilliseconds(1), Id: AlarmId.From(id));
        var page = await alarms.QueryAsync(http.CurrentUser(), query, new PageRequest(1), ct).ConfigureAwait(false);
        if (!page.TryGetValue(out var found, out var error))
        {
            return HttpResults.Problem(error);
        }

        // Hidden from the caller: as if it did not exist.
        if (found.Items.Count == 0)
        {
            return HttpResults.Problem(Error.NotFound(AlarmErrors.NotFound, ("id", id.ToString())));
        }

        var timeline = await history.GetAlarmTimelineAsync(AlarmId.From(id), ct).ConfigureAwait(false);
        if (!timeline.TryGetValue(out var entries, out error))
        {
            return HttpResults.Problem(error);
        }

        var stations = await workstations.NamesAsync([.. entries.Select(AlarmEndpoints.AlarmTimelineDto.WorkstationOf).OfType<Guid>().Distinct()], ct).ConfigureAwait(false);
        return ApiResults.Ok(new HistoryAlarmDetailDto(ToDto(found.Items[0], rules, bands, names), [.. entries.Select(e => AlarmEndpoints.AlarmTimelineDto.Of(e, names, stations))]));
    }

    /// <summary>Binds <c>from</c>, <c>to</c>, <c>device</c>, <c>state</c>, <c>rule</c>, <c>location</c>, <c>minPriority</c>, <c>maxPriority</c> and <c>falseAlarm</c>.</summary>
    internal static Result<AlarmHistoryQuery> Bind(IQueryCollection parameters, DateTimeOffset now)
    {
        static int? Priority(string text) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= 1000 ? n : null;

        var q = new QueryReader(parameters);
        var from = q.RequiredTime("from");
        var to = q.RequiredTime("to");
        var devices = q.Many("device", "uuid", MaxValues, QueryReader.Uuid);
        var states = q.Many("state", "alarmState", MaxValues, QueryReader.Name<AlarmHistoryState>);
        var ruleIds = q.Many("rule", "uuid", MaxValues, QueryReader.Uuid);
        var locations = q.Many("location", "uuid", MaxValues, t => QueryReader.Uuid(t) is { } id ? LocationId.From(id) : (LocationId?)null);
        var min = q.One("minPriority", "priority", Priority);
        var max = q.One("maxPriority", "priority", Priority);
        var falseAlarm = q.Flag("falseAlarm");
        if (q.Errors.Count > 0)
        {
            return CommonErrors.ValidationFailed(q.Errors);
        }

        return HistoryRange.Check(from, to, now, devices is not null) is { } range
            ? range
            : new AlarmHistoryQuery(from, to, ruleIds, Sources: devices, States: states, MinPriority: min, FalseAlarm: falseAlarm, LocationsSubtree: locations, MaxPriority: max);
    }

    private static HistoryAlarmDto ToDto(AlarmHistoryRow r, AlarmRuleService rules, PriorityBands bands, IUserNames names) => new(
        r.Id, r.RaisedAt, r.RuleId, r.RuleKey, rules.Get(AlarmRuleId.From(r.RuleId)).TryGetValue(out var rule, out _) ? rule.Name : null, r.SourceId, r.SourceName, r.LocationId,
        AlarmRecordCodec.State(r.State), r.FinalPriority, bands.BandOf(r.FinalPriority), r.InitialPriority, r.Count, r.LastOccurrenceAt, r.AcknowledgedAt,
        r.AcknowledgedBy, Name(names, r.AcknowledgedBy), r.ResolvedAt, r.ClosedAt, r.ClosedBy, Name(names, r.ClosedBy), r.Report, r.EscalationLevel, r.FalseAlarm);

    private static string? Name(IUserNames names, Guid? user) => names.NameOf(user is { } id ? UserId.From(id) : null);
}
