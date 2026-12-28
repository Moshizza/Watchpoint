using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Watchpoint.Api.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Rights.Contracts;
using Watchpoint.Rights.Contracts.RightsCopy;
using Watchpoint.Rights.Internal.Configuration;
using Watchpoint.Rights.Internal.Escalation;

namespace Watchpoint.Rights.Internal.Api;

/// <summary>The rights-copy and drift endpoints (spec RGT §12).</summary>
internal static class RightsCopyEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        var copy = api.MapGroup("/rights-copy");
        copy.MapPost("/preview", async (CopyRequestBody body, HttpContext http, [FromServices] IRightsCopyService s) =>
            HttpResults.From(await s.PreviewAsync(body.ToRequest(), http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false), p => ApiResults.Ok(RightsCopyPreviewDto.Of(p))))
            .RequirePermission("config.rights.edit").ConfigurationEndpoint().Produces<RightsCopyPreviewDto>().WithName("RightsCopy_Preview").WithSummary("Preview a rights copy (valid 15 minutes)");

        copy.MapPost("/apply", async (ApplyBody body, HttpContext http, [FromServices] IRightsCopyService s) =>
            HttpResults.From(await s.ApplyAsync(body.PreviewId, http.CurrentUser().UserId, body.Reason, http.RequestAborted).ConfigureAwait(false), Applied))
            .RequirePermission("config.rights.edit").ConfigurationEndpoint().Produces<OperationDto>().Produces<OperationDto>(StatusCodes.Status202Accepted).WithName("RightsCopy_Apply")
            .WithSummary("Apply a preview as one configuration version (202 with the draft when approval is required)");

        copy.MapGet("/operations", async (int? limit, string? cursor, Guid? user, Guid? actor, [FromServices] IRightsCopyService s, HttpContext http) =>
        {
            if (!PageRequest.Create(limit, cursor).TryGetValue(out var page, out var error))
            {
                return HttpResults.Problem(error);
            }

            var result = await s.HistoryAsync(new CopyHistoryQuery(user is { } u ? UserId.From(u) : null, actor is { } a ? UserId.From(a) : null), page, http.RequestAborted)
                .ConfigureAwait(false);
            return ApiResults.Page([.. result.Items.Select(OperationDto.Of)], result.NextCursor);
        }).RequirePermission("config.rights.view").Produces<PageDto<OperationDto>>().WithName("RightsCopy_History").WithSummary("Rights copy operations, newest first");

        copy.MapPost("/operations/{id:guid}/undo", async (Guid id, HttpContext http, [FromServices] IRightsCopyService s) =>
            HttpResults.From(await s.UndoAsync(id, http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false), Applied))
            .RequirePermission("config.rights.edit").ConfigurationEndpoint().Produces<OperationDto>().Produces<OperationDto>(StatusCodes.Status202Accepted).WithName("RightsCopy_Undo").WithSummary("Undo a rights copy");

        copy.MapPost("/operations/{id:guid}/reapply-preview", async (Guid id, HttpContext http, [FromServices] IRightsCopyService s) =>
            HttpResults.From(await s.PreviewReapplyAsync(id, http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false), p => ApiResults.Ok(RightsCopyPreviewDto.Of(p))))
            .RequirePermission("config.rights.edit").ConfigurationEndpoint().Produces<RightsCopyPreviewDto>().WithName("RightsCopy_ReapplyPreview").WithSummary("Preview a copy again with the source's current rights");

        copy.MapGet("/compare", async (Guid a, Guid b, HttpContext http, [FromServices] IRightsCopyService s) =>
            HttpResults.From(await s.CompareAsync(UserId.From(a), UserId.From(b), http.RequestAborted).ConfigureAwait(false), c => ApiResults.Ok(ComparisonDto.Of(c))))
            .RequirePermission("config.rights.view").Produces<ComparisonDto>().WithName("RightsCopy_Compare").WithSummary("Compare the rights of two users");

        api.MapGet("/users/drift", (string ids, [FromServices] IDriftService drift) =>
        {
            var users = new List<UserId>();
            foreach (var part in ids.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!Guid.TryParse(part, out var id))
                {
                    return HttpResults.Problem(CommonErrors.InvalidFormat("uuid"));
                }

                users.Add(UserId.From(id));
            }

            return ApiResults.Items(drift.GetMany(users).Select(d => DriftDto.Of(d.Key, d.Value)).OrderBy(d => d.User));
        }).RequirePermission("config.rights.view").Produces<ItemsDto<DriftDto>>().WithName("Rights_Drift").WithSummary("Drift of users copied from a template");

        api.MapGet("/users/beyond-giver", (string? kind, Guid? user, int? limit, string? cursor, [FromServices] BeyondGiver list) =>
        {
            if (KindOf(kind) is not { } wanted)
            {
                return HttpResults.Problem(CommonErrors.ValidationFailed([CommonErrors.NotAllowedAt("/query/kind", [.. Enum.GetValues<BeyondGiverKind>().Select(NameOf)])]));
            }

            return PageRequest.Create(limit, cursor).TryGetValue(out var page, out var error)
                ? HttpResults.From(list.List(wanted, user is { } u ? UserId.From(u) : null, page), r => ApiResults.Ok(BeyondGiverDto.Of(r)))
                : HttpResults.Problem(error);
        }).RequirePermission("config.rights.view").ConfigurationEndpoint().Produces<BeyondGiverDto>().WithName("Rights_BeyondGiver")
            .WithSummary("Grants beyond what their giver has now: kind=beyondGiver (default), giverGone or service");
    }

    private static BeyondGiverKind? KindOf(string? kind) =>
        kind is null ? BeyondGiverKind.BeyondGiver : Enum.GetValues<BeyondGiverKind>().Select(k => (BeyondGiverKind?)k).FirstOrDefault(k => NameOf(k!.Value) == kind);

    private static string NameOf(BeyondGiverKind kind) => JsonNamingPolicy.CamelCase.ConvertName(kind.ToString());

    private static IResult Applied(CopyOperation op) => op.AwaitingDraft is not null
        ? Results.Json(OperationDto.Of(op), ApiJson.Options, statusCode: StatusCodes.Status202Accepted)
        : ApiResults.Ok(OperationDto.Of(op));

    private sealed record CopyRequestBody(Guid Source, List<Guid>? TargetUsers, List<Guid>? TargetGroups, List<CopyWhat>? What, CopyMode Mode,
        List<ScopeMapping>? ScopeTranslation, bool? SkipAdministrators, bool? SkipDisabled, List<string>? KeepManualGrantsFor, string? Reason)
    {
        public CopyRequest ToRequest() => new(UserId.From(Source), [.. (TargetUsers ?? []).Select(UserId.From)], [.. (TargetGroups ?? []).Select(UserGroupId.From)],
            (What ?? [CopyWhat.Grants]).Aggregate(CopyWhat.None, (a, b) => a | b), Mode, ScopeTranslation ?? [],
            new CopyExclusions(SkipAdministrators ?? true, SkipDisabled ?? true, KeepManualGrantsFor?.Select(PermissionCode.FromTrusted).ToList()), Reason);
    }

    private sealed record ApplyBody(Guid PreviewId, string? Reason);

    private sealed record GrantDiffDto(string Kind, GrantDto? Before, GrantDto? After);

    private sealed record SkippedDto(GrantDto Grant, string ReasonCode);

    private sealed record TargetDto(Guid User, string DisplayName, string Status, string? SkipReason, IReadOnlyList<GrantDiffDto> Grants, IReadOnlyList<FieldDiff> Fields,
        IReadOnlyList<SkippedDto> SkippedGrants)
    {
        public static TargetDto Of(TargetPreview t) => new(t.User.Value, t.DisplayName, t.Status.ToString(), t.SkipReason,
            [.. t.Grants.Select(g => new GrantDiffDto(g.Kind.ToString(), g.Before is null ? null : GrantDto.Of(g.Before), g.After is null ? null : GrantDto.Of(g.After)))],
            t.Fields, [.. t.SkippedGrants.Select(s => new SkippedDto(GrantDto.Of(s.Grant), s.ReasonCode))]);
    }

    private sealed record WarningDto(string Code, IReadOnlyDictionary<string, object?> Args);

    private sealed record RightsCopyPreviewDto(Guid PreviewId, IReadOnlyList<TargetDto> Targets, int TotalAdded, int TotalRemoved, int TotalChanged, IReadOnlyList<WarningDto> Warnings)
    {
        public static RightsCopyPreviewDto Of(CopyPreview p) => new(p.PreviewId, [.. p.Targets.Select(TargetDto.Of)], p.TotalAdded, p.TotalRemoved, p.TotalChanged,
            [.. p.Warnings.Select(w => new WarningDto(w.Code, w.Args))]);
    }

    private sealed record OperationDto(Guid Id, Guid Source, Guid Actor, DateTimeOffset At, long ConfigVersion, string Mode, string? Reason, IReadOnlyList<TargetDto> Applied,
        Guid? UndoneBy, Guid? UndoOf, Guid? AwaitingDraft, IReadOnlyList<FieldWriteFailure> FieldFailures)
    {
        public static OperationDto Of(CopyOperation o) => new(o.Id, o.Request.Source.Value, o.Actor.Value, o.At, o.ConfigVersion, o.Request.Mode.ToString(), o.Request.Reason,
            [.. o.Applied.Select(TargetDto.Of)], o.UndoneBy, o.UndoOf, o.AwaitingDraft?.Value, o.FieldFailures ?? []);
    }

    private sealed record PermissionComparisonDto(string Permission, string Kind, IReadOnlyList<GrantDto> A, IReadOnlyList<GrantDto> B);

    private sealed record FamilyDto(string Family, IReadOnlyList<PermissionComparisonDto> Permissions);

    private sealed record ComparisonDto(Guid A, Guid B, IReadOnlyList<FamilyDto> Families, IReadOnlyList<FieldDiff> Fields)
    {
        public static ComparisonDto Of(UserComparison c) => new(c.A.Value, c.B.Value,
            [.. c.Families.Select(f => new FamilyDto(f.Family, [.. f.Permissions.Select(p => new PermissionComparisonDto(p.Permission.Value, p.Kind.ToString(),
                [.. p.A.Select(GrantDto.Of)], [.. p.B.Select(GrantDto.Of)]))]))],
            c.Fields);
    }

    private sealed record DriftDto(Guid User, string Status, Guid? Template, Guid? LastOperation, int ManualAdditions, int MissingFromTemplate, int ChangedFromTemplate)
    {
        public static DriftDto Of(UserId user, DriftInfo d) => new(user.Value, d.Status.ToString(), d.Template?.Value, d.LastOperation, d.ManualAdditions,
            d.MissingFromTemplate, d.ChangedFromTemplate);
    }

    private sealed record BeyondGiverItemDto(Guid User, Guid? Giver, string? Reason, GrantDto Grant);

    private sealed record BeyondGiverDto(IReadOnlyList<BeyondGiverItemDto> Items, string? NextCursor, IReadOnlyDictionary<string, int> Totals)
    {
        public static BeyondGiverDto Of(BeyondGiverResult r) => new(
            [.. r.Page.Items.Select(e => new BeyondGiverItemDto(e.Grant.User.Value, e.Grant.CreatedBy == default ? null : e.Grant.CreatedBy.Value, e.Reason, GrantDto.Of(e.Grant)))],
            r.Page.NextCursor, r.Totals.ToDictionary(t => NameOf(t.Key), t => t.Value));
    }
}
