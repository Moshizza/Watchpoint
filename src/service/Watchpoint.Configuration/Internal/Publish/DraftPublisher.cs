using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Configuration.Internal.Drafts;
using Watchpoint.Configuration.Internal.Versions;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Configuration.Internal.Publish;

/// <summary>
/// Publishing drafts (spec CFG §7–§8): the publish permission of every type, approval when a type requires it (approver ≠
/// requester), scheduled publish, and rebasing an entry on the live document by three-way merge.
/// </summary>
internal sealed class DraftPublisher(
    DraftService drafts,
    IDraftRepository repository,
    IPublishService publisher,
    IConfigObjectTypeRegistry types,
    IConfigurationAuthorizer authorizer,
    IApprovalPolicy approval,
    IPublishStore store,
    TimeProvider time,
    ILogger<DraftPublisher> logger,
    IConfigScheduler? scheduler = null,
    IConfigAudit? audit = null,
    IPublishStepUp? stepUp = null,
    IConfigNotices? notices = null) : IDraftPublisher, IDisposable
{
    /// <summary>The permission to approve or reject a draft (spec RGT §4.1); <c>config.publish</c> does not include it.</summary>
    public static readonly PermissionCode ApprovePermission = PermissionCode.FromTrusted("config.approve");

    private readonly ConcurrentDictionary<DraftId, (DateTimeOffset At, IDisposable Trigger)> _schedules = new();

    /// <summary>The drafts whose time has come and that are being published now.</summary>
    private readonly ConcurrentDictionary<DraftId, bool> _firing = new();

    public Task<Result<PublishOutcome>> PublishDraftAsync(DraftId id, UserId actor, long expectedVersion, string? comment, DateTimeOffset? publishAt, CancellationToken ct) =>
        PublishDraftAsync(id, actor, expectedVersion, comment, publishAt, null, ct);

    public async Task<Result<PublishOutcome>> PublishDraftAsync(DraftId id, UserId actor, long expectedVersion, string? comment, DateTimeOffset? publishAt,
        PublishProof? proof, CancellationToken ct)
    {
        if (!(await OpenAsync(id, actor, expectedVersion, ct).ConfigureAwait(false)).TryGetValue(out var draft, out var error))
        {
            return error;
        }

        if (await MayPublishAsync(draft, actor, ct).ConfigureAwait(false) is { } forbidden)
        {
            return forbidden;
        }

        if (await drafts.RequiresStepUpAsync(draft.Entries, actor, ct).ConfigureAwait(false) && ConfirmStepUp(proof) is { } unconfirmed)
        {
            return unconfirmed;
        }

        if (approval.RequiresApproval([.. draft.Entries.Select(e => e.Ref.Type).Distinct(StringComparer.Ordinal)]))
        {
            if (!(await drafts.SetStatusAsync(draft, DraftStatus.AwaitingApproval, publishAt, new ApprovalInfo(actor, time.GetUtcNow()) { Comment = comment }, null, ct).ConfigureAwait(false))
                .TryGetValue(out var waiting, out var waitError))
            {
                return waitError;
            }

            await audit.RecordAsync(logger, ConfigAuditStep.ApprovalRequested, waiting, actor, comment).ConfigureAwait(false);
            return new PublishOutcome(DraftStatus.AwaitingApproval, null);
        }

        return await PublishOrScheduleAsync(draft, actor, comment, publishAt, null, ct).ConfigureAwait(false);
    }

    public async Task<Result<PublishOutcome>> ApproveAsync(DraftId id, UserId approver, CancellationToken ct)
    {
        if (await repository.GetAsync(id, ct).ConfigureAwait(false) is not { Status: not DraftStatus.Discarded } draft)
        {
            return ConfigurationErrors.NotFound(id.Value);
        }

        if (draft is not { Status: DraftStatus.AwaitingApproval, Approval: { } request })
        {
            return ConfigurationErrors.NotOpen(id.Value, draft.Status.ToString());
        }

        if (await MayApproveAsync(draft, request, approver, ct).ConfigureAwait(false) is { } forbidden)
        {
            return forbidden;
        }

        // It is the requester's publish: they still need the right to it, not only the approver.
        if (await MayPublishAsync(draft, request.RequestedBy, ct).ConfigureAwait(false) is { } withdrawn)
        {
            return withdrawn;
        }

        // The draft waits for its approval until the publish takes it: whatever goes wrong before that, its approvers still find it.
        var approved = request with { ApprovedBy = approver, ApprovedAt = time.GetUtcNow() };
        await audit.RecordAsync(logger, ConfigAuditStep.Approved, draft with { Approval = approved }, approver, null).ConfigureAwait(false);
        var outcome = await PublishOrScheduleAsync(draft, request.RequestedBy, request.Comment, draft.PublishAt, approved, ct).ConfigureAwait(false);
        if (!outcome.IsSuccess)
        {
            await ReopenRefusedAsync(draft, approved, outcome.Error).ConfigureAwait(false);
        }

        return outcome;
    }

    /// <summary>
    /// Refused before the publish touched the draft: its owner learns why, and a quick edit, which nobody would find open, waits for its approval on. When
    /// that cannot be stored the draft waits for its approval as before, and whoever approved it has the reason.
    /// </summary>
    private async Task ReopenRefusedAsync(Draft waiting, ApprovalInfo approved, Error reason)
    {
        try
        {
            if (await repository.GetAsync(waiting.Id, CancellationToken.None).ConfigureAwait(false) is { Status: DraftStatus.AwaitingApproval } refused && refused.Version == waiting.Version)
            {
                await drafts.ReopenUnpublishedAsync(refused with { Approval = approved }, WithReason(refused.Problems, reason), CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            ConfigurationLog.StillWaiting(logger, ex, waiting.Id.Value, reason.Code.Value);
        }
    }

    public async Task<Result> RejectAsync(DraftId id, UserId approver, string reason, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return Error.Create(ErrorKind.Validation, CommonErrorCodes.ValidationFailed.Value, ("field", "reason"));
        }

        if (await repository.GetAsync(id, ct).ConfigureAwait(false) is not { Status: not DraftStatus.Discarded } draft)
        {
            return ConfigurationErrors.NotFound(id.Value);
        }

        if (draft is not { Status: DraftStatus.AwaitingApproval, Approval: { } request })
        {
            return ConfigurationErrors.NotOpen(id.Value, draft.Status.ToString());
        }

        if (await MayApproveAsync(draft, request, approver, ct).ConfigureAwait(false) is { } forbidden)
        {
            return forbidden;
        }

        var rejected = new Problem(ProblemSeverity.Warning, ConfigurationErrors.ApprovalRejected,
            new Dictionary<string, object?> { ["reason"] = reason, ["by"] = approver.Value }, null, null, []);
        if (!(await drafts.SetStatusAsync(draft, DraftStatus.Open, null, null, [.. draft.Problems, rejected], ct).ConfigureAwait(false)).IsSuccess)
        {
            return ConfigurationErrors.VersionConflict(draft.Version, -1);
        }

        await audit.RecordAsync(logger, ConfigAuditStep.Rejected, draft, approver, reason).ConfigureAwait(false);
        return Result.Success();
    }

    public async Task<Result<RebaseResult>> RebaseEntryAsync(DraftId id, UserId actor, long expectedVersion, Guid entryId, JsonElement? resolved, CancellationToken ct)
    {
        if (!(await OpenAsync(id, actor, expectedVersion, ct).ConfigureAwait(false)).TryGetValue(out var draft, out var error))
        {
            return error;
        }

        if (draft.Entries.FirstOrDefault(e => e.EntryId == entryId) is not { Operation: not EntryOperation.Create } entry)
        {
            return Error.Create(ErrorKind.NotFound, ConfigurationErrors.EntryInvalid, ("reason", "not_found"), ("entryId", entryId));
        }

        if (await types.Find(entry.Ref.Type)!.LoadAsync(entry.Ref.Id, ct).ConfigureAwait(false) is not { } live)
        {
            return Error.Create(ErrorKind.NotFound, ConfigurationErrors.EntryInvalid, ("reason", "not_found"), ("type", entry.Ref.Type), ("id", entry.Ref.Id));
        }

        // Base = the document the editor started from: the one published with the entry's base version. An object that was not
        // published until then (an imported device) is known from the first publish after it, as what that one replaced.
        var @base = entry.BaseVersion is { } baseVersion
            ? (await store.RevisionAsync(entry.Ref, baseVersion, ct).ConfigureAwait(false))?.After
                ?? (await store.RevisionAsync(entry.Ref, baseVersion + 1, ct).ConfigureAwait(false))?.Before
            : null;
        var merge = entry.Content is { } mine ? ThreeWayMerge.Merge(@base, mine, live.Content) : new MergeResult(live.Content, []);
        if (merge.Conflicts.Count > 0 && resolved is null)
        {
            return new RebaseResult(merge.Merged, merge.Conflicts, null, draft, @base, live.Content, entry.Content);
        }

        var rebased = await drafts.RebaseAsync(id, actor, draft.Version, entryId, resolved ?? merge.Merged, live.Version, ct).ConfigureAwait(false);
        return rebased.TryGetValue(out var done, out var rebaseError)
            ? new RebaseResult(resolved ?? merge.Merged, merge.Conflicts, live.Version, done.Draft, @base, live.Content, entry.Content)
            : rebaseError;
    }

    /// <summary>Arms the schedules of the scheduled drafts that are not armed yet (start-up; in a cluster those another node took).</summary>
    public async Task ResumeSchedulesAsync(CancellationToken ct)
    {
        foreach (var draft in await repository.ListByStatusAsync(DraftStatus.Scheduled, ct).ConfigureAwait(false))
        {
            var at = draft.PublishAt ?? draft.UpdatedAt;
            if (!_firing.ContainsKey(draft.Id) && !(_schedules.TryGetValue(draft.Id, out var armed) && armed.At == at))
            {
                Schedule(draft.Id, at);
            }
        }
    }

    public void Dispose()
    {
        foreach (var schedule in _schedules.Values)
        {
            schedule.Trigger.Dispose();
        }
    }

    /// <summary>Publishes the scheduled draft as the user who scheduled it, never with the owner's rights; a refusal leaves it open with its problems.</summary>
    /// <remarks>
    /// Can come twice, on two nodes: whoever changes the draft from <c>Scheduled</c> publishes it. From then on the publish is not cancelled,
    /// also when this node stops being the one that fires the schedules: nobody else would do it.
    /// </remarks>
    internal async ValueTask FireAsync(DraftId id, CancellationToken ct)
    {
        _firing[id] = true;
        try
        {
            _schedules.TryRemove(id, out _);
            await PublishScheduledAsync(id, ct).ConfigureAwait(false);
        }
        finally
        {
            _firing.TryRemove(id, out _);
        }
    }

    private async Task PublishScheduledAsync(DraftId id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var draft = await repository.GetAsync(id, ct).ConfigureAwait(false);
        if (draft?.Status == DraftStatus.Publishing)
        {
            // Another node is at it, or stopped while it was: the time counts as handled only when that is settled (PublishRecovery).
            throw new InvalidOperationException("The draft is being published: asked again later.");
        }

        if (draft is not { Status: DraftStatus.Scheduled })
        {
            return;
        }

        // The rights are those of now: they may have been taken away since the draft was scheduled.
        var publisherId = draft.Approval?.RequestedBy ?? draft.Owner;
        var refused = await MayPublishAsync(draft, publisherId, ct).ConfigureAwait(false);

        // The draft stays Scheduled until its node holds the publish lock, so a node that stops before that loses nothing.
        if (refused is null
            && (await PublishNowAsync(draft, publisherId, draft.Approval?.Comment, draft.Approval, CancellationToken.None).ConfigureAwait(false)).TryGetValue(out _, out refused))
        {
            return;
        }

        var after = await repository.GetAsync(id, CancellationToken.None).ConfigureAwait(false);
        if (after is { Status: DraftStatus.Publishing } || (after is { Status: DraftStatus.Scheduled } && refused!.Code.Value == ConfigurationErrors.PublishDatabaseLost))
        {
            // Nothing is decided: the recovery finds out what became of it, or the database was not there at its time. The trigger comes again until it is.
            throw new InvalidOperationException($"Not decided yet ({refused!.Code.Value}): asked again later.");
        }

        if (after is { Status: DraftStatus.Scheduled })
        {
            // Refused before anything began: open again, and its author sees why.
            await drafts.SetStatusAsync(after, DraftStatus.Open, after.PublishAt, null, WithReason(after.Problems, refused!), CancellationToken.None).ConfigureAwait(false);
        }
        else if (after is { Status: DraftStatus.Published })
        {
            return; // another node was faster
        }

        ConfigurationLog.ScheduledFailed(logger, id.Value, refused!.Code.Value);
        await TellAsync(draft, publisherId).ConfigureAwait(false);
    }

    /// <summary>Tells who scheduled the publish, who is not there to see it fail. The draft says why.</summary>
    private async Task TellAsync(Draft draft, UserId who)
    {
        try
        {
            if (notices is not null)
            {
                await notices.ScheduledPublishFailedAsync(draft, who, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            ConfigurationLog.NotTold(logger, ex, who.Value, draft.Id.Value);
        }
    }

    /// <summary>The problems of a draft that was not published, with the reason unless its own errors are the reason.</summary>
    private static IReadOnlyList<Problem> WithReason(IReadOnlyList<Problem> problems, Error reason) =>
        problems.Any(p => p.Severity == ProblemSeverity.Error) ? problems : DraftService.NotPublished(problems, reason);

    private async Task<Result<PublishOutcome>> PublishOrScheduleAsync(
        Draft draft, UserId actor, string? comment, DateTimeOffset? publishAt, ApprovalInfo? approved, CancellationToken ct)
    {
        if (publishAt is { } at && at > time.GetUtcNow())
        {
            if (scheduler is null)
            {
                return Error.Create(ErrorKind.Unavailable, CommonErrorCodes.Unavailable.Value, ("service", "scheduling"));
            }

            if (!(await drafts.SetStatusAsync(draft, DraftStatus.Scheduled, at, approved ?? new ApprovalInfo(actor, time.GetUtcNow()) { Comment = comment }, null, ct).ConfigureAwait(false)).TryGetValue(out _, out var error))
            {
                return error;
            }

            Schedule(draft.Id, at);
            return new PublishOutcome(DraftStatus.Scheduled, null);
        }

        return await PublishNowAsync(draft, actor, comment, approved, ct).ConfigureAwait(false);
    }

    private async Task<Result<PublishOutcome>> PublishNowAsync(
        Draft draft, UserId actor, string? comment, ApprovalInfo? approved, CancellationToken ct)
    {
        if (!(await drafts.BuildChangeSetAsync(draft.Id, draft.Owner, actor, ct, draft.Status).ConfigureAwait(false)).TryGetValue(out var changeSet, out var invalid))
        {
            return invalid;
        }

        return (await publisher.PublishAsync(changeSet with { Approval = approved }, actor, comment, ct).ConfigureAwait(false)).TryGetValue(out var version, out var error)
            ? new PublishOutcome(DraftStatus.Published, version)
            : error;
    }

    private void Schedule(DraftId id, DateTimeOffset at)
    {
        if (scheduler is null)
        {
            return;
        }

        // The previous schedule (same key) goes first: disposing it after registering would cancel the new one.
        if (_schedules.TryRemove(id, out var previous))
        {
            previous.Trigger.Dispose();
        }

        _schedules[id] = (at, scheduler.At("draft:" + id.Value.ToString("D"), at, ct => FireAsync(id, ct)));
    }

    private async Task<Result<Draft>> OpenAsync(DraftId id, UserId actor, long expectedVersion, CancellationToken ct)
    {
        if (!(await drafts.FindVisibleAsync(id, actor, ct).ConfigureAwait(false)).TryGetValue(out var draft, out var error))
        {
            return error;
        }

        if (draft.Status != DraftStatus.Open)
        {
            return ConfigurationErrors.NotOpen(id.Value, draft.Status.ToString());
        }

        return draft.Version == expectedVersion ? draft : ConfigurationErrors.VersionConflict(expectedVersion, draft.Version);
    }

    private Error? ConfirmStepUp(PublishProof? proof)
    {
        if (proof is null || stepUp is null)
        {
            return IdentityErrors.StepUpRequired();
        }

        var valid = stepUp.Validate(proof);
        return valid.IsSuccess ? null : valid.Error;
    }

    /// <summary>Four eyes: nobody approves a draft they made, own or asked to publish, and approving is a permission of its own.</summary>
    private async Task<Error?> MayApproveAsync(Draft draft, ApprovalInfo request, UserId approver, CancellationToken ct)
    {
        if (request.RequestedBy == approver || draft.Owner == approver || draft.Collaborators.Contains(approver))
        {
            return Error.Create(ErrorKind.Forbidden, ConfigurationErrors.ApprovalSelfForbidden, ("draftId", draft.Id.Value));
        }

        return await authorizer.IsAllowedAsync(approver, ApprovePermission, null, ct).ConfigureAwait(false) ? null : ConfigurationErrors.Forbidden(ApprovePermission.Value);
    }

    /// <summary>The publisher needs the publish permission, and the edit permission of everything in the draft: who made the draft does not lend them theirs.</summary>
    private async Task<Error?> MayPublishAsync(Draft draft, UserId actor, CancellationToken ct)
    {
        foreach (var entry in draft.Entries)
        {
            if (types.Find(entry.Ref.Type) is { } type && !await authorizer.IsAllowedAsync(actor, type.PermissionFor(ConfigAccess.Publish), entry.Ref, ct).ConfigureAwait(false))
            {
                return ConfigurationErrors.Forbidden(type.PermissionFor(ConfigAccess.Publish).Value);
            }
        }

        return await drafts.MayEditAllAsync(draft, actor, ct).ConfigureAwait(false);
    }
}
