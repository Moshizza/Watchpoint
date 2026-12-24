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
    /// <summary>The objects a record names at most; the version has them all, the details say how many there are.</summary>
    internal const int MaxObjects = 1_000;

    public ValueTask PublishedAsync(ConfigVersion version, ApprovalInfo? approval, IReadOnlyList<AppliedEntry> entries, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(entries);
        var details = Details(version.Draft, approval, entries.Count);
        details["version"] = version.Version;
        details["summary"] = version.Summary;
        return WriteAsync("config.published", version.Author, version.Draft, entries.Select(e => e.Ref), version.Comment, details, version.PublishedAt, ct);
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
        return WriteAsync(action, actor, draft.Id, draft.Entries.Select(e => e.Ref), reason, Details(draft.Id, draft.Approval, draft.Entries.Count), null, ct);
    }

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

    private ValueTask WriteAsync(
        string action, UserId actor, DraftId draft, IEnumerable<ConfigObjectRef> objects, string? reason, Dictionary<string, object?> details, DateTimeOffset? at, CancellationToken ct)
    {
        var name = users?.Get(actor) is { IsSuccess: true } user ? user.Value.DisplayName : "user";
        return sink.WriteAsync(
            new AuditRecord(new AuditAction(action), AuditOutcome.Success, AuditActor.User(actor.Value, name), [.. objects.Take(MaxObjects).Select(o => new AuditObjectRef(o.Type, o.Id))],
                reason, JsonSerializer.SerializeToElement(details), AuditSeverity.Sensitive, draft.Value, at), ct);
    }
}

/// <summary>Recording the steps of an approval.</summary>
internal static class ConfigAuditExtensions
{
    /// <summary>Records a step that is done: neither a caller who left nor a failing audit undoes it.</summary>
    public static async Task RecordAsync(this IConfigAudit? audit, ILogger logger, ConfigAuditStep step, Draft draft, UserId actor, string? reason)
    {
        if (audit is null)
        {
            return;
        }

        try
        {
            await audit.ApprovalAsync(step, draft, actor, reason, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ConfigurationLog.ApprovalAuditFailed(logger, ex, step, draft.Id.Value);
        }
    }
}
