using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Watchpoint.Api.Contracts;
using Watchpoint.Audit.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Registry.Contracts;
using Watchpoint.Reports.Contracts;
using Watchpoint.Reports.Internal;
using Watchpoint.Reports.Internal.Bi;
using Watchpoint.Reports.Internal.Catalogue;
using Watchpoint.Reports.Internal.Configuration;
using Watchpoint.Reports.Internal.Export;
using Watchpoint.Reports.Internal.Model;
using Watchpoint.Reports.Internal.Pdf;
using Watchpoint.Reports.Internal.Rendering;
using Watchpoint.Reports.Internal.Runs;
using Watchpoint.Reports.Internal.Schedules;
using Watchpoint.Reports.Internal.Storage;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Reports;

/// <summary>REST endpoints of the reports module (spec RPT §9).</summary>
public static class ReportsEndpoints
{
    /// <summary>Maps the endpoints.</summary>
    /// <param name="endpoints">The route builder.</param>
    /// <returns>The same builder.</returns>
    public static IEndpointRouteBuilder MapReportsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var api = endpoints.MapGroup("/api/v1").WithTags("Reports");

        api.MapGet("/report-templates", async (HttpContext http, [FromServices] ReportService service) =>
            ApiResults.Ok(new TemplateListDto([.. (await service.ListAsync(http.CurrentUser(), http.RequestAborted).ConfigureAwait(false)).Select(TemplateDto.Of)])))
            .RequirePermission(ReportPermissions.Run).Produces<TemplateListDto>().WithName("ReportTemplates_List").WithSummary("The reports the caller can run");

        api.MapGet("/report-templates/{key}", async (string key, HttpContext http, [FromServices] ReportService service) =>
            HttpResults.From(await service.GetAsync(key, http.CurrentUser(), http.RequestAborted).ConfigureAwait(false), t => ApiResults.Ok(TemplateDto.Of(t))))
            .RequirePermission(ReportPermissions.Run).Produces<TemplateDto>().WithName("ReportTemplates_Get").WithSummary("One report and its parameters");

        api.MapGet("/report-template-documents", async (HttpContext http, [FromServices] ReportService service) =>
            ApiResults.Ok(new TemplateDocumentListDto([.. (await service.DocumentsAsync(http.RequestAborted).ConfigureAwait(false)).Select(t => new TemplateSummaryDto(t.Id, t.Template.Key, t.Template.Name, t.Template.Description, t.Standard, t.Version))])))
            .RequirePermission(ReportPermissions.ConfigView).ConfigurationEndpoint().Produces<TemplateDocumentListDto>().WithName("ReportTemplateDocuments_List").WithSummary("The templates of the site and the standard ones");

        api.MapGet("/report-template-documents/{id}", async (string id, HttpContext http, [FromServices] ReportService service) =>
            HttpResults.From(await service.DocumentAsync(id, http.RequestAborted).ConfigureAwait(false),
                t => ApiResults.Ok(new TemplateDocumentDto(t.Id, t.Standard, t.Version, JsonSerializer.SerializeToElement(t.Template, ReportJson.Template)))))
            .RequirePermission(ReportPermissions.ConfigView).ConfigurationEndpoint().Produces<TemplateDocumentDto>().WithName("ReportTemplateDocuments_Get").WithSummary("A template by its id or key, as it is stored");

        api.MapPost("/report-template-documents/preview", async (TemplatePreviewBody? body, HttpContext http, [FromServices] ReportService service, [FromServices] IUserDirectory users, [FromServices] IRegistryReader registry) =>
        {
            var user = http.CurrentUser();
            var run = PermissionCode.FromTrusted(ReportPermissions.Run);
            if (!await user.HasPermissionAsync(run, http.RequestAborted).ConfigureAwait(false))
            {
                return HttpResults.Problem(CommonErrors.Forbidden(run));
            }

            var html = await service.PreviewAsync(ReportTemplateObjectType.Read(body?.Document), body?.Parameters ?? [], body?.Culture ?? user.Language, TimeZone(body?.TimeZone, user, users, registry), user, http.RequestAborted)
                .ConfigureAwait(false);
            return HttpResults.From(html, document => ApiResults.Ok(new PreviewDto(document)));
        }).RequirePermission(ReportPermissions.ConfigEdit).ConfigurationEndpoint().Heavy().Produces<PreviewDto>().WithName("ReportTemplateDocuments_Preview")
            .WithSummary("A template that is not saved, as an HTML document with the rights of the caller; needs reports.run too");

        api.MapGet("/report-data-sources", ([FromServices] DataSourceCatalogue catalogue) =>
            ApiResults.Ok(new DataSourceListDto([.. catalogue.All.Select(s => s.Descriptor).OrderBy(d => d.Key, StringComparer.Ordinal).Select(DataSourceDto.Of)])))
            .RequirePermission(ReportPermissions.ConfigEdit).ConfigurationEndpoint().Produces<DataSourceListDto>().WithName("ReportDataSources_List")
            .WithSummary("The data sources of templates");

        api.MapGet("/report-formats", ([FromServices] PdfBrowser pdf) =>
            ApiResults.Ok(new FormatListDto([.. Enum.GetValues<ReportFormat>().Select(f => (Format: f, Reason: f == ReportFormat.Pdf ? pdf.Unavailable : null))
                .Select(f => new FormatDto(f.Format, f.Reason is null, f.Reason))])))
            .RequirePermission(ReportPermissions.Run).Produces<FormatListDto>().WithName("ReportFormats_List").WithSummary("The formats of runs, and why one is not available on this node");

        api.MapGet("/report-calendars", ([FromServices] IOpeningHours calendars) => ApiResults.Ok(new CalendarListDto(calendars.Calendars)))
            .RequirePermission(ReportPermissions.Run).Produces<CalendarListDto>().WithName("ReportCalendars_List").WithSummary("The calendars that ranges and schedules can name");

        api.MapPost("/reports/preview", PreviewAsync).RequirePermission(ReportPermissions.Run).Heavy().Produces<PreviewDto>().WithName("Reports_Preview")
            .WithSummary("A report as an HTML document, tables cut at 200 rows");

        api.MapPost("/reports/runs", StartAsync).RequirePermission(ReportPermissions.Run).Heavy().AnswersJob().WithName("Reports_Run").WithSummary("Makes the files of a report (job; the result names the run)");

        api.MapGet("/reports/runs", async (HttpContext http, [FromServices] RunStore runs, bool? all) =>
        {
            var user = http.CurrentUser();
            if (!http.Paging().TryGetValue(out var paging, out var error))
            {
                return HttpResults.Problem(error);
            }

            // The own ones; those of everybody (without their files) for who reads the audit trail.
            var audit = PermissionCode.FromTrusted(AuditEndpoints.ViewPermission);
            if (all == true && !await user.HasPermissionAsync(audit, http.RequestAborted).ConfigureAwait(false))
            {
                return HttpResults.Problem(CommonErrors.Forbidden(audit));
            }

            var page = await runs.ListAsync(all == true ? null : user.UserId, paging.Page, http.RequestAborted).ConfigureAwait(false);
            return HttpResults.From(page, p => ApiResults.Page([.. p.Items.Select(r => RunDto.Of(r, user.UserId))], p.NextCursor));
        }).RequirePermission(ReportPermissions.Run).WithPaging().Produces<PageDto<RunDto>>().WithName("Reports_ListRuns").WithSummary("The runs of the caller, newest first; with all=true those of everybody");

        api.MapGet("/reports/runs/{id:guid}", async (Guid id, HttpContext http, [FromServices] RunStore runs) =>
        {
            var user = http.CurrentUser();
            return await runs.FindAsync(id, http.RequestAborted).ConfigureAwait(false) is { } run
                && (run.Reader == user.UserId.Value || await user.HasPermissionAsync(PermissionCode.FromTrusted(AuditEndpoints.ViewPermission), http.RequestAborted).ConfigureAwait(false))
                ? ApiResults.Ok(RunDto.Of(run, user.UserId))
                : HttpResults.Problem(ReportErrors.RunNotFound(id));
        }).RequirePermission(ReportPermissions.Run).Produces<RunDto>().WithName("Reports_GetRun").WithSummary("One run with its files");
        api.MapGet("/report-people", async (HttpContext http, [FromServices] ReportPeople people, string? text, Guid[]? id) =>
            await NamesAsync(http, id, page => Task.FromResult(people.Users(text, id ?? [], page))).ConfigureAwait(false))
            .RequirePermission(ReportPermissions.Operators).WithPaging().Produces<PageDto<ReportPerson>>().WithName("Reports_ListPeople").WithSummary("The users a report can be about: names only; with id only these");

        api.MapGet("/report-people/groups", async (HttpContext http, [FromServices] ReportPeople people, string? text, Guid[]? id) =>
            await NamesAsync(http, id, page => Task.FromResult(people.Groups(http.CurrentUser().Language, text, id ?? [], page))).ConfigureAwait(false))
            .RequirePermission(ReportPermissions.Operators).WithPaging().Produces<PageDto<ReportPerson>>().WithName("Reports_ListPeopleGroups").WithSummary("The user groups a report can be about: names only; with id only these");

        MapSchedules(api);
        MapBi(api);
        return endpoints;
    }

    private static void MapBi(RouteGroupBuilder api)
    {
        api.MapGet("/reports/bi", async (HttpContext http, [FromServices] BiAccessService bi) =>
            HttpResults.From(await bi.StateAsync(http.RequestAborted).ConfigureAwait(false), states => ApiResults.Ok(BiAccessDto.Of(states))))
            .RequirePermission(ReportPermissions.BiManage).ConfigurationEndpoint().Produces<BiAccessDto>().WithName("ReportsBi_Get")
            .WithSummary("The access of BI tools to the views of the database");

        // Without Idempotency-Key: that would store the answer, and with it the password.
        api.MapPost("/reports/bi/password", async (BiPasswordBody? body, HttpContext http, [FromServices] BiAccessService bi) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return HttpResults.From(await bi.SetPasswordAsync(body?.Version, http.CurrentUser(), http.RequestAborted).ConfigureAwait(false), password => ApiResults.Ok(new BiPasswordDto(password)));
        }).RequirePermission(ReportPermissions.BiManage).ConfigurationEndpoint().Produces<BiPasswordDto>().WithName("ReportsBi_SetPassword")
            .WithSummary("Makes a new password, shown only in this answer; the one before does not work any more. Refused when somebody else has changed the access since");

        api.MapDelete("/reports/bi/password", async (HttpContext http, [FromServices] BiAccessService bi) =>
            HttpResults.From(await bi.DisableAsync(http.CurrentUser(), http.RequestAborted).ConfigureAwait(false), _ => Results.NoContent()))
            .RequirePermission(ReportPermissions.BiManage).ConfigurationEndpoint().Produces(StatusCodes.Status204NoContent).WithName("ReportsBi_Disable")
            .WithSummary("Switches the access off");
    }

    private static async Task<IResult> NamesAsync<T>(HttpContext http, Guid[]? ids, Func<PageRequest, Task<Result<Page<T>>>> list)
    {
        if (!http.Paging().TryGetValue(out var paging, out var error))
        {
            return HttpResults.Problem(error);
        }

        return ids?.Length > NameList.MaxIds
            ? HttpResults.Problem(CommonErrors.ValidationFailed([CommonErrors.OutOfRangeAt("/id", 0, NameList.MaxIds)]))
            : HttpResults.From(await list(paging.Page).ConfigureAwait(false), p => ApiResults.Page(p.Items, p.NextCursor));
    }

    private static void MapSchedules(RouteGroupBuilder api)
    {
        api.MapGet("/report-schedules", async (HttpContext http, [FromServices] ScheduleService schedules, bool? all) =>
            HttpResults.From(await schedules.ListAsync(all == true, http.CurrentUser(), http.RequestAborted).ConfigureAwait(false),
                list => ApiResults.Ok(new ScheduleListDto([.. list.Select(s => ScheduleDto.Of(s, schedules))]))))
            .RequirePermission(ReportPermissions.Schedule).Produces<ScheduleListDto>().WithName("ReportSchedules_List").WithSummary("The schedules of the caller; with all=true those of everybody");

        api.MapGet("/report-schedules/recipients", async (HttpContext http, [FromServices] ScheduleRecipients recipients, string? text, Guid[]? id) =>
            await NamesAsync(http, id, page => recipients.ListAsync(text, id ?? [], page, http.RequestAborted)).ConfigureAwait(false))
            .RequirePermission(ReportPermissions.ScheduleManage).WithPaging().Produces<PageDto<ScheduleRecipient>>().WithName("ReportSchedules_ListRecipients")
            .WithSummary("The users and external contacts a schedule can be for: names only; with id only these");

        api.MapGet("/report-schedules/folders", ([FromServices] ExportFolders folders) =>
            ApiResults.Ok(new ExportFolderListDto([.. folders.Problems.Where(f => folders.Has(f.Name)).Select(f => new ExportFolderDto(f.Name, f.Problem))])))
            .RequirePermission(ReportPermissions.ScheduleManage).Produces<ExportFolderListDto>().WithName("ReportSchedules_ListFolders").WithSummary("The folders a schedule can write to: names only");

        api.MapGet("/report-schedules/{id:guid}", async (Guid id, HttpContext http, [FromServices] ScheduleService schedules) =>
            HttpResults.From(await schedules.GetAsync(id, http.CurrentUser(), http.RequestAborted).ConfigureAwait(false), s => HttpResults.Versioned(ScheduleDto.Of(s, schedules), s.Version)))
            .RequirePermission(ReportPermissions.Schedule).Produces<ScheduleDto>().WithName("ReportSchedules_Get").WithSummary("One schedule");

        api.MapPost("/report-schedules", async (ScheduleBody? body, HttpContext http, [FromServices] ScheduleService schedules, [FromServices] IUserDirectory users, [FromServices] IRegistryReader registry) =>
        {
            var user = http.CurrentUser();
            return Document(body, user, users, registry).TryGetValue(out var document, out var error)
                ? HttpResults.From(await schedules.CreateAsync(document, body!.Enabled ?? true, user, http.RequestAborted).ConfigureAwait(false),
                    s => HttpResults.CreatedVersioned("/api/v1/report-schedules/" + s.Id, ScheduleDto.Of(s, schedules), s.Version))
                : HttpResults.Problem(error);
        }).RequirePermission(ReportPermissions.Schedule).Produces<ScheduleDto>(StatusCodes.Status201Created).WithName("ReportSchedules_Create").WithSummary("Creates a schedule of the caller");

        api.MapPut("/report-schedules/{id:guid}", async (Guid id, ScheduleBody? body, HttpContext http, [FromServices] ScheduleService schedules, [FromServices] IUserDirectory users,
            [FromServices] IRegistryReader registry) =>
        {
            var user = http.CurrentUser();
            return Document(body, user, users, registry).TryGetValue(out var document, out var error)
                ? HttpResults.From(await schedules.UpdateAsync(id, document, body!.Enabled ?? true, http.ExpectedVersion() ?? -1, user, http.RequestAborted).ConfigureAwait(false),
                    s => HttpResults.Versioned(ScheduleDto.Of(s, schedules), s.Version))
                : HttpResults.Problem(error);
        }).RequirePermission(ReportPermissions.Schedule).Versioned().Produces<ScheduleDto>().WithName("ReportSchedules_Update").WithSummary("Replaces a schedule; who changes more than whether it is on becomes its owner");

        api.MapDelete("/report-schedules/{id:guid}", async (Guid id, HttpContext http, [FromServices] ScheduleService schedules) =>
            HttpResults.From(await schedules.DeleteAsync(id, http.CurrentUser(), http.RequestAborted).ConfigureAwait(false), () => Results.NoContent()))
            .RequirePermission(ReportPermissions.Schedule).Produces(StatusCodes.Status204NoContent).WithName("ReportSchedules_Delete").WithSummary("Deletes a schedule; the reports it made stay");

        api.MapPost("/report-schedules/{id:guid}/run-now", async (Guid id, HttpContext http, [FromServices] ScheduleService schedules) =>
            HttpResults.From(await schedules.RunNowAsync(id, http.CurrentUser(), http.RequestAborted).ConfigureAwait(false),
                runs => Results.Json(new ScheduleStartedDto(runs), ApiJson.Options, statusCode: StatusCodes.Status202Accepted)))
            .RequirePermission(ReportPermissions.Schedule).Heavy().Produces<ScheduleStartedDto>(StatusCodes.Status202Accepted).WithName("ReportSchedules_RunNow").WithSummary("Makes the reports of a schedule now");

        api.MapGet("/report-schedules/{id:guid}/runs", async (Guid id, HttpContext http, [FromServices] ScheduleService schedules) =>
            HttpResults.From(await schedules.RunsAsync(id, http.CurrentUser(), http.RequestAborted).ConfigureAwait(false),
                runs => ApiResults.Ok(new RunListDto([.. runs.Select(r => RunDto.Of(r, http.CurrentUser().UserId))]))))
            .RequirePermission(ReportPermissions.Schedule).Produces<RunListDto>().WithName("ReportSchedules_ListRuns").WithSummary("The latest 100 runs of a schedule; the files are named only to their reader");
    }

    private static Result<ScheduleDocument> Document(ScheduleBody? body, ICurrentUser user, IUserDirectory users, IRegistryReader registry)
    {
        List<FieldError> missing = [.. new[] { (body?.Name is null, "/name"), (body?.Template is null, "/template"), (body?.Trigger is null, "/trigger"), (body?.Formats is null, "/formats") }
            .Where(f => f.Item1).Select(f => CommonErrors.RequiredAt(f.Item2))];
        return missing.Count > 0
            ? CommonErrors.ValidationFailed(missing)
            : new ScheduleDocument(body!.Name!.Trim(), body.Template!, body.Parameters ?? [], body.Trigger!, [.. body.Formats!.Distinct().Order()], body.Culture is null ? null : ReportTexts.LanguageOf(body.Culture),
                TimeZone(body.TimeZone, user, users, registry), [.. (body.Recipients ?? (body.Contacts is { Count: > 0 } || body.Export is not null ? [] : [user.UserId.Value])).Distinct()], body.Contacts is { Count: > 0 } contacts ? [.. contacts.Distinct()] : null, body.Attach == true,
                body.Export is { } export ? new ScheduleExport(export.Folder?.Trim() ?? string.Empty, export.Pattern?.Trim() is { Length: > 0 } pattern ? pattern : ExportNames.Default) : null);
    }

    private static async Task<IResult> StartAsync(RunBody? body, HttpContext http, [FromServices] RunService runs, [FromServices] IUserDirectory users, [FromServices] IRegistryReader registry)
    {
        if (body?.Template is not { Length: > 0 } template)
        {
            return HttpResults.Problem(CommonErrors.ValidationFailed([CommonErrors.RequiredAt("/template")]));
        }

        if (body.Formats is not { Count: > 0 } formats || formats.Any(f => !Enum.IsDefined(f)))
        {
            return HttpResults.Problem(CommonErrors.ValidationFailed([CommonErrors.RequiredAt("/formats")]));
        }

        var user = http.CurrentUser();
        var request = new RunRequest(template, body.Parameters ?? [], formats, body.Culture ?? user.Language, TimeZone(body.TimeZone, user, users, registry));
        var started = await runs.StartAsync(request, user, http.RequestAborted).ConfigureAwait(false);
        return HttpResults.From(started, s => ApiResults.Accepted(s.Job));
    }

    private static string TimeZone(string? asked, ICurrentUser user, IUserDirectory users, IRegistryReader registry) =>
        asked ?? (users.Get(user.UserId).TryGetValue(out var own, out _) ? own.TimeZone : null) ?? registry.Site.DefaultTimezone;

    private static async Task<IResult> PreviewAsync(PreviewBody? body, HttpContext http, [FromServices] ReportService service, [FromServices] IUserDirectory users,
        [FromServices] IRegistryReader registry)
    {
        if (body?.Template is not { Length: > 0 } template)
        {
            return HttpResults.Problem(CommonErrors.ValidationFailed([CommonErrors.RequiredAt("/template")]));
        }

        var user = http.CurrentUser();
        var zone = TimeZone(body.TimeZone, user, users, registry);
        var html = await service.PreviewAsync(template, body.Parameters ?? new Dictionary<string, JsonElement>(), body.Culture ?? user.Language, zone, user, http.RequestAborted)
            .ConfigureAwait(false);
        return HttpResults.From(html, document => ApiResults.Ok(new PreviewDto(document)));
    }
}

/// <summary>What to preview.</summary>
/// <param name="Template">The key of the template.</param>
/// <param name="Parameters">The parameters by name.</param>
/// <param name="Culture">The language; the caller's when not given.</param>
/// <param name="TimeZone">The IANA time zone; the caller's, else the site's, when not given.</param>
internal sealed record PreviewBody(string? Template, Dictionary<string, JsonElement>? Parameters, string? Culture, string? TimeZone);

/// <summary>A preview.</summary>
/// <param name="Html">The document. Show it in a sandboxed frame.</param>
internal sealed record PreviewDto(string Html);

internal sealed record CalendarListDto(IReadOnlyList<ReportCalendar> Items);

internal sealed record TemplateDocumentListDto(IReadOnlyList<TemplateSummaryDto> Items);

/// <summary>A template to edit, or a standard one to copy.</summary>
internal sealed record TemplateSummaryDto(Guid? Id, string Key, LocalizedName Name, LocalizedName? Description, bool Standard, long Version);

/// <summary>A template as it is stored.</summary>
internal sealed record TemplateDocumentDto(Guid? Id, bool Standard, long Version, JsonElement Document);

/// <summary>A template to preview before it is saved.</summary>
/// <param name="Document">The template.</param>
/// <param name="Parameters">The parameters by name.</param>
/// <param name="Culture">The language; the caller's when not given.</param>
/// <param name="TimeZone">The IANA time zone; the caller's, else the site's, when not given.</param>
internal sealed record TemplatePreviewBody(JsonElement? Document, Dictionary<string, JsonElement>? Parameters, string? Culture, string? TimeZone);

internal sealed record TemplateListDto(IReadOnlyList<TemplateDto> Items);

/// <summary>A report the caller can run.</summary>
internal sealed record TemplateDto(Guid? Id, string Key, LocalizedName Name, LocalizedName? Description, IReadOnlyList<ReportParameter> Parameters, bool Standard, long Version)
{
    public static TemplateDto Of(StoredTemplate t) => new(t.Id, t.Template.Key, t.Template.Name, t.Template.Description, t.Template.Parameters, t.Standard, t.Version);
}

internal sealed record FormatListDto(IReadOnlyList<FormatDto> Items);

/// <summary>A format of runs.</summary>
/// <param name="Format">The format.</param>
/// <param name="Available">Whether this node makes it.</param>
/// <param name="Reason">Why not: <c>not_installed</c>, <c>sandbox</c> or <c>not_started</c>.</param>
internal sealed record FormatDto(ReportFormat Format, bool Available, string? Reason);

internal sealed record DataSourceListDto(IReadOnlyList<DataSourceDto> Items);

/// <summary>A data source for the template editor.</summary>
internal sealed record DataSourceDto(string Key, string LabelKey, IReadOnlyList<DataArgument> Arguments, IReadOnlyList<DataColumnDto> Columns, bool Sensitive)
{
    public static DataSourceDto Of(DataSourceDescriptor d) =>
        new(d.Key, d.LabelKey, d.Arguments, [.. d.Columns.Select(c => new DataColumnDto(c.Name, "reports.columns." + c.Name, c.Type, c.Numeric))], d.Sensitive);
}

internal sealed record DataColumnDto(string Name, string LabelKey, DataType Type, bool Numeric);

/// <summary>What to make.</summary>
/// <param name="Template">The key of the template.</param>
/// <param name="Formats">The formats.</param>
/// <param name="Parameters">The parameters by name.</param>
/// <param name="Culture">The language; the caller's when not given.</param>
/// <param name="TimeZone">The IANA time zone; the caller's, else the site's, when not given.</param>
internal sealed record RunBody(string? Template, List<ReportFormat>? Formats, Dictionary<string, JsonElement>? Parameters, string? Culture, string? TimeZone);

/// <summary>A run.</summary>
internal sealed record RunDto(Guid Id, string Template, long TemplateVersion, Guid Reader, ReportRunStatus Status, string Culture, string TimeZone, JsonElement Parameters, DateTimeOffset QueuedAt,
    DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt, long Rows, string? ErrorCode, IReadOnlyList<ReportOutput> Outputs, Guid? Schedule, DateTimeOffset? ScheduledAt)
{
    /// <summary>The run as <paramref name="caller"/> sees it: the files are named only to their reader.</summary>
    public static RunDto Of(RunRecord r, UserId caller) => new(r.Id, r.Template, r.TemplateVersion, r.Reader, (ReportRunStatus)r.Status, r.Culture, r.TimeZone,
        JsonSerializer.Deserialize(r.Parameters, ReportJson.Default.JsonElement), r.QueuedAt, r.StartedAt, r.FinishedAt, r.Rows, r.Error,
        r.Reader == caller.Value ? JsonSerializer.Deserialize(r.Outputs, ReportJson.Default.ListReportOutput) ?? [] : [], r.Schedule, r.ScheduledAt);
}

internal sealed record RunListDto(IReadOnlyList<RunDto> Items);

/// <summary>The reports of a schedule that wait to be made.</summary>
/// <param name="Runs">One run per recipient.</param>
internal sealed record ScheduleStartedDto(IReadOnlyList<Guid> Runs);

/// <summary>A schedule to save.</summary>
/// <param name="Name">Its name.</param>
/// <param name="Template">The key of the template.</param>
/// <param name="Parameters">The parameters by name.</param>
/// <param name="Trigger">When.</param>
/// <param name="Formats">The formats.</param>
/// <param name="Culture">The language; that of each recipient when not given.</param>
/// <param name="TimeZone">The IANA time zone; the caller's, else the site's, when not given.</param>
/// <param name="Recipients">The users; the caller when not given. Others need <c>reports.schedule.manage</c>.</param>
/// <param name="Contacts">The external contacts, who get the report of the owner by e-mail; need <c>reports.schedule.manage</c>, and no template with sensitive data or about persons.</param>
/// <param name="Attach">Whether the users get the files by e-mail too, where they stay when a right is taken away; only a link when not given.</param>
/// <param name="Enabled">Whether it is on; so when not given.</param>
/// <param name="Export">The folder the report of the owner is written to; needs <c>reports.schedule.manage</c>, and no template with sensitive data or about persons.</param>
internal sealed record ScheduleBody(string? Name, string? Template, Dictionary<string, JsonElement>? Parameters, ScheduleTrigger? Trigger, List<ReportFormat>? Formats, string? Culture, string? TimeZone,
    List<Guid>? Recipients, List<Guid>? Contacts, bool? Attach, bool? Enabled, ScheduleExportBody? Export = null);

/// <summary>Where the files are written.</summary>
/// <param name="Folder">The name of an export folder.</param>
/// <param name="Pattern">The names of the files: text with <c>{schedule}</c>, <c>{template}</c>, <c>{date}</c> and <c>{time}</c>; the schedule and the date when not given.</param>
internal sealed record ScheduleExportBody(string? Folder, string? Pattern);

/// <summary>Where the files are written.</summary>
/// <param name="Folder">The name of an export folder.</param>
/// <param name="Pattern">The names of the files.</param>
internal sealed record ScheduleExportDto(string Folder, string Pattern);

internal sealed record ExportFolderListDto(IReadOnlyList<ExportFolderDto> Items);

/// <summary>An export folder of the node that answers.</summary>
/// <param name="Name">Its name in the settings.</param>
/// <param name="ProblemCode">What is wrong with it.</param>
internal sealed record ExportFolderDto(string Name, string? ProblemCode);

internal sealed record ScheduleListDto(IReadOnlyList<ScheduleDto> Items);

/// <summary>A schedule.</summary>
/// <param name="Id">Its id.</param>
/// <param name="Name">Its name.</param>
/// <param name="Owner">Who answers for it.</param>
/// <param name="Template">The key of the template.</param>
/// <param name="Parameters">The parameters by name.</param>
/// <param name="Trigger">When.</param>
/// <param name="Formats">The formats.</param>
/// <param name="Culture">The language; that of each recipient when not given.</param>
/// <param name="TimeZone">The IANA time zone.</param>
/// <param name="Recipients">The users.</param>
/// <param name="Contacts">The external contacts.</param>
/// <param name="Attach">Whether the users get the files by e-mail too.</param>
/// <param name="Enabled">Whether it is on.</param>
/// <param name="NextRunAt">When it is due next.</param>
/// <param name="LastRunAt">When it was due last.</param>
/// <param name="ProblemCode">Why there was no report the last time, or why it stopped.</param>
/// <param name="Version">The version.</param>
/// <param name="Export">The folder the report of the owner is written to.</param>
internal sealed record ScheduleDto(Guid Id, string Name, Guid Owner, string Template, IReadOnlyDictionary<string, JsonElement> Parameters, ScheduleTrigger Trigger, IReadOnlyList<ReportFormat> Formats,
    string? Culture, string TimeZone, IReadOnlyList<Guid> Recipients, IReadOnlyList<Guid> Contacts, bool Attach, bool Enabled, DateTimeOffset? NextRunAt, DateTimeOffset? LastRunAt, string? ProblemCode, long Version, ScheduleExportDto? Export)
{
    public static ScheduleDto Of(Schedule s, ScheduleService service) => new(s.Id, s.Document.Name, s.Owner.Value, s.Document.Template, s.Document.Parameters, s.Document.Trigger, s.Document.Formats, s.Document.Culture,
        s.Document.TimeZone, s.Document.Recipients, s.Document.Contacts ?? [], s.Document.Attach, s.Enabled, service.NextOf(s), s.LastRunAt, s.Problem, s.Version, s.Document.Export is { } e ? new ScheduleExportDto(e.Folder, e.Pattern) : null);
}

/// <summary>The access of BI tools.</summary>
/// <param name="Role">The name to sign in with.</param>
/// <param name="Enabled">Whether it can sign in to every database of the list.</param>
/// <param name="Version">Another one after each change.</param>
/// <param name="Databases">The databases: one, unless the stores of the site are apart.</param>
internal sealed record BiAccessDto(string Role, bool Enabled, string Version, IReadOnlyList<BiDatabaseDto> Databases)
{
    public static BiAccessDto Of(IReadOnlyList<(DatabaseDefinition Database, BiAccessState State)> states) => new(states[0].State.Role, states.All(s => s.State.Enabled), BiAccessService.VersionOf(states.Select(s => s.State)),
        [.. states.Select(s => new BiDatabaseDto(s.Database.Host, s.Database.Port, s.Database.Database, s.State.ViewsReady, s.State.RoleExists, s.State.Enabled, s.State.Unsafe, s.State.CanManage,
            s.State.Connections, s.State.Commands is { } c ? new BiCommandsDto(c.Enable, c.Renew, c.Disable) : null, s.State.Close))]);
}

/// <summary>One database, as the node reaches it.</summary>
/// <param name="Host">The server.</param>
/// <param name="Port">Its port.</param>
/// <param name="Name">The database.</param>
/// <param name="ViewsReady">Whether the views are there.</param>
/// <param name="RoleExists">Whether the role is there.</param>
/// <param name="Enabled">Whether the role can sign in.</param>
/// <param name="RoleUnsafe">Whether the role can do more than read the views: the node leaves it alone.</param>
/// <param name="CanManage">Whether the node may make and change the role.</param>
/// <param name="Connections">How many connections the role has now.</param>
/// <param name="Commands">Where the node may not: what an administrator of the database has to run.</param>
/// <param name="Close">What an administrator runs to close ways to write that are open to everybody, so to the role too.</param>
internal sealed record BiDatabaseDto(string Host, int Port, string Name, bool ViewsReady, bool RoleExists, bool Enabled, bool RoleUnsafe, bool CanManage, int Connections, BiCommandsDto? Commands, string? Close);

/// <summary>For an administrator of the database.</summary>
internal sealed record BiCommandsDto(string Enable, string Renew, string Disable);

/// <summary>A new password.</summary>
/// <param name="Version">The version of the access that the person has seen.</param>
internal sealed record BiPasswordBody(string? Version);

/// <summary>The password, once.</summary>
internal sealed record BiPasswordDto(string Password);
