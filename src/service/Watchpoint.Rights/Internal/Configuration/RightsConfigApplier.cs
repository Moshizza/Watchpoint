using System.Collections.Concurrent;
using System.Data.Common;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Rights.Contracts;
using Watchpoint.Rights.Internal.Escalation;
using Watchpoint.Rights.Internal.Evaluation;
using Watchpoint.Rights.Internal.Storage;

namespace Watchpoint.Rights.Internal.Configuration;

/// <summary>
/// Applies published <c>rights.grants</c> entries (spec CFG §7.1, RGT §5): writes each user's grants in the publish
/// transaction, checked by the escalation guard for the publishing user (RGT §10); the evaluator sees them after the commit.
/// </summary>
internal sealed class RightsConfigApplier(GrantStore store, IRightsPersistence persistence, EscalationGuard guard, TimeProvider time) : IConfigApplier
{
    private readonly ConcurrentDictionary<ChangeSetId, IReadOnlyList<(UserId User, IReadOnlyList<RightGrant> Grants)>> _prepared = new();

    public string Module => "Rights";

    /// <summary>
    /// The grants a document gives, where grants identical (by identity) to one the user has keep that grant (id, source,
    /// creation) and new grants without a creation time get <paramref name="now"/> and <paramref name="actor"/>.
    /// </summary>
    /// <param name="before">The user's grants now.</param>
    /// <param name="after">The grants of the document.</param>
    /// <param name="actor">Who changes them.</param>
    /// <param name="now">The time.</param>
    /// <returns>The grants to store.</returns>
    public static IReadOnlyList<RightGrant> Stamp(IReadOnlyList<RightGrant> before, IReadOnlyList<RightGrant> after, UserId actor, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var existing = new Dictionary<string, RightGrant>(StringComparer.Ordinal);
        foreach (var g in before)
        {
            existing.TryAdd(GrantIdentity.Canonical(g), g);
        }

        return [.. after.Select(g => existing.TryGetValue(GrantIdentity.Canonical(g), out var kept) ? kept
            : g.CreatedAt == DateTimeOffset.UnixEpoch ? g with { CreatedAt = now, CreatedBy = actor } : g)];
    }

    public async Task<Result<IReadOnlyList<AppliedEntry>>> PrepareApplyAsync(IReadOnlyList<DraftEntry> entries, DbConnection connection, DbTransaction transaction,
        ConfigApplyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(context);
        var applied = new List<AppliedEntry>();
        var prepared = new List<(UserId, IReadOnlyList<RightGrant>)>();
        foreach (var entry in entries)
        {
            if (entry.Ref.Type != GrantsObjectType.TypeName)
            {
                return Error.Create(ErrorKind.Unprocessable, ConfigurationErrors.PublishNotSupported, ("type", entry.Ref.Type));
            }

            var user = UserId.From(entry.Ref.Id);
            var before = store.GetGrants(user);
            IReadOnlyList<RightGrant> after = [];
            if (entry.Operation != EntryOperation.Delete
                && (entry.Content is not { } content || !GrantsObjectType.TryParse(content, user, out after, out _)))
            {
                return Error.Create(ErrorKind.Validation, "rights.grant.invalid_document", ("reason", "unreadable"));
            }

            after = Stamp(before, after, context.Actor, time.GetUtcNow());
            var allowed = guard.CanChange(context.Actor, user, before, after);
            if (!allowed.IsSuccess)
            {
                return allowed.Error;
            }

            await persistence.SaveGrantsAsync(user, after, connection, transaction, ct).ConfigureAwait(false);
            prepared.Add((user, after));
            applied.Add(new AppliedEntry(entry.Ref, entry.Operation, after.Count, before.Count == 0 ? null : GrantsObjectType.ToContent(before),
                after.Count == 0 ? null : GrantsObjectType.ToContent(after)));
        }

        _prepared[context.ChangeSet] = prepared;
        return applied;
    }

    public ValueTask CompleteApplyAsync(IReadOnlyList<AppliedEntry> applied, ConfigApplyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (_prepared.TryRemove(context.ChangeSet, out var prepared))
        {
            store.SetCommitted(prepared);
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask AbortApplyAsync(ConfigApplyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        _prepared.TryRemove(context.ChangeSet, out _);
        return ValueTask.CompletedTask;
    }

    public async ValueTask ReloadAsync(IReadOnlyList<ConfigObjectRef> objects, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(objects);
        await store.ReloadAsync([.. objects.Where(o => o.Type == GrantsObjectType.TypeName).Select(o => UserId.From(o.Id)).Distinct()], ct).ConfigureAwait(false);
    }
}
