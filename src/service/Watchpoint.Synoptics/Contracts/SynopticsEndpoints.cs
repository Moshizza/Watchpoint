using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Watchpoint.Api.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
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
        group.MapGet("/", ListAsync).WithPaging().OperationRead().WithName("Synoptics_List").WithSummary("The plans the caller may open");
        group.MapGet("/{id:guid}", GetAsync).OperationRead().WithName("Synoptics_Get").WithSummary("A plan, without what the caller may not see");
        group.MapGet("/for-location/{id:guid}", ForLocationAsync).OperationRead().WithName("Synoptics_ForLocation")
            .WithSummary("The plan of the location, or of the nearest one above");
        group.MapGet("/for-device/{id:guid}", ForDeviceAsync).OperationRead().WithName("Synoptics_ForDevice").WithSummary("The plans that show the device");
        return endpoints;
    }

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

    private static SynopticReader Reader(IServiceProvider services) => (SynopticReader)services.GetService(typeof(SynopticReader))!;

    private static ISight Sight(HttpContext http, IServiceProvider services)
    {
        var user = http.CurrentUser();
        return ((ISights)services.GetService(typeof(ISights))!).Of(user.UserId, user.ClientKind, user.IsAdministrator);
    }

    /// <summary>A plan in a list.</summary>
    internal sealed record PlanDto(Guid Id, string Kind, IReadOnlyDictionary<string, string> Name,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] Guid? Location, long Version)
    {
        public static PlanDto Of(PlanItem item) => new(item.Id, item.Kind, item.Name, item.Location, item.Version);
    }

    /// <summary>A plan document.</summary>
    internal sealed record PlanDocumentDto(long Version, System.Text.Json.Nodes.JsonObject Document);
}
