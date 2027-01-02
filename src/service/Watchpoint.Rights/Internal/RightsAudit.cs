using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Watchpoint.Audit.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Rights.Contracts;
using Watchpoint.Rights.Internal.Evaluation;
using Watchpoint.Rights.Internal.Storage;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Rights.Internal;

/// <summary>
/// Who changed rights and groups, or tried to give more than they may, in the audit (spec RGT §10, AUD §4.1): ids and what was added and removed, no names. What a
/// publication or a rights copy changes is in the entry of that. All is written after the act: nothing cancels it, and an audit that fails does not fail the act,
/// its record waits in a queue until the audit takes it.
/// </summary>
internal sealed class RightsAudit(TimeProvider time, ILogger<RightsAudit> logger, IAuditSink? sink = null, IAuditActors? actors = null) : IAuditQueueStatistics, IAsyncDisposable
{
    private readonly AuditOutbox _later = new(sink, time, ex => RightsLog.AuditWaits(logger, ex), (action, lost) => RightsLog.AuditLost(logger, action, lost));

    /// <summary>The most people in a list of an entry. The counts are always there.</summary>
    internal const int Most = 200;

    /// <summary>The audit does not keep details over 64 KB at all (AUD §5): fewer grants are named then, and the counts stay.</summary>
    internal const int MostCharacters = 48 * 1024;

    /// <summary>The most ids of one scope.</summary>
    internal const int MostOfScope = 20;

    /// <inheritdoc />
    public AuditQueueBacklog Read() => _later.Read();

    public ValueTask DisposeAsync() => _later.DisposeAsync();

    /// <summary>Somebody tried to change rights and was refused (RGT §10). Every other error is no entry.</summary>
    /// <param name="actor">Who tried.</param>
    /// <param name="target">Whose rights; <see langword="null"/> when it did not come to that.</param>
    /// <param name="error">The refusal.</param>
    /// <param name="origin">The way: <c>api</c>, <c>publish</c> or <c>copy</c>.</param>
    /// <returns>When it is written.</returns>
    public ValueTask RefusedAsync(UserId actor, UserId? target, Error error, string origin)
    {
        ArgumentNullException.ThrowIfNull(error);
        var self = error.Code.Value == RightsErrors.SelfChangeForbiddenCode;
        if (sink is null || (!self && error.Code.Value != RightsErrors.EscalationDeniedCode))
        {
            return ValueTask.CompletedTask;
        }

        var details = new JsonObject { ["origin"] = origin, ["reason"] = self ? Escalation.EscalationGuard.SelfChange : error.Args.GetValueOrDefault("reason")?.ToString() };
        if (!self)
        {
            details["permission"] = error.Args.GetValueOrDefault("permission")?.ToString();
        }

        return WriteAsync("rights.escalationDenied", AuditOutcome.Denied, actor, "api", target is { } user ? new AuditObjectRef("user", user.Value) : null, details);
    }

    /// <summary>The grants of a user were replaced.</summary>
    /// <param name="actor">Who did it; <see langword="null"/>: a directory mapping at a sign-in.</param>
    /// <param name="target">Whose grants.</param>
    /// <param name="before">The grants before.</param>
    /// <param name="after">The grants now.</param>
    /// <param name="origin">The way: <c>api</c> or <c>directory</c>.</param>
    /// <returns>When it is written.</returns>
    public ValueTask GrantsChangedAsync(UserId? actor, UserId target, IReadOnlyList<RightGrant> before, IReadOnlyList<RightGrant> after, string origin)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var had = before.Select(GrantIdentity.Canonical).ToHashSet(StringComparer.Ordinal);
        var has = after.Select(GrantIdentity.Canonical).ToHashSet(StringComparer.Ordinal);
        List<RightGrant> added = [.. after.Where(g => !had.Contains(GrantIdentity.Canonical(g)))];
        List<RightGrant> removed = [.. before.Where(g => !has.Contains(GrantIdentity.Canonical(g)))];
        if (added.Count + removed.Count == 0)
        {
            return ValueTask.CompletedTask;
        }

        var details = new JsonObject { ["origin"] = origin, ["addedCount"] = added.Count, ["removedCount"] = removed.Count };
        for (var most = Most; most == Most || details.ToJsonString().Length > MostCharacters; most /= 2)
        {
            details["added"] = new JsonArray([.. added.Take(most).Select(Describe)]);
            details["removed"] = new JsonArray([.. removed.Take(most).Select(Describe)]);
        }

        return WriteAsync("rights.grantsChanged", AuditOutcome.Success, actor, origin, new AuditObjectRef("user", target.Value), details);
    }

    /// <summary>A group was made, changed or deleted.</summary>
    /// <param name="actor">Who did it; <see langword="null"/>: a directory mapping at a sign-in.</param>
    /// <param name="before">The group before; <see langword="null"/>: it is new.</param>
    /// <param name="after">The group now; <see langword="null"/>: it is gone.</param>
    /// <param name="origin">The way: <c>api</c> or <c>directory</c>.</param>
    /// <returns>When it is written.</returns>
    public ValueTask GroupChangedAsync(UserId? actor, UserGroup? before, UserGroup? after, string origin)
    {
        var details = new JsonObject { ["origin"] = origin, ["change"] = before is null ? "created" : after is null ? "deleted" : "updated" };
        if (before is not null && after is not null)
        {
            string[] fields =
            [
                .. LocalizedNameJsonConverter.ToJson(before.Name) == LocalizedNameJsonConverter.ToJson(after.Name) ? Array.Empty<string>() : ["name"],
                .. before.Description == after.Description ? Array.Empty<string>() : ["description"],
            ];
            if (fields.Length > 0)
            {
                details["fields"] = string.Join(',', fields);
            }
        }

        People(details, "members", before?.Members ?? [], after?.Members ?? []);
        People(details, "managers", before?.Managers ?? [], after?.Managers ?? []);

        // Saved again as it was: only the origin and the kind of change are there.
        return before is not null && after is not null && details.Count == 2
            ? ValueTask.CompletedTask
            : WriteAsync("rights.groupChanged", AuditOutcome.Success, actor, origin, new AuditObjectRef("userGroup", (after ?? before)!.Id.Value), details);
    }

    private static void People(JsonObject details, string name, IReadOnlyList<UserId> before, IReadOnlyList<UserId> after)
    {
        foreach (var (change, people) in new[] { ("Added", after.Except(before).ToList()), ("Removed", before.Except(after).ToList()) })
        {
            if (people.Count > 0)
            {
                details[name + change] = new JsonArray([.. people.Take(Most).Select(p => (JsonNode)p.Value.ToString("D"))]);
                details[name + change + "Count"] = people.Count;
            }
        }
    }

    /// <summary>The permission and the place. A scope with many ids is cut, with their number.</summary>
    private static JsonNode Describe(RightGrant grant)
    {
        var scope = new JsonObject();
        foreach (var (name, value) in JsonNode.Parse(RightsJson.Scope(grant.Scope))!.AsObject())
        {
            if (value is JsonArray { Count: > MostOfScope } many)
            {
                scope[name] = new JsonArray([.. many.Take(MostOfScope).Select(v => v!.DeepClone())]);
                scope[name + "Count"] = many.Count;
            }
            else if (value is not null)
            {
                scope[name] = value.DeepClone();
            }
        }

        return new JsonObject { ["permission"] = grant.Permission.Value, ["scope"] = scope };
    }

    private async ValueTask WriteAsync(string action, AuditOutcome outcome, UserId? actor, string origin, AuditObjectRef? about, JsonObject details)
    {
        if (sink is null)
        {
            return;
        }

        var record = new AuditRecord(new AuditAction(action), outcome, actor is { } user ? actors.Of(user.Value) : AuditActor.System(origin), about is null ? [] : [about], null,
            JsonSerializer.SerializeToElement(details), AuditSeverity.Sensitive, null, time.GetUtcNow());
        try
        {
            await sink.WriteAsync(record, CancellationToken.None).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // whatever goes wrong there, the act is done and its record is tried again
        catch (Exception ex)
#pragma warning restore CA1031
        {
            RightsLog.AuditWaits(logger, ex);
            _later.Add(record);
        }
    }
}
