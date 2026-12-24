using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Watchpoint.Api.Contracts;
using Watchpoint.Audit.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Registry.Contracts;
using Watchpoint.Reports.Contracts;
using Watchpoint.Reports.Internal;
using Watchpoint.Reports.Internal.Catalogue;
using Watchpoint.Reports.Internal.Model;
using Watchpoint.Reports.Internal.Pdf;
using Watchpoint.Reports.Internal.Runs;
using Watchpoint.Reports.Internal.Storage;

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

        api.MapGet("/report-data-sources", ([FromServices] DataSourceCatalogue catalogue) =>
            ApiResults.Ok(new DataSourceListDto([.. catalogue.All.Select(s => s.Descriptor).OrderBy(d => d.Key, StringComparer.Ordinal).Select(DataSourceDto.Of)])))
            .RequirePermission(ReportPermissions.ConfigEdit).ConfigurationEndpoint().Produces<DataSourceListDto>().WithName("ReportDataSources_List")
            .WithSummary("The data sources of templates");

        api.MapGet("/report-formats", ([FromServices] PdfBrowser pdf) =>
            ApiResults.Ok(new FormatListDto([.. Enum.GetValues<ReportFormat>().Select(f => (Format: f, Reason: f == ReportFormat.Pdf ? pdf.Unavailable : null))
                .Select(f => new FormatDto(f.Format, f.Reason is null, f.Reason))])))
            .RequirePermission(ReportPermissions.Run).Produces<FormatListDto>().WithName("ReportFormats_List").WithSummary("The formats of runs, and why one is not available on this node");

        api.MapPost("/reports/preview", PreviewAsync).RequirePermission(ReportPermissions.Run).Heavy().Produces<PreviewDto>().WithName("Reports_Preview")
            .WithSummary("A report as an HTML document, tables cut at 200 rows");

        api.MapPost("/reports/runs", StartAsync).RequirePermission(ReportPermissions.Run).Heavy().WithName("Reports_Run").WithSummary("Makes the files of a report (job; the result names the run)");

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
        }).RequirePermission(ReportPermissions.Run).WithPaging().WithName("Reports_ListRuns").WithSummary("The runs of the caller, newest first; with all=true those of everybody");

        api.MapGet("/reports/runs/{id:guid}", async (Guid id, HttpContext http, [FromServices] RunStore runs) =>
        {
            var user = http.CurrentUser();
            return await runs.FindAsync(id, http.RequestAborted).ConfigureAwait(false) is { } run
                && (run.Reader == user.UserId.Value || await user.HasPermissionAsync(PermissionCode.FromTrusted(AuditEndpoints.ViewPermission), http.RequestAborted).ConfigureAwait(false))
                ? ApiResults.Ok(RunDto.Of(run, user.UserId))
                : HttpResults.Problem(ReportErrors.RunNotFound(id));
        }).RequirePermission(ReportPermissions.Run).Produces<RunDto>().WithName("Reports_GetRun").WithSummary("One run with its files");
        return endpoints;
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
    DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt, long Rows, string? ErrorCode, IReadOnlyList<ReportOutput> Outputs)
{
    /// <summary>The run as <paramref name="caller"/> sees it: the files are named only to their reader.</summary>
    public static RunDto Of(RunRecord r, UserId caller) => new(r.Id, r.Template, r.TemplateVersion, r.Reader, (ReportRunStatus)r.Status, r.Culture, r.TimeZone,
        JsonSerializer.Deserialize(r.Parameters, ReportJson.Default.JsonElement), r.QueuedAt, r.StartedAt, r.FinishedAt, r.Rows, r.Error,
        r.Reader == caller.Value ? JsonSerializer.Deserialize(r.Outputs, ReportJson.Default.ListReportOutput) ?? [] : []);
}
