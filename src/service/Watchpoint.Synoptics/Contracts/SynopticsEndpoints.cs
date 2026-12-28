using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Watchpoint.Synoptics.Internal;
using Watchpoint.Api.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Synoptics.Internal.Backgrounds;
using Watchpoint.Synoptics.Internal.Reading;

namespace Watchpoint.Synoptics.Contracts;

/// <summary>Reading published plans (spec SYN §5.2): every answer is what the caller may see. Plans are written through configuration only.</summary>
public static class SynopticsEndpoints
{
    private const string View = "operate.devices.view";

    /// <summary>Maps <c>/api/v1/synoptics</c>.</summary>
    /// <param name="endpoints">The route builder.</param>
    /// <returns>The route builder.</returns>
    public static IEndpointRouteBuilder MapSynopticsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var group = endpoints.MapGroup("/api/v1/synoptics").WithTags("Synoptics").RequirePermission(View);
        group.MapGet("/", ListAsync).WithPaging().OperationRead().Produces<PageDto<PlanDto>>().WithName("Synoptics_List").WithSummary("The plans the caller may open");
        group.MapGet("/web-addresses", ([FromServices] SynopticsSettings settings) => Results.Json(
                new WebAddressesDto([.. UrlAllowList.Pages(settings.AllowedUrls).Select(a => a.AbsoluteUri)], settings.AllowedUrls), ApiJson.Options))
            .OperationRead().Produces<WebAddressesDto>().WithName("Synoptics_WebAddresses").WithSummary("The addresses a web page widget may show");
        group.MapGet("/{id:guid}", GetAsync).OperationRead().Produces<PlanDocumentDto>().WithName("Synoptics_Get").WithSummary("A plan, without what the caller may not see");
        group.MapGet("/for-location/{id:guid}", ForLocationAsync).OperationRead().Produces<PlanDto>().WithName("Synoptics_ForLocation")
            .WithSummary("The plan of the location, or of the nearest one above");
        group.MapGet("/for-device/{id:guid}", ForDeviceAsync).OperationRead().Produces<PageDto<PlanDto>>().WithName("Synoptics_ForDevice").WithSummary("The plans that show the device");
        group.MapGet("/{id:guid}/thumbnail", ThumbnailAsync).OperationRead().Produces(StatusCodes.Status200OK, contentType: "image/png").WithName("Synoptics_Thumbnail").WithSummary("A small picture of the plan's background");

        // Editors with no device rights need these too: each answers by the file's own rule.
        var shared = endpoints.MapGroup("/api/v1/synoptics").WithTags("Synoptics").RequireAuthentication();
        shared.MapGet("/tiles/{fileId:guid}", PyramidAsync).OperationRead().Produces<PyramidDto>().WithName("Synoptics_Tiles").WithSummary("The size and levels of a tiled background");
        shared.MapGet("/tiles/{fileId:guid}/{z:int}/{x:int}/{y:int}.png", TileAsync).OperationRead().Produces(StatusCodes.Status200OK, contentType: "image/png").WithName("Synoptics_Tile").WithSummary("One tile");
        shared.MapGet("/symbols", SymbolsAsync).OperationRead().Produces<SymbolsDto>().WithName("Synoptics_Symbols").WithSummary("The symbols to choose from");
        shared.MapGet("/symbols/{id:guid}", SymbolAsync).OperationRead().Produces<PlanDocumentDto>().WithName("Synoptics_Symbol").WithSummary("A smart symbol of the site");

        var editing = endpoints.MapGroup("/api/v1/synoptics").WithTags("Synoptics").RequirePermission("config.synoptics.edit");
        editing.MapPost("/backgrounds", BackgroundAsync).ConfigurationEndpoint().AnswersJob().WithName("Synoptics_ProcessBackground")
            .WithSummary("Makes an uploaded file a background, as a job");
        return endpoints;
    }

    internal sealed record WebAddressesDto(IReadOnlyList<string> Items, IReadOnlyList<string> Links);

    private static async Task<IResult> ListAsync(HttpContext http, [FromServices] IServiceProvider services,
        [FromQuery] Guid? location = null, [FromQuery] string? kind = null, [FromQuery] string? text = null)
    {
        if (!http.Paging().TryGetValue(out var paging, out var error))
        {
            return HttpResults.Problem(error);
        }

        Guid? after = null;
        if (paging.Page.Cursor is { } cursor)
        {
            if (!Guid.TryParse(cursor, out var id))
            {
                return HttpResults.Problem(CommonErrors.ValidationFailed([FieldError.Create("/query/cursor", CommonErrorCodes.CursorInvalid)]));
            }

            after = id;
        }

        var all = await Reader(services).ListAsync(Sight(http, services), location, kind, text, http.RequestAborted).ConfigureAwait(false);
        var page = all.Where(p => after is null || p.Id.CompareTo(after.Value) > 0).Take(paging.Page.Limit + 1).ToList();
        var more = page.Count > paging.Page.Limit;
        if (more)
        {
            page.RemoveAt(page.Count - 1);
        }

        return ApiResults.Page(page.Select(PlanDto.Of).ToList(), more ? page[^1].Id.ToString("D") : null);
    }

    private static async Task<IResult> GetAsync(Guid id, HttpContext http, [FromServices] IServiceProvider services)
    {
        var found = await Reader(services).GetAsync(id, Sight(http, services), http.RequestAborted).ConfigureAwait(false);

        // No version tag: what the answer holds depends on the caller's rights as much as on the plan.
        return HttpResults.From(found, plan => Results.Json(new PlanDocumentDto(plan.Version, plan.Document), ApiJson.Options));
    }

    private static async Task<IResult> ForLocationAsync(Guid id, HttpContext http, [FromServices] IServiceProvider services)
    {
        var found = await Reader(services).ForLocationAsync(LocationId.From(id), Sight(http, services), http.RequestAborted).ConfigureAwait(false);
        return found is null
            ? HttpResults.Problem(Error.NotFound(SynopticErrors.NotFound, ("id", id.ToString("D"))))
            : Results.Json(PlanDto.Of(found), ApiJson.Options);
    }

    private static async Task<IResult> ForDeviceAsync(Guid id, HttpContext http, [FromServices] IServiceProvider services)
    {
        var found = await Reader(services).ForDeviceAsync(DeviceId.From(id), Sight(http, services), http.RequestAborted).ConfigureAwait(false);
        return ApiResults.Page(found.Select(PlanDto.Of).ToList(), null);
    }

    private static async Task<IResult> ThumbnailAsync(Guid id, HttpContext http, [FromServices] IServiceProvider services)
    {
        var found = await Reader(services).ThumbnailAsync(id, Sight(http, services), http.RequestAborted).ConfigureAwait(false);
        return HttpResults.From(found, png => Picture(http, png, "private, no-cache"));
    }

    private static async Task<IResult> PyramidAsync(Guid fileId, HttpContext http, [FromServices] IServiceProvider services)
    {
        var found = await Service<TileReader>(services)
            .PyramidAsync(FileId.From(fileId), http.CurrentUser().UserId, Sight(http, services), http.RequestAborted).ConfigureAwait(false);
        return HttpResults.From(found, p => Results.Json(new PyramidDto(p.Width, p.Height, p.TileSize, p.Levels), ApiJson.Options));
    }

    private static async Task<IResult> TileAsync(Guid fileId, int z, int x, int y, HttpContext http, [FromServices] IServiceProvider services)
    {
        var found = await Service<TileReader>(services)
            .TileAsync(FileId.From(fileId), z, x, y, http.CurrentUser().UserId, Sight(http, services), http.RequestAborted).ConfigureAwait(false);

        // A tile never changes, but who may see it does: only the caller's own cache keeps it.
        return HttpResults.From(found, png => Picture(http, png, "private, max-age=31536000, immutable"));
    }

    private static async Task<IResult> SymbolsAsync(HttpContext http, [FromServices] IServiceProvider services)
    {
        var user = http.CurrentUser();
        var symbols = await Service<SymbolLibrary>(services).ListAsync(user.Language, user.UserId, Sight(http, services), http.RequestAborted).ConfigureAwait(false);
        return Results.Json(
            new SymbolsDto(symbols.Types, [.. symbols.Site.Select(s => new SiteSymbolDto(s.File, s.Name, s.ContentType))],
                [.. symbols.Smart.Select(s => new SmartSymbolDto(s.Id, s.Name, s.Plans))], symbols.ChangesSmart),
            ApiJson.Options);
    }

    private static async Task<IResult> SymbolAsync(Guid id, HttpContext http, [FromServices] IServiceProvider services)
    {
        var found = await Service<SymbolLibrary>(services).SmartAsync(id, Sight(http, services), http.RequestAborted).ConfigureAwait(false);
        return HttpResults.From(found, symbol =>
            Results.Json(new PlanDocumentDto(symbol.Version, System.Text.Json.Nodes.JsonObject.Create(symbol.Content)!), ApiJson.Options));
    }

    private static async Task<IResult> BackgroundAsync(BackgroundRequest body, HttpContext http, [FromServices] IServiceProvider services,
        [FromServices] IJobRegistry jobs)
    {
        var user = http.CurrentUser().UserId;
        var background = Service<BackgroundService>(services);
        var checkedFile = await background.CheckAsync(FileId.From(body.FileId), user, Sight(http, services), http.RequestAborted).ConfigureAwait(false);
        return HttpResults.From(checkedFile, file =>
            ApiResults.Accepted(jobs.Start(BackgroundService.JobKind, user, (progress, ct) => background.ProcessAsync(file, user, progress, ct))));
    }

    private static IResult Picture(HttpContext http, byte[] png, string caching)
    {
        http.Response.Headers.CacheControl = caching;
        http.Response.Headers.XContentTypeOptions = "nosniff";
        return Results.Bytes(png, "image/png");
    }

    private static T Service<T>(IServiceProvider services) => (T)services.GetService(typeof(T))!;

    private static SynopticReader Reader(IServiceProvider services) => (SynopticReader)services.GetService(typeof(SynopticReader))!;

    private static ISight Sight(HttpContext http, IServiceProvider services)
    {
        var user = http.CurrentUser();
        return ((ISights)services.GetService(typeof(ISights))!).Of(user.UserId, user.ClientKind, user.IsAdministrator);
    }

    /// <summary>A plan in a list.</summary>
    internal sealed record PlanDto(Guid Id, string Kind, IReadOnlyDictionary<string, string> Name,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] Guid? Location, long Version, bool Thumbnail)
    {
        public static PlanDto Of(PlanItem item) => new(item.Id, item.Kind, item.Name, item.Location, item.Version, item.Thumbnail);
    }

    /// <summary>A file to make a background of.</summary>
    internal sealed record BackgroundRequest(Guid FileId);

    /// <summary>The size of a tiled background.</summary>
    internal sealed record PyramidDto(int Width, int Height, int TileSize, int Levels);

    /// <summary>The symbols, and whether the caller may make, change and delete smart symbols of the site.</summary>
    internal sealed record SymbolsDto(IReadOnlyList<string> Types, IReadOnlyList<SiteSymbolDto> Site, IReadOnlyList<SmartSymbolDto> Smart, bool ChangesSmart);

    /// <summary>A site symbol.</summary>
    internal sealed record SiteSymbolDto(Guid File, string Name, string ContentType);

    /// <summary>A smart symbol, and how many published plans use it, of those the caller may know of.</summary>
    internal sealed record SmartSymbolDto(Guid Id, string Name, int Plans);

    /// <summary>A plan, or a smart symbol.</summary>
    internal sealed record PlanDocumentDto(long Version, System.Text.Json.Nodes.JsonObject Document);
}
