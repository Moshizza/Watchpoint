using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Watchpoint.Api.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Registry.Contracts;
using Watchpoint.Reports.Contracts;
using Watchpoint.Reports.Internal;
using Watchpoint.Reports.Internal.Catalogue;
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

        api.MapPost("/reports/preview", PreviewAsync).RequirePermission(ReportPermissions.Run).Heavy().Produces<PreviewDto>().WithName("Reports_Preview")
            .WithSummary("A report as an HTML document, tables cut at 200 rows");
        return endpoints;
    }

    private static async Task<IResult> PreviewAsync(PreviewBody? body, HttpContext http, [FromServices] ReportService service, [FromServices] IUserDirectory users,
        [FromServices] IRegistryReader registry)
    {
        if (body?.Template is not { Length: > 0 } template)
        {
            return HttpResults.Problem(CommonErrors.ValidationFailed([CommonErrors.RequiredAt("/template")]));
        }

        var user = http.CurrentUser();
        var zone = body.TimeZone ?? (users.Get(user.UserId).TryGetValue(out var own, out _) ? own.TimeZone : null) ?? registry.Site.DefaultTimezone;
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

internal sealed record DataSourceListDto(IReadOnlyList<DataSourceDto> Items);

/// <summary>A data source for the template editor.</summary>
internal sealed record DataSourceDto(string Key, string LabelKey, IReadOnlyList<DataArgument> Arguments, IReadOnlyList<DataColumnDto> Columns, bool Sensitive)
{
    public static DataSourceDto Of(DataSourceDescriptor d) =>
        new(d.Key, d.LabelKey, d.Arguments, [.. d.Columns.Select(c => new DataColumnDto(c.Name, "reports.columns." + c.Name, c.Type, c.Numeric))], d.Sensitive);
}

internal sealed record DataColumnDto(string Name, string LabelKey, DataType Type, bool Numeric);
