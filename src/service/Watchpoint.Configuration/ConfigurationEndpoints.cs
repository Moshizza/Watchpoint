using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Watchpoint.Api.Contracts;
using Watchpoint.Configuration.Adapters;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Configuration.Internal.Api;
using Watchpoint.Configuration.Internal.Versions;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;

namespace Watchpoint.Configuration;

/// <summary>
/// The configuration REST API (spec CFG §6.1, §7, §8, §9, §10; T3.02d): drafts, publish and approval, versions and rollback,
/// soft locks, import and export. Every endpoint is a <c>ConfigurationEndpoint()</c> (desktop client only, API §5.3) open to any
/// authenticated user: the services check the permission of each object type (and scope), so the answer is a <c>403</c>
/// <c>common.forbidden</c> naming the missing permission.
/// </summary>
public static class ConfigurationEndpoints
{
    private const string DraftKind = "config.validate";

    /// <summary>Maps the configuration endpoints under <c>/api/v1</c>.</summary>
    /// <param name="endpoints">The route builder.</param>
    /// <returns><paramref name="endpoints"/>.</returns>
    public static IEndpointRouteBuilder MapConfigurationEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var api = endpoints.MapGroup("/api/v1").WithTags("Configuration");
        MapDrafts(api.MapGroup("/drafts"));
        MapVersions(api.MapGroup("/config/versions"));
        MapLocks(api.MapGroup("/config/locks"));
        MapImportExport(api.MapGroup("/config"));
        return endpoints;
    }

    private static void MapDrafts(RouteGroupBuilder drafts)
    {
        drafts.MapGet("/", async (bool? mine, HttpContext http, [FromServices] IDraftService s) =>
        {
            var list = await s.ListAsync(http.CurrentUser().UserId, mine ?? false, http.RequestAborted).ConfigureAwait(false);
            return ApiResults.Items(list.OrderByDescending(d => d.UpdatedAt).Select(DraftSummaryDto.Of));
        }).Produces<ItemsDto<DraftSummaryDto>>().Config("Drafts_List", "Drafts the caller owns (mine=true), or also collaborates on or may approve");

        drafts.MapPost("/", async (CreateDraftBody body, HttpContext http, [FromServices] IDraftService s) =>
        {
            if (!NameOf(body.Name, "/name").TryGetValue(out var name, out var invalid))
            {
                return HttpResults.Problem(invalid);
            }

            var result = await s.CreateAsync(name, http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false);
            return HttpResults.From(result, d => HttpResults.CreatedVersioned("/api/v1/drafts/" + d.Id.Value.ToString("D"), DraftDto.Of(d), d.Version));
        }).Produces<DraftDto>(StatusCodes.Status201Created).Config("Drafts_Create", "Create an open draft");

        drafts.MapGet("/{id:guid}", async (Guid id, HttpContext http, [FromServices] IDraftService s) =>
            (await s.ReadAsync(DraftId.From(id), http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false)).TryGetValue(out var reading, out var error)
                ? HttpResults.Versioned(DraftDto.Of(await VisibleAsync(http, reading.Draft).ConfigureAwait(false), reading.HiddenEntries), reading.Draft.Version)
                : HttpResults.Problem(error))
            .Produces<DraftDto>().Config("Drafts_Get", "A draft with its entries (summary) and problems; ETag = draft version");

        drafts.MapDelete("/{id:guid}", async (Guid id, HttpContext http, [FromServices] IDraftService s) =>
            HttpResults.From(await s.DiscardAsync(DraftId.From(id), http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false), Results.NoContent))
            .Produces(StatusCodes.Status204NoContent).Config("Drafts_Discard", "Discard a draft (owner)");

        drafts.MapPut("/{id:guid}/entries", async (Guid id, EntryBody body, HttpContext http, [FromServices] IDraftService s) =>
        {
            if (!EntryOf(body).TryGetValue(out var request, out var invalid))
            {
                return HttpResults.Problem(invalid);
            }

            var result = await s.SetEntryAsync(DraftId.From(id), http.CurrentUser().UserId, http.ExpectedVersion()!.Value, request, http.RequestAborted).ConfigureAwait(false);
            if (!result.TryGetValue(out var set, out var refused))
            {
                return HttpResults.Problem(refused);
            }

            var problems = await VisibleAsync(http, set.Problems).ConfigureAwait(false);
            return HttpResults.Versioned(
                new EntryResultDto(DraftDto.Of(await VisibleAsync(http, set.Draft).ConfigureAwait(false)), set.Entry is { } e ? DraftEntryDto.Of(e) : null, [.. problems.Select(ProblemDto.Of)]), set.Draft.Version);
        }).Produces<EntryResultDto>().Config("Drafts_SetEntry", "Add or replace the entry of an object (If-Match: draft version)").Versioned();

        drafts.MapPost("/{id:guid}/discovered", async (Guid id, AddDiscoveredBody body, HttpContext http, [FromServices] DiscoveredToDraft s) =>
        {
            var overrides = body.Overrides?.ToDictionary(o => o.Key, o => new Registry.Contracts.ImportOverrides(o.Value.Name,
                o.Value.LocationId is { } l ? LocationId.From(l) : null, o.Value.Tags?.Select(TagId.From).ToList()), StringComparer.Ordinal);
            var request = new Registry.Contracts.ImportRequest(body.NativeIds ?? [], overrides, body.DefaultLocation is { } d ? LocationId.From(d) : null);
            var result = await s.AddAsync(DraftId.From(id), http.CurrentUser().UserId, http.ExpectedVersion()!.Value, ConnectionId.From(body.ConnectionId), request, http.RequestAborted)
                .ConfigureAwait(false);
            return result.TryGetValue(out var added, out var refused)
                ? HttpResults.Versioned(new DiscoveredAddedDto(DraftDto.Of(await VisibleAsync(http, added.Draft).ConfigureAwait(false)), added.Added,
                    [.. added.Refused.Select(r => new DiscoveredRefusalDto(r.NativeId, r.Reason.Code.Value, r.Reason.Args))]), added.Draft.Version)
                : HttpResults.Problem(refused);
        }).Produces<DiscoveredAddedDto>().Config("Drafts_AddDiscovered", "Import discovered devices with the draft: one entry per device, up to 500 (If-Match: draft version)").Versioned();

        drafts.MapGet("/{id:guid}/entries/{entryId:guid}", async (Guid id, Guid entryId, HttpContext http, [FromServices] IDraftService s) =>
        {
            var result = await s.ReadAsync(DraftId.From(id), http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false);
            if (!result.TryGetValue(out var reading, out var error))
            {
                return HttpResults.Problem(error);
            }

            var draft = reading.Draft;

            return draft.Entries.FirstOrDefault(e => e.EntryId == entryId) is { } entry
                ? HttpResults.Versioned(DraftEntryDto.Of(entry), draft.Version)
                : HttpResults.Problem(Error.Create(ErrorKind.NotFound, ConfigurationErrors.EntryInvalid, ("reason", "not_found"), ("entryId", entryId)));
        }).Produces<DraftEntryDto>().Config("Drafts_GetEntry", "An entry with its document");

        drafts.MapDelete("/{id:guid}/entries/{entryId:guid}", async (Guid id, Guid entryId, HttpContext http, [FromServices] IDraftService s) =>
            await DraftResultAsync(http, await s.RemoveEntryAsync(DraftId.From(id), http.CurrentUser().UserId, http.ExpectedVersion()!.Value, entryId, http.RequestAborted)
                .ConfigureAwait(false)).ConfigureAwait(false))
            .Produces<DraftDto>().Config("Drafts_RemoveEntry", "Revert one object (If-Match: draft version)").Versioned();

        drafts.MapPost("/{id:guid}/entries/{entryId:guid}/rebase", async (Guid id, Guid entryId, RebaseBody? body, HttpContext http, [FromServices] IDraftPublisher p,
            [FromServices] IConfigObjectTypeRegistry types, [FromServices] IConfigObjectNames names) =>
        {
            if (http.ExpectedVersion() is not { } expected)
            {
                return HttpResults.Problem(ApiErrors.VersionRequired());
            }

            var result = await p.RebaseEntryAsync(DraftId.From(id), http.CurrentUser().UserId, expected, entryId, body?.Resolved, http.RequestAborted).ConfigureAwait(false);
            if (!result.TryGetValue(out var r, out var refused))
            {
                return HttpResults.Problem(refused);
            }

            var states = r.Draft.Entries.FirstOrDefault(e => e.EntryId == entryId) is { } entry
                ? new[] { r.Mine, r.Live, r.Base }.Select(content => (entry.Ref, content)) : [];
            return HttpResults.Versioned(
                new RebaseDto(r.Merged, r.Conflicts, r.LiveVersion, DraftDto.Of(await VisibleAsync(http, r.Draft).ConfigureAwait(false)), r.Base, r.Live, r.Mine,
                    await ShownNames.OfAsync(http, types, names, states).ConfigureAwait(false)),
                r.Draft.Version);
        }).Produces<RebaseDto>().Config("Drafts_Rebase", "Three-way merge an entry with live; with resolved, take the resolution (If-Match: draft version)").Versioned();

        drafts.MapGet("/{id:guid}/objects/{type}/{objectId:guid}", async (Guid id, string type, Guid objectId, HttpContext http, [FromServices] IDraftService s) =>
            HttpResults.From(await s.GetObjectAsync(DraftId.From(id), http.CurrentUser().UserId, new ConfigObjectRef(type, objectId), http.RequestAborted).ConfigureAwait(false),
                o => ApiResults.Ok(new DraftObjectDto(o.Source, o.Document is { } d ? new ConfigDocumentDto(RefDto.Of(d.Ref), d.Version, d.Content) : null, o.LiveVersion))))
            .Produces<DraftObjectDto>().Config("Drafts_GetObject", "An object as the draft would leave it (draft content or live)");

        drafts.MapGet("/{id:guid}/diff", async (Guid id, HttpContext http, [FromServices] IDraftService s, [FromServices] IConfigObjectTypeRegistry types,
            [FromServices] IConfigObjectNames objectNames) =>
        {
            var result = await s.ReadAsync(DraftId.From(id), http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false);
            if (!result.TryGetValue(out var reading, out var error))
            {
                return HttpResults.Problem(error);
            }

            var draft = reading.Draft;

            var items = new List<DraftDiffEntryDto>(draft.Entries.Count);
            var documents = new List<(ConfigObjectRef Ref, JsonElement? Content)>(draft.Entries.Count * 2);
            foreach (var entry in draft.Entries.OrderBy(e => e.Ref.Type, StringComparer.Ordinal).ThenBy(e => e.Ref.Id))
            {
                var live = types.Find(entry.Ref.Type) is { } t ? await t.LoadAsync(entry.Ref.Id, http.RequestAborted).ConfigureAwait(false) : null;
                documents.Add((entry.Ref, entry.Content));
                documents.Add((entry.Ref, live?.Content));
                var changes = JsonDiff.Diff(live?.Content, entry.Operation == EntryOperation.Delete ? null : entry.Content);
                items.Add(new DraftDiffEntryDto(entry.EntryId, RefDto.Of(entry.Ref), entry.Operation, entry.BaseVersion, live?.Version,
                    entry.BaseVersion is { } b && live is { } l && l.Version != b, [.. changes.Select(DiffChangeDto.Of)]));
            }

            var names = await ShownNames.OfAsync(http, types, objectNames, documents).ConfigureAwait(false);
            return HttpResults.Versioned(new DraftDiffDto(items, reading.HiddenEntries, names), draft.Version);
        }).Produces<DraftDiffDto>().Config("Drafts_Diff", "Per-entry diff against live (CFG §7.4), with the names of the objects by id (CFG §7.5)");

        drafts.MapPost("/{id:guid}/validate", async (Guid id, HttpContext http, [FromServices] IDraftService s, [FromServices] ConfigurationSettings settings,
            [FromServices] IJobRegistry jobs) =>
        {
            var actor = http.CurrentUser().UserId;
            var found = await s.GetAsync(DraftId.From(id), actor, http.RequestAborted).ConfigureAwait(false);
            if (!found.TryGetValue(out var draft, out var error))
            {
                return HttpResults.Problem(error);
            }

            if (draft.Entries.Count <= settings.ValidationChunkSize)
            {
                return await DraftResultAsync(http, await s.ValidateAsync(draft.Id, actor, http.RequestAborted).ConfigureAwait(false)).ConfigureAwait(false);
            }

            // Large drafts validate in the background; the job reports the progress and ends with the draft summary.
            return ApiResults.Accepted(jobs.Start(DraftKind, actor, async (progress, ct) =>
            {
                var job = s.StartValidation(draft.Id, actor, ct);
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
                var completion = job.Completion;
                while (await Task.WhenAny(completion, timer.WaitForNextTickAsync(ct).AsTask()).ConfigureAwait(false) != completion)
                {
                    progress.Report(job.Total == 0 ? 0 : job.Done * 100 / job.Total);
                }

                var done = await completion.ConfigureAwait(false);
                return done.TryGetValue(out var validated, out var failed)
                    ? Result.Success<JsonElement?>(JsonSerializer.SerializeToElement(DraftSummaryDto.Of(validated), ApiJson.Options))
                    : Result.Failure<JsonElement?>(failed);
            }));
        }).Produces<DraftDto>().AnswersJob().Config("Drafts_Validate", "Validate the whole draft (202 with a job for drafts over ValidationChunkSize entries)");

        drafts.MapPost("/{id:guid}/collaborators", async (Guid id, CollaboratorBody body, HttpContext http, [FromServices] IDraftService s) =>
        {
            if (http.ExpectedVersion() is not { } expected)
            {
                return HttpResults.Problem(ApiErrors.VersionRequired());
            }

            return await DraftResultAsync(http, await s.AddCollaboratorAsync(DraftId.From(id), http.CurrentUser().UserId, expected, UserId.From(body.User), http.RequestAborted)
                .ConfigureAwait(false)).ConfigureAwait(false);
        }).Produces<DraftDto>().Config("Drafts_AddCollaborator", "Add a collaborator (owner; If-Match: draft version)").Versioned();

        drafts.MapPost("/{id:guid}/publish", async (Guid id, PublishBody? body, HttpContext http, [FromServices] IDraftPublisher p, [FromServices] ConfigurationSettings settings) =>
        {
            if (http.ExpectedVersion() is not { } expected)
            {
                return HttpResults.Problem(ApiErrors.VersionRequired());
            }

            if (settings.PublishCommentRequired && string.IsNullOrWhiteSpace(body?.Comment))
            {
                return HttpResults.Problem(CommonErrors.ValidationFailed([FieldError.Create("/comment", CommonErrorCodes.ValueRequired)]));
            }

            var result = await p.PublishDraftAsync(DraftId.From(id), http.CurrentUser().UserId, expected, body?.Comment, body?.PublishAt,
                body?.StepUpToken is { Length: > 0 } token ? new PublishProof(token, http.CurrentUser().SessionId) : null, http.RequestAborted).ConfigureAwait(false);
            return await OutcomeAsync(http, id, result).ConfigureAwait(false);
        }).Produces<PublishOutcomeDto>().Produces<PublishOutcomeDto>(StatusCodes.Status202Accepted).Config("Drafts_Publish", "Publish now, schedule (publishAt) or request approval, by settings (If-Match: draft version)").Versioned();

        drafts.MapPost("/{id:guid}/approve", async (Guid id, HttpContext http, [FromServices] IDraftPublisher p) =>
            await OutcomeAsync(http, id, await p.ApproveAsync(DraftId.From(id), http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false)).ConfigureAwait(false))
            .Produces<PublishOutcomeDto>().Produces<PublishOutcomeDto>(StatusCodes.Status202Accepted).Config("Drafts_Approve", "Approve a draft awaiting approval (not by its requester)");

        drafts.MapPost("/{id:guid}/reject", async (Guid id, ReasonBody body, HttpContext http, [FromServices] IDraftPublisher p) =>
        {
            if (string.IsNullOrWhiteSpace(body.Reason))
            {
                return HttpResults.Problem(CommonErrors.ValidationFailed([FieldError.Create("/reason", CommonErrorCodes.ValueRequired)]));
            }

            return HttpResults.From(await p.RejectAsync(DraftId.From(id), http.CurrentUser().UserId, body.Reason, http.RequestAborted).ConfigureAwait(false), Results.NoContent);
        }).Produces(StatusCodes.Status204NoContent).Config("Drafts_Reject", "Reject a draft awaiting approval (it is open again with the reason)");
    }

    private static void MapVersions(RouteGroupBuilder versions)
    {
        versions.MapGet("/", async (string? type, Guid? objectId, DateTimeOffset? from, DateTimeOffset? to, HttpContext http, [FromServices] IVersionService s,
            [FromServices] IConfigObjectTypeRegistry types, [FromServices] IConfigurationAuthorizer authorizer, [FromServices] IUserNames names) =>
        {
            var actor = http.CurrentUser().UserId;
            if (!await ViewsAnyAsync(actor, types, authorizer, http.RequestAborted).ConfigureAwait(false))
            {
                return HttpResults.Problem(NoViewPermission);
            }

            if (!http.Paging().TryGetValue(out var paging, out var invalid))
            {
                return HttpResults.Problem(invalid);
            }

            var page = await s.ListAsync(new VersionQuery(type, objectId, from, to), paging.Page, http.RequestAborted).ConfigureAwait(false);
            return ApiResults.Page([.. page.Items.Select(v => VersionDto.Of(v, names))], page.NextCursor);
        }).Produces<PageDto<VersionDto>>().Config("Versions_List", "Configuration versions, newest first").WithPaging();

        versions.MapGet("/{version:long}", async (long version, HttpContext http, [FromServices] IVersionService s, [FromServices] IConfigObjectTypeRegistry types,
            [FromServices] IConfigurationAuthorizer authorizer, [FromServices] IConfigObjectNames objectNames, [FromServices] IUserNames names) =>
        {
            var actor = http.CurrentUser().UserId;
            var result = await s.GetAsync(version, http.RequestAborted).ConfigureAwait(false);
            if (!result.TryGetValue(out var detail, out var error))
            {
                return HttpResults.Problem(error);
            }

            // Only the entries of the objects the caller may view.
            var visible = new HashSet<ConfigObjectRef>();
            foreach (var reference in detail.Entries.Select(e => e.Ref).Concat(detail.Diff.Select(e => e.Ref)).Distinct())
            {
                if (types.Find(reference.Type) is { } t
                    && await authorizer.IsAllowedAsync(actor, t.PermissionFor(ConfigAccess.View), reference, http.RequestAborted).ConfigureAwait(false))
                {
                    visible.Add(reference);
                }
            }

            if (visible.Count == 0 && detail.Entries.Count > 0)
            {
                return HttpResults.Problem(NoViewPermission);
            }

            var documents = detail.Entries.Where(e => visible.Contains(e.Ref)).SelectMany(e => new[] { (e.Ref, e.After), (e.Ref, e.Before) });
            return ApiResults.Ok(new VersionDetailDto(VersionDto.Of(detail.Version, names), [.. detail.Entries.Where(e => visible.Contains(e.Ref)).Select(AppliedEntryDto.Of)],
                [.. detail.Diff.Where(e => visible.Contains(e.Ref)).Select(DiffEntryDto.Of)],
                await ShownNames.OfAsync(http, types, objectNames, documents).ConfigureAwait(false)));
        }).Produces<VersionDetailDto>().Config("Versions_Get", "A version with its entries and diff (entries of the objects the caller may view)");

        versions.MapPost("/{version:long}/rollback", async (long version, RollbackBody? body, HttpContext http, [FromServices] IVersionService s, [FromServices] IDraftService drafts) =>
        {
            var actor = http.CurrentUser().UserId;
            var created = await s.CreateRollbackDraftAsync(version, actor, body?.Restore ?? false, http.RequestAborted).ConfigureAwait(false);
            if (!created.TryGetValue(out var id, out var error))
            {
                return HttpResults.Problem(error);
            }

            return (await drafts.GetAsync(id, actor, http.RequestAborted).ConfigureAwait(false)).TryGetValue(out var d, out var missing)
                ? HttpResults.CreatedVersioned("/api/v1/drafts/" + d.Id.Value.ToString("D"), DraftDto.Of(await VisibleAsync(http, d).ConfigureAwait(false)), d.Version)
                : HttpResults.Problem(missing);
        }).Produces<DraftDto>(StatusCodes.Status201Created).Config("Versions_Rollback", "Create a draft undoing a version (restore=true: undoing every version after it)");

        versions.MapGet("/{version:long}/objects/{type}/{objectId:guid}", async (long version, string type, Guid objectId, HttpContext http, [FromServices] IVersionService s,
            [FromServices] IConfigObjectTypeRegistry types, [FromServices] IConfigurationAuthorizer authorizer) =>
        {
            var reference = new ConfigObjectRef(type, objectId);
            if (types.Find(type) is not { } t)
            {
                return HttpResults.Problem(Error.Create(ErrorKind.Validation, ConfigurationErrors.EntryInvalid, ("reason", "unknown_type"), ("type", type)));
            }

            var permission = t.PermissionFor(ConfigAccess.View);
            if (!await authorizer.IsAllowedAsync(http.CurrentUser().UserId, permission, reference, http.RequestAborted).ConfigureAwait(false))
            {
                return HttpResults.Problem(CommonErrors.Forbidden(permission));
            }

            return HttpResults.From(await s.GetObjectAtVersionAsync(reference, version, http.RequestAborted).ConfigureAwait(false), ApiResults.Ok);
        }).Produces<JsonElement>().Config("Versions_GetObject", "An object's document as it was right after a version");
    }

    private static void MapLocks(RouteGroupBuilder locks)
    {
        locks.MapGet("/{type}/{objectId:guid}", async (string type, Guid objectId, [FromServices] ILockService s, [FromServices] IUserNames names, HttpContext http) =>
            await s.GetAsync(new ConfigObjectRef(type, objectId), http.RequestAborted).ConfigureAwait(false) is { } held
                ? ApiResults.Ok(LockDto.Of(held, names))
                : Results.NoContent())
            .Produces<LockDto>().Produces(StatusCodes.Status204NoContent).Config("Locks_Get", "The soft lock of an object (204 when none)");

        locks.MapPost("/{type}/{objectId:guid}", async (string type, Guid objectId, [FromServices] ILockService s, [FromServices] IUserNames names, HttpContext http) =>
            HttpResults.From(await s.AcquireAsync(new ConfigObjectRef(type, objectId), http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false), l => ApiResults.Ok(LockDto.Of(l, names))))
            .Produces<LockDto>().Config("Locks_Acquire", "Acquire the soft lock of an object; the holder gets it again under a new id");

        locks.MapPost("/{lockId:guid}/renew", async (Guid lockId, [FromServices] ILockService s, [FromServices] IUserNames names, HttpContext http) =>
        {
            if (!await HoldsAsync(s, lockId, http).ConfigureAwait(false))
            {
                return HttpResults.Problem(Error.Create(ErrorKind.NotFound, ConfigurationErrors.LockNotFound, ("lockId", lockId)));
            }

            return HttpResults.From(await s.RenewAsync(lockId, http.RequestAborted).ConfigureAwait(false), l => ApiResults.Ok(LockDto.Of(l, names)));
        }).Produces<LockDto>().Config("Locks_Renew", "Renew a soft lock (holder)");

        locks.MapDelete("/{lockId:guid}", async (Guid lockId, [FromServices] ILockService s, HttpContext http) =>
        {
            return await HoldsAsync(s, lockId, http).ConfigureAwait(false) && await s.ReleaseAsync(lockId, http.RequestAborted).ConfigureAwait(false)
                ? Results.NoContent()
                : HttpResults.Problem(Error.Create(ErrorKind.NotFound, ConfigurationErrors.LockNotFound, ("lockId", lockId)));
        }).Produces(StatusCodes.Status204NoContent).Config("Locks_Release", "Release a soft lock (holder; config.lock.not_found when it is gone or was taken again)");

        locks.MapPost("/{type}/{objectId:guid}/break", async (string type, Guid objectId, ReasonBody body, [FromServices] ILockService s, HttpContext http) =>
            HttpResults.From(await s.BreakAsync(new ConfigObjectRef(type, objectId), http.CurrentUser().UserId, body.Reason ?? string.Empty, http.RequestAborted).ConfigureAwait(false),
                Results.NoContent))
            .Produces(StatusCodes.Status204NoContent).Config("Locks_Break", "Break another user's soft lock (config.locks.break, reason required)");
    }

    private static void MapImportExport(RouteGroupBuilder config)
    {
        config.MapGet("/settings", ([FromServices] ConfigurationSettings settings) =>
            ApiResults.Ok(new ConfigSettingsDto(settings.PublishCommentRequired, settings.ApprovalRequiredFor)))
            .Produces<ConfigSettingsDto>().Config("Config_Settings", "Publish settings the configuration UI shows: comment required, types needing approval");

        config.MapPost("/export", async (ExportBody? body, [FromServices] IImportExportService s, HttpContext http) =>
        {
            var request = new ExportRequest(body?.Types, body?.Objects?.Select(o => o.ToRef()).ToList(), body?.UnderLocation, body?.IncludeDependencies ?? true);
            var result = await s.ExportAsync(request, http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false);
            return HttpResults.From(result, b => b.Files.Count == 0
                ? Results.File(ConfigBundleJson.Write(b), "application/json", "watchpoint-config.json")
                : Results.Stream(target => s.WritePackageAsync(b, target, http.RequestAborted), "application/zip", "watchpoint-config.zip"));
        }).Config("Config_Export", "Export a configuration bundle (selection, or everything under a location with dependencies): JSON, or a ZIP when the documents use files").Heavy();

        config.MapPost("/import", async (ImportBody body, [FromServices] IImportExportService s, HttpContext http) =>
        {
            LocalizedName? draftName = null;
            if (body.DraftName is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } nameJson)
            {
                if (!NameOf(nameJson, "/draftName").TryGetValue(out var parsed, out var badName))
                {
                    return HttpResults.Problem(badName);
                }

                draftName = parsed;
            }

            var request = new ImportRequest(body.Mode ?? ImportMode.SameSite, body.DryRun ?? false, body.Mapping, draftName);
            var user = http.CurrentUser();
            if (body.File is { } file)
            {
                return HttpResults.From(await s.ImportPackageAsync(FileId.From(file), request, user, http.RequestAborted).ConfigureAwait(false), r => ApiResults.Ok(ImportReportDto.Of(r)));
            }

            return ConfigBundleJson.Parse(body.Bundle ?? default).TryGetValue(out var bundle, out var invalid)
                ? HttpResults.From(await s.ImportAsync(bundle, request, user.UserId, http.RequestAborted).ConfigureAwait(false), r => ApiResults.Ok(ImportReportDto.Of(r)))
                : HttpResults.Problem(invalid);
        }).Produces<ImportReportDto>().Config("Config_Import", "Import a bundle (JSON, or an uploaded ZIP of the category config.import) into a new draft, or report what it would do (dryRun)").Heavy();

        config.MapGet("/tables/{type}", async (string type, string? format, string? culture, [FromServices] IImportExportService s, HttpContext http) =>
        {
            if (!FormatOf(format).TryGetValue(out var tableFormat, out var invalid))
            {
                return HttpResults.Problem(invalid);
            }

            var user = http.CurrentUser();
            var result = await s.ExportTableAsync(type, tableFormat, culture ?? user.Language, user.UserId, http.RequestAborted).ConfigureAwait(false);
            return HttpResults.From(result, bytes => tableFormat == TableFormat.Csv
                ? Results.File(bytes, "text/csv; charset=utf-8", type + ".csv")
                : Results.File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", type + ".xlsx"));
        }).Config("Config_ExportTable", "Export the objects of a tabular type as CSV or XLSX").Heavy();

        config.MapPost("/tables/{type}", async (string type, string? format, bool? dryRun, [FromServices] IImportExportService s, HttpContext http) =>
        {
            if (!FormatOf(format).TryGetValue(out var tableFormat, out var invalid))
            {
                return HttpResults.Problem(invalid);
            }

            using var buffer = new MemoryStream();
            await http.Request.Body.CopyToAsync(buffer, http.RequestAborted).ConfigureAwait(false);
            var result = await s.ImportTableAsync(type, tableFormat, buffer.ToArray(), dryRun ?? false, http.CurrentUser().UserId, http.RequestAborted).ConfigureAwait(false);
            return HttpResults.From(result, r => ApiResults.Ok(TableImportDto.Of(r)));
        }).Produces<TableImportDto>().Config("Config_ImportTable", "Import a CSV or XLSX table (request body) into a new draft, or check it (dryRun)").Heavy();
    }

    /// <summary><c>common.forbidden</c> without a permission: the caller may view none of the object types involved.</summary>
    private static Error NoViewPermission => Error.Create(ErrorKind.Forbidden, CommonErrorCodes.Forbidden.Value);

    private static RouteHandlerBuilder Config(this RouteHandlerBuilder builder, string name, string summary) =>
        builder.RequireAuthentication().ConfigurationEndpoint().WithName(name).WithSummary(summary);

    private static async Task<IResult> DraftResultAsync(HttpContext http, Result<Draft> result) => result.TryGetValue(out var draft, out var error)
        ? HttpResults.Versioned(DraftDto.Of(await VisibleAsync(http, draft).ConfigureAwait(false)), draft.Version)
        : HttpResults.Problem(error);

    /// <summary>
    /// The outcome of a publish or an approval. One that others' use of an object stops is a <c>409</c> with the member <c>problems</c>: those
    /// problems of the draft, with the objects the caller may see (CFG §7.1).
    /// </summary>
    private static async Task<IResult> OutcomeAsync(HttpContext http, Guid draftId, Result<PublishOutcome> result)
    {
        if (result.TryGetValue(out var outcome, out var error))
        {
            return outcome.Status == DraftStatus.Published
                ? ApiResults.Ok(new PublishOutcomeDto(outcome.Status, outcome.Version))
                : Results.Json(new PublishOutcomeDto(outcome.Status, outcome.Version), ApiJson.Options, statusCode: StatusCodes.Status202Accepted);
        }

        // From the repository: an approver is not one of the draft's editors.
        if (error.Kind == ErrorKind.Conflict
            && await http.RequestServices.GetRequiredService<IDraftRepository>().GetAsync(DraftId.From(draftId), http.RequestAborted).ConfigureAwait(false) is { } draft
            && draft.Problems.Where(p => p.Code == error.Code.Value && ObjectsInUse.Is(p)).ToList() is { Count: > 0 } inUse)
        {
            var visible = await VisibleAsync(http, inUse).ConfigureAwait(false);
            return HttpResults.Problem(error, "problems", visible.Select(ProblemDto.Of).ToList());
        }

        return HttpResults.Problem(error);
    }

    private static async Task<Draft> VisibleAsync(HttpContext http, Draft draft) => draft with { Problems = await VisibleAsync(http, draft.Problems).ConfigureAwait(false) };

    private static Task<IReadOnlyList<Problem>> VisibleAsync(HttpContext http, IReadOnlyList<Problem> problems) =>
        VisibleProblems.ForAsync(problems, http.CurrentUser().UserId, http.RequestServices.GetRequiredService<IConfigurationAuthorizer>(), http.RequestAborted);

    private static async Task<bool> HoldsAsync(ILockService locks, Guid lockId, HttpContext http)
    {
        var held = await locks.FindAsync(lockId, http.RequestAborted).ConfigureAwait(false);
        return held is not null && held.User == http.CurrentUser().UserId;
    }

    private static async Task<bool> ViewsAnyAsync(UserId actor, IConfigObjectTypeRegistry types, IConfigurationAuthorizer authorizer, CancellationToken ct)
    {
        foreach (var type in types.All)
        {
            if (await authorizer.IsAllowedAsync(actor, type.PermissionFor(ConfigAccess.View), null, ct).ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;
    }

    private static Result<LocalizedName> NameOf(JsonElement json, string pointer)
    {
        if (json.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(json.GetString()))
        {
            return LocalizedName.Of(json.GetString()!);
        }

        if (json.ValueKind == JsonValueKind.Object)
        {
            try
            {
                if (json.Deserialize<LocalizedName>(ApiJson.Options) is { Default.Length: > 0 } name)
                {
                    return name;
                }
            }
            catch (JsonException)
            {
                // reported below
            }
        }

        return CommonErrors.ValidationFailed([FieldError.Create(pointer, CommonErrorCodes.ValueRequired)]);
    }

    private static Result<EntryRequest> EntryOf(EntryBody body)
    {
        var errors = new List<FieldError>();
        if (body.Ref is null || string.IsNullOrWhiteSpace(body.Ref.Type) || body.Ref.Id == Guid.Empty)
        {
            errors.Add(FieldError.Create("/ref", CommonErrorCodes.ValueRequired));
        }

        if (body.Operation is null)
        {
            errors.Add(FieldError.Create("/operation", CommonErrorCodes.ValueRequired));
        }

        if (errors.Count > 0)
        {
            return CommonErrors.ValidationFailed(errors);
        }

        var content = body.Content is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } c ? c : (JsonElement?)null;
        return new EntryRequest(body.Ref!.ToRef(), body.Operation!.Value, body.BaseVersion, content);
    }

    private static Result<TableFormat> FormatOf(string? format) => format?.ToLowerInvariant() switch
    {
        null or "csv" => TableFormat.Csv,
        "xlsx" => TableFormat.Xlsx,
        _ => CommonErrors.ValidationFailed([FieldError.Create("/query/format", CommonErrorCodes.ValueNotAllowed, ("allowed", "csv, xlsx"))]),
    };
}
