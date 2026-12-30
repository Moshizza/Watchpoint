using System.Text.Json;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Configuration.Contracts;

/// <summary>What happened to a draft asked to publish.</summary>
/// <param name="Status">Its status now: <c>Published</c>, <c>AwaitingApproval</c> or <c>Scheduled</c>.</param>
/// <param name="Version">The configuration version, when published.</param>
public sealed record PublishOutcome(DraftStatus Status, long? Version);

/// <summary>A step-up proof given with a publish (spec CFG §7.1, IDN §5).</summary>
/// <param name="StepUpToken">The proof.</param>
/// <param name="Session">The session it belongs to.</param>
public sealed record PublishProof(string StepUpToken, SessionId Session);

/// <summary>Checks step-up proofs for a publish; identity implements it.</summary>
public interface IPublishStepUp
{
    /// <summary>Checks a proof.</summary>
    /// <param name="proof">The proof.</param>
    /// <returns>Success, or <c>identity.stepup.invalid</c>.</returns>
    Result Validate(PublishProof proof);
}

/// <summary>One change listed in the <c>config.published</c> record (spec CFG §7.1 step 6) for one changed object.</summary>
/// <param name="Type">The object type.</param>
/// <param name="Id">The object id.</param>
/// <param name="Operation">What was done.</param>
/// <param name="NewVersion">The object's version after the change (0 after a delete).</param>
public sealed record PublishedChange(string Type, Guid Id, EntryOperation Operation, long NewVersion);

/// <summary>Body of <c>config.published</c> on <c>WP_CFG</c> (spec CFG §7.1 step 6, §7.2).</summary>
/// <param name="Version">The configuration version.</param>
/// <param name="DraftId">The published draft.</param>
/// <param name="Changes">The changed objects, at most <see cref="MaxChanges"/>.</param>
/// <param name="NodeId">The publishing node (other nodes reload, M9).</param>
/// <param name="ChangeCount">How many objects changed, also those that are not listed.</param>
public sealed record ConfigPublishedBody(long Version, DraftId DraftId, IReadOnlyList<PublishedChange> Changes, Guid? NodeId, int ChangeCount)
{
    /// <summary>The most objects listed: the record must fit the log (1 MB).</summary>
    public const int MaxChanges = 5_000;
}

/// <summary>The result of rebasing a draft entry on the live document (spec CFG §8).</summary>
/// <param name="Merged">The merged document (conflicting paths keep the draft's value).</param>
/// <param name="Conflicts">The JSON pointers changed differently in the draft and live.</param>
/// <param name="LiveVersion">The live version the entry is now based on, when it was updated.</param>
/// <param name="Draft">The draft, updated when there was no conflict or a resolution was given.</param>
/// <param name="Base">The document the entry was based on, when known (the conflict resolver's first column, UIF §5.6).</param>
/// <param name="Live">The live document the entry was merged with.</param>
/// <param name="Mine">The entry's content before the merge.</param>
public sealed record RebaseResult(JsonElement Merged, IReadOnlyList<string> Conflicts, long? LiveVersion, Draft Draft, JsonElement? Base = null, JsonElement? Live = null, JsonElement? Mine = null);

/// <summary>
/// Publishing drafts (spec CFG §7): directly, after approval (<c>Configuration:ApprovalRequiredFor</c>), or at a set time;
/// and rebasing an outdated entry (§8).
/// </summary>
public interface IDraftPublisher
{
    /// <summary>
    /// Publishes a draft: it needs approval when one of its types requires it (status <c>AwaitingApproval</c>), waits when
    /// <paramref name="publishAt"/> is in the future (status <c>Scheduled</c>), and is published now otherwise.
    /// </summary>
    /// <param name="draft">The draft (its owner or a collaborator, with the publish permission of each of its types).</param>
    /// <param name="actor">Who publishes.</param>
    /// <param name="expectedVersion">The draft version the actor read.</param>
    /// <param name="comment">The version comment.</param>
    /// <param name="publishAt">When to publish, if later.</param>
    /// <param name="ct">Cancels the wait.</param>
    /// <returns>The outcome, or the reason (<c>config.publish.invalid</c>, <c>config.publish.conflict</c>…).</returns>
    Task<Result<PublishOutcome>> PublishDraftAsync(DraftId draft, UserId actor, long expectedVersion, string? comment, DateTimeOffset? publishAt, CancellationToken ct) =>
        PublishDraftAsync(draft, actor, expectedVersion, comment, publishAt, null, ct);

    /// <summary>
    /// The same with a step-up proof of the actor's session, needed when an entry asks for one
    /// (<see cref="IConfigurableObjectType.RequiresStepUpAsync"/>), also when the publish then waits for approval or for its time.
    /// </summary>
    /// <param name="draft">The draft.</param>
    /// <param name="actor">Who publishes.</param>
    /// <param name="expectedVersion">The draft version the actor read.</param>
    /// <param name="comment">The version comment.</param>
    /// <param name="publishAt">When to publish, if later.</param>
    /// <param name="proof">The proof, if any.</param>
    /// <param name="ct">Cancels the wait.</param>
    /// <returns>The outcome, or the reason (<c>identity.stepup.required</c>…).</returns>
    Task<Result<PublishOutcome>> PublishDraftAsync(DraftId draft, UserId actor, long expectedVersion, string? comment, DateTimeOffset? publishAt, PublishProof? proof,
        CancellationToken ct);

    /// <summary>Approves a draft waiting for approval (not by who requested it) and publishes it (or schedules it).</summary>
    /// <param name="draft">The draft.</param>
    /// <param name="approver">The approver (publish permission of each type).</param>
    /// <param name="ct">Cancels the wait.</param>
    /// <returns>The outcome, or <c>config.approval.self_forbidden</c>, <c>config.draft.not_open</c>…</returns>
    Task<Result<PublishOutcome>> ApproveAsync(DraftId draft, UserId approver, CancellationToken ct);

    /// <summary>Rejects a draft waiting for approval: it is open again, with the reason as a problem.</summary>
    /// <param name="draft">The draft.</param>
    /// <param name="approver">The approver.</param>
    /// <param name="reason">Why.</param>
    /// <param name="ct">Cancels the wait.</param>
    /// <returns>Success, or the reason it is refused.</returns>
    Task<Result> RejectAsync(DraftId draft, UserId approver, string reason, CancellationToken ct);

    /// <summary>
    /// Three-way merges an entry with the live document (base = the document at the entry's base version). Without
    /// conflict, or with <paramref name="resolved"/>, the entry takes the result and the live version as its base.
    /// </summary>
    /// <param name="draft">The draft.</param>
    /// <param name="actor">The editor.</param>
    /// <param name="expectedVersion">The draft version the editor read.</param>
    /// <param name="entryId">The entry.</param>
    /// <param name="resolved">The resolved document (the editor's choices on the conflicting paths), if any.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>The merge, or the reason it is refused.</returns>
    Task<Result<RebaseResult>> RebaseEntryAsync(DraftId draft, UserId actor, long expectedVersion, Guid entryId, JsonElement? resolved, CancellationToken ct);
}

/// <summary>What happened to a draft on its way to the publish, for the audit.</summary>
public enum ConfigAuditStep
{
    /// <summary>Somebody asked for the publish, and it needs approval.</summary>
    ApprovalRequested,

    /// <summary>Somebody approved it.</summary>
    Approved,

    /// <summary>Somebody rejected it.</summary>
    Rejected,
}

/// <summary>
/// Audit of publishes (spec CFG §7.1 step 6): who published what, on whose request and approval. The entries say which objects changed, never
/// their documents.
/// </summary>
public interface IConfigAudit
{
    /// <summary>Records a publish.</summary>
    /// <param name="version">The version.</param>
    /// <param name="approval">Who asked for it and who approved it, when it was approved or scheduled before.</param>
    /// <param name="rollback">What it undid, when a rollback draft was published: recorded on its own too.</param>
    /// <param name="entries">What was applied.</param>
    /// <param name="ct">Cancels the write.</param>
    /// <returns>A task.</returns>
    ValueTask PublishedAsync(ConfigVersion version, ApprovalInfo? approval, DraftRollback? rollback, IReadOnlyList<AppliedEntry> entries, CancellationToken ct);

    /// <summary>Records a step of the approval.</summary>
    /// <param name="auditStep">What happened.</param>
    /// <param name="draft">The draft.</param>
    /// <param name="actor">Who did it.</param>
    /// <param name="reason">The comment of the request or the reason of the rejection.</param>
    /// <param name="ct">Cancels the write.</param>
    /// <returns>A task.</returns>
    ValueTask ApprovalAsync(ConfigAuditStep auditStep, Draft draft, UserId actor, string? reason, CancellationToken ct);

    /// <summary>Records that somebody broke the lock of another user.</summary>
    /// <param name="broken">The lock.</param>
    /// <param name="actor">Who broke it.</param>
    /// <param name="reason">Why.</param>
    /// <param name="ct">Cancels the write.</param>
    /// <returns>A task.</returns>
    ValueTask LockBrokenAsync(SoftLock broken, UserId actor, string reason, CancellationToken ct);

    /// <summary>Records an import into a draft.</summary>
    /// <param name="draft">The draft.</param>
    /// <param name="actor">Who imported.</param>
    /// <param name="format"><c>bundle</c>, <c>csv</c> or <c>xlsx</c>.</param>
    /// <param name="objects">The objects the draft creates or changes.</param>
    /// <param name="files">The files of a bundle; <see langword="null"/> for an import without any.</param>
    /// <param name="ct">Cancels the write.</param>
    /// <returns>A task.</returns>
    ValueTask ImportedAsync(DraftId draft, UserId actor, string format, IReadOnlyList<ConfigObjectRef> objects, ImportedFiles? files, CancellationToken ct);

    /// <summary>Records an export.</summary>
    /// <param name="actor">Who exported.</param>
    /// <param name="format"><c>bundle</c>, <c>csv</c> or <c>xlsx</c>.</param>
    /// <param name="objects">The objects in the file.</param>
    /// <param name="ct">Cancels the write.</param>
    /// <returns>A task.</returns>
    ValueTask ExportedAsync(UserId actor, string format, IReadOnlyList<ConfigObjectRef> objects, CancellationToken ct);

    /// <summary>Records a change of the live configuration that makes no version (a registry batch).</summary>
    /// <param name="actor">Who changed it.</param>
    /// <param name="objects">The objects.</param>
    /// <param name="comment">The comment.</param>
    /// <param name="ct">Cancels the write.</param>
    /// <returns>A task.</returns>
    ValueTask ChangedDirectlyAsync(UserId actor, IReadOnlyList<ConfigObjectRef> objects, string? comment, CancellationToken ct);
}

/// <summary>Messages to people about their publishes; the host sends them as notifications.</summary>
public interface IConfigNotices
{
    /// <summary>A scheduled publish did not take place: nothing was changed, and the draft is open again and says why.</summary>
    /// <param name="draft">The draft, as it was when its time came.</param>
    /// <param name="who">Who scheduled the publish.</param>
    /// <param name="ct">Cancels the message.</param>
    /// <returns>A task.</returns>
    ValueTask ScheduledPublishFailedAsync(Draft draft, UserId who, CancellationToken ct);
}

/// <summary>Announces a publish: <c>config.published</c> on <c>WP_CFG</c> (the pipeline's writer in the host).</summary>
public interface IConfigPublishedSink
{
    /// <summary>Appends the record.</summary>
    /// <param name="body">The body.</param>
    /// <param name="actor">Who published.</param>
    /// <param name="at">When.</param>
    /// <param name="ct">Cancels the write.</param>
    /// <returns>A task.</returns>
    ValueTask AppendAsync(ConfigPublishedBody body, UserId actor, DateTimeOffset at, CancellationToken ct);
}

/// <summary>Runs a callback once at an instant: scheduled publish (spec CFG §1, §8). The host adapts SCH's one-shot triggers.</summary>
public interface IConfigScheduler
{
    /// <summary>Schedules <paramref name="callback"/> at <paramref name="instant"/>.</summary>
    /// <param name="key">The schedule key (one schedule per key).</param>
    /// <param name="instant">When to run it.</param>
    /// <param name="callback">What to run.</param>
    /// <returns>Disposing it cancels the schedule.</returns>
    IDisposable At(string key, DateTimeOffset instant, Func<CancellationToken, ValueTask> callback);
}
