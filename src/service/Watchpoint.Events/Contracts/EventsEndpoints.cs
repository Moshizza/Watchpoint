using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Watchpoint.Api.Contracts;
using Watchpoint.Events.Internal;
using Watchpoint.Events.Internal.Export;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;

namespace Watchpoint.Events.Contracts;

/// <summary>The HTTP endpoints of the journal (spec EVT §9).</summary>
public static class EventsEndpoints
{
    /// <summary>Maps the endpoints.</summary>
    /// <param name="endpoints">The route builder.</param>
    /// <returns>The same builder.</returns>
    public static IEndpointRouteBuilder MapEventsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var g = endpoints.MapGroup("/api/v1/events").WithTags("Events");
        g.MapGet("/", QueryAsync).RequirePermission(EventPermissions.View).WithPaging().Heavy().OperationRead().WithName("Events_Query").WithSummary("Query the event journal");
        g.MapGet("/{id:guid}", GetAsync).RequirePermission(EventPermissions.View).OperationRead().WithName("Events_Get").WithSummary("One event");
        g.MapPost("/notes", AddNoteAsync).RequirePermission(EventPermissions.CreateNotes).WithName("Events_AddNote").WithSummary("Add an operator note");
        g.MapPost("/export", StartExportAsync).RequirePermission(EventPermissions.Export).Heavy().WithName("Events_Export").WithSummary("Export the journal (job)");
        g.MapGet("/export/{jobId:guid}/file", DownloadAsync).RequirePermission(EventPermissions.Export).WithName("Events_ExportFile").WithSummary("Download an export file");
        endpoints.MapGet("/api/v1/event-types", ListTypes).RequireAuthentication().WithTags("Events").OperationRead().WithName("Events_Types").WithSummary("Event definitions and system event catalogue");
        return endpoints;
    }

    internal sealed record NoteBody(string? Text, Guid? Device, Guid? Location);

    internal sealed record ExportBody(ExportQueryBody? Query, string? Format);

    internal sealed record ExportQueryBody(
        DateTimeOffset From, DateTimeOffset To, IReadOnlyList<string>? Category, IReadOnlyList<string>? Kind, string? MinSeverity, string? Text, bool Alarms, bool Commands);

    internal sealed record EventDto(
        Guid Id, long Sequence, string Kind, string Category, string Severity, DateTimeOffset? SourceTime, DateTimeOffset ReceivedTime, SourceDto? Source,
        string Origin, Guid? OriginId, IReadOnlyDictionary<string, WpValue> Payload, TitleDto Title, bool Masked, IReadOnlyList<string> PersonalDataFields);

    internal sealed record SourceDto(Guid EntityId, bool IsServer, string? DisplayName, string? TypeId, Guid? LocationId, IReadOnlyList<string> LocationNames, Guid? ServerId, IReadOnlyList<string> TagKeys);

    internal sealed record TitleDto(string Key, IReadOnlyDictionary<string, object?> Args);

    internal static EventDto ToDto(JournalEvent e) =>
        new(
            e.Id, e.Sequence, e.Kind, Camel(e.Category.ToString()), Camel(e.Severity.ToString()), e.SourceTime, e.ReceivedTime,
            e.Source is { } s ? new SourceDto(s.EntityId, s.IsServer, s.DisplayName, s.TypeId, s.LocationId?.Value, s.LocationNames, s.ServerId?.Value, s.TagKeys) : null,
            Camel(e.Origin.Type.ToString()), e.Origin.Id, e.Payload, new TitleDto(e.Title.Key, e.Title.Args), e.Masked, e.PersonalDataFields);

    private static string Camel(string s) => char.ToLowerInvariant(s[0]) + s[1..];

    private static async Task<Contracts.EventQuery> WithPermissionsAsync(Contracts.EventQuery q, ICurrentUser user, CancellationToken ct)
    {
        var scope = await user.GetVisibleScopeAsync(PermissionCode.FromTrusted(EventPermissions.View), ct).ConfigureAwait(false);
        var system = await user.HasPermissionAsync(PermissionCode.FromTrusted(EventPermissions.SystemEventsView), ct).ConfigureAwait(false);
        var personal = await user.HasPermissionAsync(PermissionCode.FromTrusted(EventPermissions.PersonalDataView), ct).ConfigureAwait(false);
        return q with { Scope = scope, CanViewSystemEvents = system, CanViewPersonalData = personal };
    }

    internal static Result<Contracts.EventQuery> Bind(HttpContext http)
    {
        var q = http.Request.Query;
        List<FieldError> errors = [];
        DateTimeOffset Time(string name)
        {
            if (q.TryGetValue(name, out var v) && DateTimeOffset.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t))
            {
                return t;
            }

            errors.Add(q.ContainsKey(name) ? CommonErrors.InvalidFormatAt("/query/" + name, "date-time") : CommonErrors.RequiredAt("/query/" + name));
            return default;
        }

        List<T> Many<T>(string name, Func<string, T?> parse)
            where T : struct
        {
            List<T> list = [];
            foreach (var text in q[name].SelectMany(v => (v ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
            {
                if (parse(text) is { } value)
                {
                    list.Add(value);
                }
                else
                {
                    errors.Add(CommonErrors.InvalidFormatAt("/query/" + name, "value"));
                }
            }

            return list;
        }

        var from = Time("from");
        var to = Time("to");
        var categories = Many("category", t => Enum.TryParse<EventCategory>(t, ignoreCase: true, out var c) && Enum.IsDefined(c) ? c : (EventCategory?)null);
        Severity? min = null;
        if (q.TryGetValue("minSeverity", out var ms))
        {
            if (Enum.TryParse<Severity>(ms, ignoreCase: true, out var sev) && Enum.IsDefined(sev))
            {
                min = sev;
            }
            else
            {
                errors.Add(CommonErrors.InvalidFormatAt("/query/minSeverity", "severity"));
            }
        }

        var locations = Many("location", t => Guid.TryParse(t, out var g) ? LocationId.From(g) : (LocationId?)null);
        var servers = Many("server", t => Guid.TryParse(t, out var g) ? ServerId.From(g) : (ServerId?)null);
        var entities = Many("entity", t => Guid.TryParse(t, out var g) ? g : (Guid?)null);
        var tags = Many("tag", t => Guid.TryParse(t, out var g) ? TagId.From(g) : (TagId?)null);
        UserId? op = null;
        if (q.TryGetValue("operator", out var opText))
        {
            if (Guid.TryParse(opText, out var g))
            {
                op = UserId.From(g);
            }
            else
            {
                errors.Add(CommonErrors.InvalidFormatAt("/query/operator", "uuid"));
            }
        }

        if (errors.Count > 0)
        {
            return CommonErrors.ValidationFailed(errors);
        }

        static bool Flag(string? v) => string.Equals(v, "true", StringComparison.OrdinalIgnoreCase);
        return new Contracts.EventQuery(
            from, to, categories.Count == 0 ? null : categories, q["kind"].SelectMany(v => (v ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries)).ToList() is { Count: > 0 } kinds ? kinds : null,
            min, locations.Count == 0 ? null : locations, servers.Count == 0 ? null : servers, entities.Count == 0 ? null : entities, tags.Count == 0 ? null : tags,
            q["person"].FirstOrDefault(), op, q["text"].FirstOrDefault(), Flag(q["alarms"].FirstOrDefault()), Flag(q["commands"].FirstOrDefault()));
    }

    private static async Task<IResult> QueryAsync(HttpContext http, [FromServices] IEventJournal journal)
    {
        var bound = Bind(http);
        var paging = http.Paging();
        if (!bound.TryGetValue(out var query, out var error) || !paging.TryGetValue(out var p, out error))
        {
            return HttpResults.Problem(error);
        }

        var user = http.CurrentUser();
        query = await WithPermissionsAsync(query, user, http.RequestAborted).ConfigureAwait(false);
        var page = await journal.QueryAsync(query, p.Page, http.RequestAborted).ConfigureAwait(false);
        return HttpResults.From(page, x => ApiResults.Page([.. x.Items.Select(e => ToDto(PersonalDataMasker.Apply(e, query.CanViewPersonalData)))], x.NextCursor));
    }

    private static async Task<IResult> GetAsync(Guid id, HttpContext http, [FromServices] IEventJournal journal)
    {
        var user = http.CurrentUser();
        var scope = await user.GetVisibleScopeAsync(PermissionCode.FromTrusted(EventPermissions.View), http.RequestAborted).ConfigureAwait(false);
        var result = await journal.GetAsync(id, scope, http.RequestAborted).ConfigureAwait(false);
        if (!result.TryGetValue(out var e, out var error))
        {
            return HttpResults.Problem(error);
        }

        var system = await user.HasPermissionAsync(PermissionCode.FromTrusted(EventPermissions.SystemEventsView), http.RequestAborted).ConfigureAwait(false);
        if (e.Source is null && !system)
        {
            return HttpResults.Problem(EventErrors.NotFound(id));
        }

        var personal = await user.HasPermissionAsync(PermissionCode.FromTrusted(EventPermissions.PersonalDataView), http.RequestAborted).ConfigureAwait(false);
        return ApiResults.Ok(ToDto(PersonalDataMasker.Apply(e, personal)));
    }

    private static async Task<IResult> AddNoteAsync(NoteBody? body, HttpContext http, [FromServices] IEventJournal journal)
    {
        if (body is null || string.IsNullOrWhiteSpace(body.Text))
        {
            return HttpResults.Problem(CommonErrors.ValidationFailed([CommonErrors.RequiredAt("/text")]));
        }

        var user = http.CurrentUser();
        var request = new OperatorNoteRequest(user.UserId, body.Text, body.Device is { } d ? DeviceId.From(d) : null, body.Location is { } l ? LocationId.From(l) : null);
        var result = await journal.AddOperatorNoteAsync(request, http.RequestAborted).ConfigureAwait(false);
        return HttpResults.From(result, id => Results.Json(new { id }, ApiJson.Options, statusCode: StatusCodes.Status201Created));
    }

    private static async Task<IResult> StartExportAsync(ExportBody? body, HttpContext http, [FromServices] EventExportService exports)
    {
        if (body?.Query is not { } qb || !Enum.TryParse<ExportFormat>(body.Format, ignoreCase: true, out var format) || !Enum.IsDefined(format))
        {
            return HttpResults.Problem(CommonErrors.ValidationFailed([CommonErrors.RequiredAt("/format")]));
        }

        var user = http.CurrentUser();
        var query = new Contracts.EventQuery(
            qb.From, qb.To,
            qb.Category?.Select(c => Enum.Parse<EventCategory>(c, ignoreCase: true)).ToList(), qb.Kind,
            qb.MinSeverity is { } m && Enum.TryParse<Severity>(m, ignoreCase: true, out var sev) ? sev : null,
            Text: qb.Text, IncludeAlarmActivity: qb.Alarms, IncludeCommandActivity: qb.Commands);
        query = await WithPermissionsAsync(query, user, http.RequestAborted).ConfigureAwait(false);
        var job = exports.Start(user.UserId, query, format, user.Language);
        return ApiResults.Accepted(job);
    }

    private static IResult DownloadAsync(Guid jobId, HttpContext http, [FromServices] EventExportService exports)
    {
        var user = http.CurrentUser();
        return exports.Open(jobId, user.UserId) is { } file
            ? Results.File(file.Stream, file.ContentType, file.Name)
            : HttpResults.Problem(EventErrors.NotFound(jobId));
    }

    private static IResult ListTypes([FromServices] IEventTypeLister lister) =>
        ApiResults.Page(lister.List(), null);
}
