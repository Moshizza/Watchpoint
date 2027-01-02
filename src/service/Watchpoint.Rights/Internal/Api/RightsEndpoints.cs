using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Watchpoint.Api.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Rights.Contracts;
using Watchpoint.Rights.Internal;
using Watchpoint.Rights.Internal.Configuration;
using Watchpoint.Rights.Internal.Escalation;
using Watchpoint.Rights.Internal.Evaluation;
using Watchpoint.Rights.Internal.Storage;

namespace Watchpoint.Rights;

/// <summary>REST endpoints of the rights module (spec RGT §12, part 1).</summary>
public static class RightsEndpoints
{
    private static readonly PermissionCode View = PermissionCode.FromTrusted("config.rights.view");

    /// <summary>Maps <c>/permissions</c>, <c>/users/{id}/grants</c>, <c>/users/{id}/effective</c>, <c>/me/permissions</c> and <c>/user-groups</c>.</summary>
    /// <param name="endpoints">The route builder.</param>
    /// <returns>The same builder.</returns>
    public static IEndpointRouteBuilder MapRightsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var api = endpoints.MapGroup("/api/v1").WithTags("Rights");

        api.MapGet("/permissions", ([FromServices] IPermissionCatalogue c) => ApiResults.Items(c.All.Select(PermissionDto.Of)))
            .RequireAuthentication().Produces<ItemsDto<PermissionDto>>().WithName("Rights_ListPermissions").WithSummary("Permission catalogue with label keys");

        api.MapGet("/me/permissions", (HttpContext http, [FromServices] IPermissionCatalogue c, [FromServices] IRightsEvaluator e, [FromServices] TimeProvider time) =>
        {
            var user = http.CurrentUser();
            var now = time.GetUtcNow();
            return ApiResults.Ok(new MyPermissionsDto(MyPermissions.Of(c, e, user.UserId, user.IsAdministrator, now)));
        }).RequireAuthentication().OperationRead().Produces<MyPermissionsDto>().WithName("Rights_MyPermissions").WithSummary("Permissions held somewhere, for UI gating");

        api.MapGet("/users/{id:guid}/grants", async (Guid id, HttpContext http, [FromServices] IGrantStore store, [FromServices] IPermissionEvaluator p) =>
            await AllowedAsync(http, id, p).ConfigureAwait(false)
                ? Versioned(store.GetGrants(UserId.From(id)))
                : HttpResults.Problem(CommonErrors.Forbidden(View)))
            .RequireAuthentication().Produces<UserGrantsDto>().WithName("Rights_GetGrants").WithSummary("Grants of a user (config.rights.view or self)");

        api.MapPut("/users/{id:guid}/grants", async (Guid id, GrantsDocument body, [FromServices] IGrantStore store, [FromServices] IPermissionCatalogue c,
            [FromServices] IUserGroupService groups, [FromServices] TimeProvider time, [FromServices] EscalationGuard guard, [FromServices] GrantCalendars calendars, [FromServices] RightsAudit audit, HttpContext http) =>
        {
            if (groups.Get(UserGroupId.From(id)).IsSuccess)
            {
                return HttpResults.Problem(Error.Create(ErrorKind.Unprocessable, "rights.grant.group_target"));
            }

            var user = UserId.From(id);
            var actor = http.CurrentUser().UserId;
            var before = store.GetGrants(user);
            var expected = http.ExpectedVersion() ?? -1;
            if (GrantsObjectType.VersionOf(before) is var version && version != expected)
            {
                return HttpResults.Problem(Conflict(expected, version));
            }

            var grants = RightsConfigApplier.Stamp(before, [.. body.Grants.Select(g => g.ToGrant(user))], actor, time.GetUtcNow());
            var errors = new GrantValidator(new Internal.Catalogue.PermissionCatalogueAccess(c)).Validate(grants);
            if (errors.Count > 0)
            {
                return HttpResults.Problem(errors[0]);
            }

            var allowed = guard.CanChange(actor, user, before, grants);
            if (!allowed.IsSuccess)
            {
                await audit.RefusedAsync(actor, user, allowed.Error, "api").ConfigureAwait(false);
                return HttpResults.Problem(allowed.Error);
            }

            if (!calendars.Use(grants, [], ErrorKind.Validation).TryGetValue(out var use, out var gone))
            {
                return HttpResults.Problem(gone);
            }

            using (use)
            {
                // Another node may have written since this one read (§11.1): then this one has read again, and the caller decides.
                if (!await store.TryReplaceAsync(user, grants, new Dictionary<UserId, IReadOnlyList<RightGrant>> { [user] = before }, http.RequestAborted).ConfigureAwait(false))
                {
                    return HttpResults.Problem(Conflict(expected, GrantsObjectType.VersionOf(store.GetGrants(user))));
                }
            }

            await audit.GrantsChangedAsync(actor, user, before, grants, "api").ConfigureAwait(false);
            return Versioned(grants);
        }).RequirePermission("config.rights.edit").ConfigurationEndpoint().Versioned().Produces<UserGrantsDto>().WithName("Rights_PutGrants").WithSummary("Full replacement of a user's grants");

        api.MapGet("/users/{id:guid}/effective", async (Guid id, string permission, Guid? device, HttpContext http, [FromServices] IRightsEvaluator e,
            [FromServices] IPermissionEvaluator p, [FromServices] TimeProvider time) =>
        {
            if (!await AllowedAsync(http, id, p).ConfigureAwait(false))
            {
                return HttpResults.Problem(CommonErrors.Forbidden(View));
            }

            if (!PermissionCode.Parse(permission).TryGetValue(out var code, out var error))
            {
                return HttpResults.Problem(error);
            }

            var now = time.GetUtcNow();
            AuthorizationTarget target = device is { } d ? new AuthorizationTarget.Device(DeviceId.From(d)) : new AuthorizationTarget.System();
            var decision = e.Authorize(UserId.From(id), code, target, now);
            var why = e.Explain(UserId.From(id), code, target, now).Select(x => new ExplanationDto(GrantDto.Of(x.Grant), x.Matched, x.Reason)).ToList();
            return ApiResults.Ok(new EffectiveRightDto(decision.Allowed, GrantDto.JsonConstraints(decision.EffectiveConstraints), decision.DenialCode, why));
        }).RequireAuthentication().Produces<EffectiveRightDto>().WithName("Rights_Effective").WithSummary("Decision and explanation for a user");

        var groupRoutes = api.MapGroup("/user-groups");
        groupRoutes.MapGet("/", ([FromServices] IUserGroupService g) => ApiResults.Page(g.List().Select(UserGroupDto.Of).ToList(), null)).RequirePermission("config.users.view").Produces<PageDto<UserGroupDto>>().WithName("UserGroups_List");
        groupRoutes.MapGet("/{id:guid}", (Guid id, [FromServices] IUserGroupService g) => HttpResults.From(g.Get(UserGroupId.From(id)), x => HttpResults.Versioned(UserGroupDto.Of(x), x.Version)))
            .RequirePermission("config.users.view").Produces<UserGroupDto>().WithName("UserGroups_Get");
        groupRoutes.MapPost("/", async (GroupBody body, HttpContext http, [FromServices] IUserGroupService g) =>
            HttpResults.From(await g.CreateAsync(new LocalizedName(body.Name ?? string.Empty, new Dictionary<string, string>()), body.Description, [.. (body.Members ?? []).Select(UserId.From)],
                [.. (body.Managers ?? []).Select(UserId.From)], http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false),
                x => HttpResults.CreatedVersioned("/api/v1/user-groups/" + x.Id.Value, UserGroupDto.Of(x), x.Version)))
            .RequireAuthentication().Produces<UserGroupDto>(StatusCodes.Status201Created).WithName("UserGroups_Create");
        groupRoutes.MapPatch("/{id:guid}", async (Guid id, GroupBody body, HttpContext http, [FromServices] IUserGroupService g) =>
            HttpResults.From(await g.UpdateAsync(UserGroupId.From(id),
                new UserGroupUpdate(body.Name is null ? null : new LocalizedName(body.Name, new Dictionary<string, string>()), body.Description,
                    body.Members?.Select(UserId.From).ToList(), body.Managers?.Select(UserId.From).ToList()),
                http.ExpectedVersion() ?? -1, http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false),
                x => HttpResults.Versioned(UserGroupDto.Of(x), x.Version)))
            .RequireAuthentication().Versioned().Produces<UserGroupDto>().WithName("UserGroups_Patch");
        groupRoutes.MapDelete("/{id:guid}", async (Guid id, HttpContext http, [FromServices] IUserGroupService g) =>
            HttpResults.From(await g.DeleteAsync(UserGroupId.From(id), http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false)))
            .RequireAuthentication().Produces(StatusCodes.Status204NoContent).WithName("UserGroups_Delete");
        groupRoutes.MapPost("/{id:guid}/bulk", async (Guid id, BulkBody body, HttpContext http, [FromServices] IUserGroupService g) =>
            HttpResults.From(await g.BulkAsync(UserGroupId.From(id), body.Action, body.ValidUntil, http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false),
                failed => ApiResults.Ok(new BulkResultDto([.. failed.Select(u => u.Value)]))))
            .RequireAuthentication().Produces<BulkResultDto>().WithName("UserGroups_Bulk");
        Internal.Api.RightsCopyEndpoints.Map(api);
        return endpoints;
    }

    private static async Task<bool> AllowedAsync(HttpContext http, Guid id, IPermissionEvaluator evaluator)
    {
        var user = http.CurrentUser();
        return user.UserId.Value == id || await evaluator.HasPermissionAsync(user, View, http.RequestAborted).ConfigureAwait(false);
    }

    private static IResult Versioned(IReadOnlyList<RightGrant> grants)
    {
        var version = GrantsObjectType.VersionOf(grants);
        return HttpResults.Versioned(new UserGrantsDto([.. grants.Select(GrantDto.Of)], version), version);
    }

    private static Error Conflict(long expected, long actual) =>
        CommonErrors.VersionConflict(expected.ToString(CultureInfo.InvariantCulture), actual.ToString(CultureInfo.InvariantCulture));

    private sealed record PermissionDto(string Code, string Family, string Module, string LabelKey, string DescriptionKey, string ScopeKind, IReadOnlyList<string> Constraints, bool Sensitive)
    {
        public static PermissionDto Of(PermissionDefinition d) => new(d.Code.Value, d.Family, d.Module, d.LabelKey, d.DescriptionKey, d.ScopeKind.ToString(),
            [.. d.AllowedConstraints.Select(c => c.ToString())], d.Sensitive);
    }

    private sealed record MyPermissionsDto(IReadOnlyList<string> Permissions);

    private sealed record UserGrantsDto(IReadOnlyList<GrantDto> Grants, long Version);

    private sealed record EffectiveRightDto(bool Allowed, ConstraintsDto Constraints, string? DenialCode, IReadOnlyList<ExplanationDto> Explanation);

    private sealed record ExplanationDto(GrantDto Grant, bool Matched, string Reason);

    /// <summary>The members of a group for whom a change was not possible.</summary>
    private sealed record BulkResultDto(IReadOnlyList<Guid> Failed);

    private sealed record UserGroupDto(Guid Id, string Name, string? Description, IReadOnlyList<Guid> Members, IReadOnlyList<Guid> Managers, long Version)
    {
        public static UserGroupDto Of(UserGroup g) => new(g.Id.Value, g.Name.Default, g.Description, [.. g.Members.Select(m => m.Value)], [.. g.Managers.Select(m => m.Value)], g.Version);
    }

    private sealed record GroupBody(string? Name, string? Description, List<Guid>? Members, List<Guid>? Managers);

    private sealed record BulkBody(GroupBulkAction Action, DateTimeOffset? ValidUntil);
}
