using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Audit.Contracts;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Configuration.Internal.Publish;

/// <summary>
/// Writes publishes and approvals to the audit trail (spec CFG §7.1, AUD §4.1): who, what, on whose request and approval. Objects are named by type
/// and id; documents, and so secrets, stay in the version. The records of one draft share its id as their correlation.
/// </summary>
internal sealed class ConfigAuditTrail(IAuditSink sink, IUserDirectory? users = null) : IConfigAudit
{
    /// <summary>The objects a record names at most; what has more is written as several records, which say <c>part</c> and <c>parts</c>.</summary>
    internal const int MaxObjects = 1_000;

    public async ValueTask PublishedAsync(ConfigVersion version, ApprovalInfo? approval, DraftRollback? rollback, IReadOnlyList<AppliedEntry> entries, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(entries);
        var details = Details(version.Draft, approval, entries.Count);
        details["version"] = version.Version;
        details["summary"] = version.Summary;
        List<ConfigObjectRef> objects = [.. entries.Select(e => e.Ref)];

        // Beside the objects it is about: the counts of all of them could be more than the details of one record hold.
        Dictionary<string, object?> Cleared(int from, int to)
        {
            var cleared = entries.Skip(from).Take(to - from).Where(e => e.ValuesDeleted is not null)
                .ToDictionary(e => e.Ref.Id.ToString("D"), e => e.ValuesDeleted!.Value, StringComparer.Ordinal);
            return cleared.Count == 0 ? [] : new() { ["customFieldValuesDeleted"] = cleared };
        }

        await WriteAsync("config.published", version.Author, version.Draft, objects, version.Comment, details, version.PublishedAt, ct, Cleared).ConfigureAwait(false);
        if (rollback is not null)
        {
            details[rollback.Restore ? "restoredVersion" : "undoneVersion"] = rollback.Version;
            await WriteAsync("config.rolledBack", version.Author, version.Draft, objects, version.Comment, details, version.PublishedAt, ct, Cleared).ConfigureAwait(false);
        }
    }

    public ValueTask LockBrokenAsync(SoftLock broken, UserId actor, string reason, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(broken);
        var details = new Dictionary<string, object?>(StringComparer.Ordinal) { ["heldBy"] = broken.User.Value, ["acquiredAt"] = broken.AcquiredAt };
        return WriteAsync("config.lockBroken", actor, null, [broken.Ref], reason, details, null, ct);
    }

    public ValueTask ImportedAsync(DraftId draft, UserId actor, string format, IReadOnlyList<ConfigObjectRef> objects, ImportedFiles? files, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(objects);
        var details = Details(draft, null, objects.Count);
        details["format"] = format;
        details["types"] = ByType(objects);
        if (files is not null)
        {
            details["filesStored"] = files.Stored;
            details["filesReused"] = files.Reused;
        }

        return WriteAsync("config.imported", actor, draft, objects, null, details, null, ct);
    }

    public ValueTask ExportedAsync(UserId actor, string format, IReadOnlyList<ConfigObjectRef> objects, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(objects);
        var details = new Dictionary<string, object?>(StringComparer.Ordinal) { ["objectCount"] = objects.Count, ["format"] = format, ["types"] = ByType(objects) };
        return WriteAsync("config.exported", actor, null, objects, null, details, null, ct);
    }

    public ValueTask ApprovalAsync(ConfigAuditStep auditStep, Draft draft, UserId actor, string? reason, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var action = auditStep switch
        {
            ConfigAuditStep.ApprovalRequested => "config.approvalRequested",
            ConfigAuditStep.Approved => "config.approved",
            ConfigAuditStep.Rejected => "config.rejected",
            _ => throw new ArgumentOutOfRangeException(nameof(auditStep)),
        };
        return WriteAsync(action, actor, draft.Id, [.. draft.Entries.Select(e => e.Ref)], reason, Details(draft.Id, draft.Approval, draft.Entries.Count), null, ct);
    }

    public ValueTask ChangedDirectlyAsync(UserId actor, IReadOnlyList<ConfigObjectRef> objects, string? comment, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(objects);
        var details = new Dictionary<string, object?>(StringComparer.Ordinal) { ["objectCount"] = objects.Count, ["types"] = ByType(objects) };
        return WriteAsync("config.changedDirectly", actor, null, objects, comment, details, null, ct);
    }

    private static Dictionary<string, int> ByType(IEnumerable<ConfigObjectRef> objects) =>
        objects.CountBy(o => o.Type).OrderBy(t => t.Key, StringComparer.Ordinal).ToDictionary(t => t.Key, t => t.Value, StringComparer.Ordinal);

    private static Dictionary<string, object?> Details(DraftId draft, ApprovalInfo? approval, int objects)
    {
        var details = new Dictionary<string, object?>(StringComparer.Ordinal) { ["draftId"] = draft.Value, ["objectCount"] = objects };
        if (approval is not null)
        {
            details["requestedBy"] = approval.RequestedBy.Value;
            details["requestedAt"] = approval.RequestedAt;
        }

        if (approval?.ApprovedBy is { } approver)
        {
            details["approvedBy"] = approver.Value;
            details["approvedAt"] = approval.ApprovedAt;
        }

        return details;
    }

    /// <summary>Writes one record, or as many as the objects need: the trail names every object.</summary>
    private async ValueTask WriteAsync(
        string action, UserId actor, DraftId? draft, IReadOnlyList<ConfigObjectRef> objects, string? reason, Dictionary<string, object?> details, DateTimeOffset? at, CancellationToken ct,
        Func<int, int, Dictionary<string, object?>>? ofPart = null)
    {
        var name = users?.Get(actor) is { IsSuccess: true } user ? user.Value.DisplayName : "user";
        var parts = Math.Max(1, (objects.Count + MaxObjects - 1) / MaxObjects);
        for (var part = 0; part < parts; part++)
        {
            var (from, to) = (part * MaxObjects, Math.Min(objects.Count, (part + 1) * MaxObjects));
            var own = new Dictionary<string, object?>(details, StringComparer.Ordinal);
            foreach (var (key, value) in ofPart?.Invoke(from, to) ?? [])
            {
                own[key] = value;
            }

            if (parts > 1)
            {
                own["part"] = part + 1;
                own["parts"] = parts;
            }

            await sink.WriteAsync(
                new AuditRecord(new AuditAction(action), AuditOutcome.Success, AuditActor.User(actor.Value, name),
                    [.. objects.Skip(from).Take(to - from).Select(o => new AuditObjectRef(o.Type, o.Id))],
                    reason, JsonSerializer.SerializeToElement(own), AuditSeverity.Sensitive, draft?.Value, at), ct).ConfigureAwait(false);
        }
    }
}

/// <summary>Recording what is done already.</summary>
internal static class ConfigAuditExtensions
{
    /// <summary>Records a step that is done: neither a caller who left nor a failing audit undoes it.</summary>
    public static Task RecordAsync(this IConfigAudit? audit, ILogger logger, ConfigAuditStep step, Draft draft, UserId actor, string? reason) =>
        audit.RecordAsync(logger, step.ToString(), draft.Id.Value, a => a.ApprovalAsync(step, draft, actor, reason, CancellationToken.None));

    /// <summary>Records something that is done; a failure is logged with what it was about.</summary>
    public static async Task RecordAsync(this IConfigAudit? audit, ILogger logger, string action, Guid id, Func<IConfigAudit, ValueTask> write)
    {
        if (audit is null)
        {
            return;
        }

        try
        {
            await write(audit).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ConfigurationLog.AuditFailed(logger, ex, action, id);
        }
    }
}
