using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Watchpoint.Api.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Maintenance.Contracts;

namespace Watchpoint.Maintenance;

/// <summary>REST endpoints of the maintenance module (spec MNT §7).</summary>
public static class MaintenanceEndpoints
{
    private const string ConfigMaintenance = "config.maintenance";
    private const string AdminHealthView = "admin.health.view";
    private const string AdminAuditView = "admin.audit.view";

    /// <summary>Maps <c>/system/status</c> and <c>/maintenance</c>.</summary>
    /// <param name="endpoints">The route builder.</param>
    /// <returns>The same builder.</returns>
    public static IEndpointRouteBuilder MapMaintenanceEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var api = endpoints.MapGroup("/api/v1").WithTags("Maintenance");

        api.MapGet("/system/status", ([FromServices] IMaintenanceStatus status, [FromServices] IUserDirectory users) => ApiResults.Ok(StatusDto.Of(status, users)))
            .AllowAnonymous().Produces<StatusDto>().WithName("Maintenance_Status").WithSummary("Whether site-wide maintenance is active (anonymous, rate-limited)");

        api.MapGet("/maintenance", async (HttpContext http, [FromServices] IMaintenanceStatus status) =>
            await HasEitherAsync(http, ConfigMaintenance, AdminHealthView).ConfigureAwait(false)
                ? ApiResults.Items(status.Active.Select(PeriodDto.Of))
                : HttpResults.Problem(CommonErrors.Forbidden(PermissionCode.FromTrusted(ConfigMaintenance))))
            .RequireAuthentication().Produces<ItemsDto<PeriodDto>>().WithName("Maintenance_ListActive").WithSummary("Active periods");

        api.MapPost("/maintenance/impact", async (ImpactBody body, HttpContext http, [FromServices] IMaintenanceService service) =>
        {
            if (!ToScope(body.Scope).TryGetValue(out var scope, out var error))
            {
                return HttpResults.Problem(error);
            }

            return HttpResults.From(await service.PreviewImpactAsync(scope, http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false), i => ApiResults.Ok(ImpactDto.Of(i)));
        }).RequirePermission(ConfigMaintenance).ConfigurationEndpoint().Produces<ImpactDto>().WithName("Maintenance_PreviewImpact").WithSummary("Who would be locked out and what still runs");

        api.MapPost("/maintenance", async (StartBody body, HttpContext http, [FromServices] IMaintenanceService service) =>
        {
            if (!ToScope(body.Scope).TryGetValue(out var scope, out var scopeError))
            {
                return HttpResults.Problem(scopeError);
            }

            if (!ToNotifications(body.Notifications).TryGetValue(out var notifications, out var notificationsError))
            {
                return HttpResults.Problem(notificationsError);
            }

            var request = new StartMaintenanceRequest(scope, body.Reason ?? string.Empty, body.ExpectedEnd, body.AutoEnd, notifications,
                body.PauseNonSafetyAutomations, body.NotifyGroup is { } g ? UserGroupId.From(g) : null, body.ImpactConfirmationToken ?? string.Empty);
            return HttpResults.From(await service.StartAsync(request, http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false),
                p => HttpResults.CreatedVersioned("/api/v1/maintenance/" + p.Id, PeriodDto.Of(p), p.Version));
        }).RequirePermission(ConfigMaintenance).ConfigurationEndpoint().Produces<PeriodDto>(StatusCodes.Status201Created).WithName("Maintenance_Start").WithSummary("Starts a maintenance period");

        api.MapPatch("/maintenance/{id:guid}", async (Guid id, ExtendBody body, HttpContext http, [FromServices] IMaintenanceService service) =>
            HttpResults.From(await service.ExtendAsync(id, body.ExpectedEnd, body.Reason, http.CurrentUser().UserId, http.ExpectedVersion() ?? -1, http.RequestAborted).ConfigureAwait(false),
                p => HttpResults.Versioned(PeriodDto.Of(p), p.Version)))
            .RequirePermission(ConfigMaintenance).ConfigurationEndpoint().Versioned().Produces<PeriodDto>().WithName("Maintenance_Extend").WithSummary("Extends an active period's expected end");

        api.MapPost("/maintenance/{id:guid}/end", async (Guid id, HttpContext http, [FromServices] IMaintenanceService service) =>
            HttpResults.From(await service.EndAsync(id, http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false), p => ApiResults.Ok(PeriodDto.Of(p))))
            .RequirePermission(ConfigMaintenance).ConfigurationEndpoint().Produces<PeriodDto>().WithName("Maintenance_End").WithSummary("Ends an active period");

        api.MapGet("/maintenance/history", async (DateTimeOffset from, DateTimeOffset to, HttpContext http, [FromServices] IMaintenanceService service) =>
        {
            if (!await HasEitherAsync(http, AdminAuditView, ConfigMaintenance).ConfigureAwait(false))
            {
                return HttpResults.Problem(CommonErrors.Forbidden(PermissionCode.FromTrusted(AdminAuditView)));
            }

            if (!http.Paging().TryGetValue(out var paging, out var pagingError))
            {
                return HttpResults.Problem(pagingError);
            }

            var page = await service.HistoryAsync(from, to, paging.Page, http.RequestAborted).ConfigureAwait(false);
            return ApiResults.Page([.. page.Items.Select(PeriodDto.Of)], page.NextCursor);
        }).RequireAuthentication().WithPaging().Produces<PageDto<PeriodDto>>().WithName("Maintenance_History").WithSummary("Periods for reports");

        return endpoints;
    }

    private static async Task<bool> HasEitherAsync(HttpContext http, string a, string b)
    {
        var user = http.CurrentUser();
        return await user.HasPermissionAsync(PermissionCode.FromTrusted(a), http.RequestAborted).ConfigureAwait(false)
            || await user.HasPermissionAsync(PermissionCode.FromTrusted(b), http.RequestAborted).ConfigureAwait(false);
    }

    private static Result<MaintenanceScope> ToScope(ScopeBody? body)
    {
        if (body is null || body.WholeSite)
        {
            return MaintenanceScope.Site;
        }

        if (body.Locations is not { Count: > 0 })
        {
            return CommonErrors.ValidationFailed([CommonErrors.RequiredAt("/scope/locations")]);
        }

        return MaintenanceScope.OfLocations([.. body.Locations.Select(LocationId.From)]);
    }

    private static Result<MaintenanceNotificationMode> ToNotifications(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return MaintenanceNotificationMode.Continue;
        }

        return Enum.TryParse<MaintenanceNotificationMode>(value, ignoreCase: true, out var mode) && Enum.IsDefined(mode)
            ? mode
            : CommonErrors.ValidationFailed([CommonErrors.NotAllowedAt("/notifications", ["continue", "suppress", "criticalOnly"])]);
    }

    internal sealed record PeriodDto(
        Guid Id,
        bool WholeSite,
        IReadOnlyList<Guid>? Locations,
        string Reason,
        Guid StartedBy,
        DateTimeOffset StartedAt,
        DateTimeOffset ExpectedEnd,
        bool AutoEnd,
        string Notifications,
        bool PauseNonSafetyAutomations,
        Guid? NotifyGroup,
        DateTimeOffset? EndedAt,
        Guid? EndedBy,
        string? EndReason,
        long Version)
    {
        public static PeriodDto Of(MaintenancePeriod p) => new(
            p.Id,
            p.Scope.WholeSite,
            p.Scope.Locations?.Select(l => l.Value).ToList(),
            p.Reason,
            p.StartedBy.Value,
            p.StartedAt,
            p.ExpectedEnd,
            p.AutoEnd,
            p.Notifications.ToString(),
            p.PauseNonSafetyAutomations,
            p.NotifyGroup?.Value,
            p.EndedAt,
            p.EndedBy?.Value,
            p.EndReason?.ToString(),
            p.Version);
    }

    internal sealed record ImpactedUserDto(Guid UserId, string DisplayName)
    {
        public static ImpactedUserDto Of(ImpactedUser u) => new(u.UserId.Value, u.DisplayName);
    }

    internal sealed record ImpactDto(
        int OperationSessionsToClose,
        IReadOnlyList<ImpactedUserDto> UsersLockedOut,
        IReadOnlyList<ImpactedUserDto> UsersKeepingAccess,
        int DevicesAffected,
        int OpenAlarmsAffected,
        IReadOnlyList<string> StillRunning,
        string ConfirmationToken)
    {
        public static ImpactDto Of(MaintenanceImpact i) => new(
            i.OperationSessionsToClose,
            [.. i.UsersLockedOut.Select(ImpactedUserDto.Of)],
            [.. i.UsersKeepingAccess.Select(ImpactedUserDto.Of)],
            i.DevicesAffected,
            i.OpenAlarmsAffected,
            i.StillRunning,
            i.ConfirmationToken);
    }

    internal sealed record MaintenanceSummaryDto(bool Active, string? StartedBy, string? Reason, DateTimeOffset? ExpectedEnd);

    internal sealed record StatusDto(MaintenanceSummaryDto? Maintenance, long Version)
    {
        public static StatusDto Of(IMaintenanceStatus status, IUserDirectory users)
        {
            var active = status.Active.FirstOrDefault(p => p.Scope.WholeSite);
            if (active is null)
            {
                return new StatusDto(null, 0);
            }

            var startedBy = users.Get(active.StartedBy).TryGetValue(out var user, out _) ? user.DisplayName : null;
            return new StatusDto(new MaintenanceSummaryDto(true, startedBy, active.Reason, active.ExpectedEnd), active.Version);
        }
    }

    private sealed record ScopeBody(bool WholeSite, List<Guid>? Locations);

    private sealed record ImpactBody(ScopeBody? Scope);

    private sealed record StartBody(
        ScopeBody? Scope,
        string? Reason,
        DateTimeOffset ExpectedEnd,
        bool AutoEnd = true,
        string? Notifications = null,
        bool PauseNonSafetyAutomations = false,
        Guid? NotifyGroup = null,
        string? ImpactConfirmationToken = null);

    private sealed record ExtendBody(DateTimeOffset ExpectedEnd, string? Reason);
}
