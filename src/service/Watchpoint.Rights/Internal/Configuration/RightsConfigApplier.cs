using System.Collections.Concurrent;
using System.Data.Common;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Rights.Contracts;
using Watchpoint.Rights.Internal.Escalation;
using Watchpoint.Rights.Internal.Evaluation;
using Watchpoint.Rights.Internal.Groups;
using Watchpoint.Rights.Internal.Storage;

namespace Watchpoint.Rights.Internal.Configuration;

/// <summary>
/// Applies published <c>rights.userGroup</c> and <c>rights.grants</c> entries (spec CFG §7.1, RGT §5, §7) in the publish transaction. Each
/// change of a user's grants passes the escalation guard for the publishing user (RGT §10): nobody publishes a grant they could not give.
/// Direct writes of the entries' kind wait from the prepare to the complete or abort. Evaluator and group service see the changes after the commit.
/// </summary>
internal sealed class RightsConfigApplier(GrantStore store, UserGroupService groups, IRightsPersistence persistence, EscalationGuard guard, TimeProvider time,
    Func<IVersionService?> versions, GrantCalendars? calendars = null, RightsSync? sync = null, RightsAudit? audit = null) : IConfigApplier
{
    private readonly ConcurrentDictionary<ChangeSetId, Prepared> _prepared = new();

    public string Module => "Rights";

    /// <summary>
    /// The grants a document gives, where grants identical (by identity) to one the user has keep that grant (id, source, creation). Every
    /// other grant is created now by <paramref name="actor"/>: who and when in the document count only for a grant in
    /// <paramref name="published"/>, i.e. one that a rollback brings back. Nobody can name someone else as the creator.
    /// </summary>
    /// <param name="before">The user's grants now.</param>
    /// <param name="after">The grants of the document.</param>
    /// <param name="actor">Who changes them.</param>
    /// <param name="now">The time.</param>
    /// <param name="published">Grants of earlier published versions of the same user.</param>
    /// <returns>The grants to store.</returns>
    public static IReadOnlyList<RightGrant> Stamp(IReadOnlyList<RightGrant> before, IReadOnlyList<RightGrant> after, UserId actor, DateTimeOffset now,
        IReadOnlyList<RightGrant>? published = null)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var existing = new Dictionary<string, RightGrant>(StringComparer.Ordinal);
        foreach (var g in before)
        {
            existing.TryAdd(GrantIdentity.Canonical(g), g);
        }

        return [.. after.Select(g => existing.TryGetValue(GrantIdentity.Canonical(g), out var kept) ? kept
            : published?.Any(p => SameOrigin(p, g)) == true ? g
            : g with { CreatedAt = now, CreatedBy = actor })];
    }

    public async Task<Result<IReadOnlyList<AppliedEntry>>> PrepareApplyAsync(IReadOnlyList<DraftEntry> entries, DbConnection connection, DbTransaction transaction,
        ConfigApplyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(context);
        if (entries.FirstOrDefault(e => e.Ref.Type is not (GrantsObjectType.TypeName or UserGroupObjectType.TypeName)) is { } foreign)
        {
            return Error.Create(ErrorKind.Unprocessable, ConfigurationErrors.PublishNotSupported, ("type", foreign.Ref.Type), ("module", Module));
        }

        var prepared = new Prepared();
        var kept = false;
        try
        {
            prepared.Leases.Add(await groups.LockAsync(ct).ConfigureAwait(false));
            prepared.Leases.Add(await store.LockAsync(ct).ConfigureAwait(false));
            if (sync is not null)
            {
                await sync.HoldAsync(connection, transaction, ct).ConfigureAwait(false);
            }

            if (entries.FirstOrDefault(e => VersionOf(e.Ref) != (e.Operation == EntryOperation.Create ? 0 : e.BaseVersion)) is { Ref: var changed })
            {
                // Written directly since the conflict check of this publish, on this node or another one.
                return Error.Create(ErrorKind.Conflict, ConfigurationErrors.PublishConflict, ("type", changed.Type), ("id", changed.Id));
            }

            var applied = new List<AppliedEntry>();
            foreach (var entry in entries)
            {
                var step = entry.Ref.Type == UserGroupObjectType.TypeName ? Group(entry, prepared) : await GrantsAsync(entry, context, prepared, ct).ConfigureAwait(false);
                if (!step.TryGetValue(out var done, out var refused))
                {
                    return refused;
                }

                applied.Add(done);
            }

            if (calendars is not null)
            {
                if (!calendars.Use(prepared.Grants.SelectMany(g => g.Grants), context.Entries, ErrorKind.Conflict).TryGetValue(out var use, out var gone))
                {
                    return gone;
                }

                prepared.Leases.Add(use);
            }

            await persistence.SaveGroupsAsync(prepared.Groups, prepared.DeletedGroups, connection, transaction, ct).ConfigureAwait(false);
            foreach (var (user, grants) in prepared.Grants)
            {
                await persistence.SaveGrantsAsync(user, grants, connection, transaction, ct).ConfigureAwait(false);
            }

            _prepared[context.ChangeSet] = prepared;
            kept = true;
            return applied;
        }
        finally
        {
            if (!kept)
            {
                prepared.Release();
            }
        }
    }

    public ValueTask CompleteApplyAsync(IReadOnlyList<AppliedEntry> applied, ConfigApplyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (_prepared.TryRemove(context.ChangeSet, out var prepared))
        {
            try
            {
                groups.SetCommitted(prepared.Groups, prepared.DeletedGroups);
                store.SetCommitted(prepared.Grants);
            }
            finally
            {
                prepared.Release();
            }
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask AbortApplyAsync(ConfigApplyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (_prepared.TryRemove(context.ChangeSet, out var prepared))
        {
            prepared.Release();
        }

        return ValueTask.CompletedTask;
    }

    public async ValueTask ReloadAsync(IReadOnlyList<ConfigObjectRef> objects, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(objects);
        if (objects.Any(o => o.Type == UserGroupObjectType.TypeName))
        {
            using var lease = await groups.LockAsync(ct).ConfigureAwait(false);
            await groups.LoadAsync(ct).ConfigureAwait(false);
        }

        var users = objects.Where(o => o.Type == GrantsObjectType.TypeName).Select(o => UserId.From(o.Id)).Distinct().ToList();
        if (users.Count > 0)
        {
            using var lease = await store.LockAsync(ct).ConfigureAwait(false);
            await store.ReloadAsync(users, ct).ConfigureAwait(false);
        }
    }

    private long VersionOf(ConfigObjectRef reference) => reference.Type == GrantsObjectType.TypeName
        ? GrantsObjectType.VersionOf(store.GetGrants(UserId.From(reference.Id)))
        : groups.Get(UserGroupId.From(reference.Id)).TryGetValue(out var group, out _) ? group.Version : 0;

    private async Task<Result<AppliedEntry>> GrantsAsync(DraftEntry entry, ConfigApplyContext context, Prepared prepared, CancellationToken ct)
    {
        var user = UserId.From(entry.Ref.Id);
        var before = store.GetGrants(user);
        IReadOnlyList<RightGrant> after = [];
        if (entry.Operation != EntryOperation.Delete
            && (entry.Content is not { } content || !GrantsObjectType.TryParse(content, user, out after, out _)))
        {
            return Error.Create(ErrorKind.Validation, "rights.grant.invalid_document", ("reason", "unreadable"));
        }

        after = Stamp(before, after, context.Actor, time.GetUtcNow(), await PublishedAsync(entry.Ref, before, after, ct).ConfigureAwait(false));
        var allowed = guard.CanChange(context.Actor, user, before, after);
        if (!allowed.IsSuccess)
        {
            if (audit is not null)
            {
                await audit.RefusedAsync(context.Actor, user, allowed.Error, "publish").ConfigureAwait(false);
            }

            return allowed.Error;
        }

        prepared.Grants.Add((user, after));
        return new AppliedEntry(entry.Ref, entry.Operation, GrantsObjectType.VersionOf(after), before.Count == 0 ? null : GrantsObjectType.ToContent(before),
            after.Count == 0 ? null : GrantsObjectType.ToContent(after));
    }

    private static bool SameOrigin(RightGrant a, RightGrant b) => a.Id == b.Id && a.CreatedAt == b.CreatedAt && a.CreatedBy == b.CreatedBy
        && string.Equals(GrantIdentity.Canonical(a), GrantIdentity.Canonical(b), StringComparison.Ordinal);

    /// <summary>The grants of the user in earlier versions; read only when the document says who created a grant the user does not have now.</summary>
    private async Task<IReadOnlyList<RightGrant>> PublishedAsync(ConfigObjectRef reference, IReadOnlyList<RightGrant> before, IReadOnlyList<RightGrant> after, CancellationToken ct)
    {
        var live = before.Select(GrantIdentity.Canonical).ToHashSet(StringComparer.Ordinal);
        var claimed = after.Where(g => g.CreatedAt != DateTimeOffset.UnixEpoch && !live.Contains(GrantIdentity.Canonical(g))).ToList();
        List<RightGrant> found = [];
        if (claimed.Count == 0 || versions() is not { } history)
        {
            return found;
        }

        var page = new PageRequest();
        while (true)
        {
            var listed = await history.ListAsync(new VersionQuery(reference.Type, reference.Id), page, ct).ConfigureAwait(false);
            foreach (var version in listed.Items)
            {
                if (!(await history.GetAsync(version.Version, ct).ConfigureAwait(false)).TryGetValue(out var detail, out _))
                {
                    continue;
                }

                foreach (var content in detail.Entries.Where(e => e.Ref == reference).SelectMany(e => new[] { e.Before, e.After }))
                {
                    if (content is { } document && GrantsObjectType.TryParse(document, UserId.From(reference.Id), out var grants, out _))
                    {
                        found.AddRange(grants);
                    }
                }

                if (claimed.All(c => found.Any(f => SameOrigin(f, c))))
                {
                    return found;
                }
            }

            if (listed.NextCursor is not { } next)
            {
                return found;
            }

            page = new PageRequest(Cursor: next);
        }
    }

    private Result<AppliedEntry> Group(DraftEntry entry, Prepared prepared)
    {
        var id = UserGroupId.From(entry.Ref.Id);
        var live = groups.Get(id).TryGetValue(out var found, out var missing) ? found : null;
        if (entry.Operation != EntryOperation.Create && live is null)
        {
            return missing!;
        }

        if (entry.Operation == EntryOperation.Create && live is not null)
        {
            return Invalid(entry, "id_taken");
        }

        var before = live is null ? null : UserGroupObjectType.Document(live);
        if (entry.Operation == EntryOperation.Delete)
        {
            prepared.DeletedGroups.Add(id);
            return new AppliedEntry(entry.Ref, entry.Operation, 0, before!.Content, null);
        }

        if (entry.Content is not { } content || UserGroupObjectType.Read(entry.Ref.Id, (live?.Version ?? 0) + 1, content) is not { } group)
        {
            return Invalid(entry, "content_invalid");
        }

        prepared.Groups.Add(group);
        return new AppliedEntry(entry.Ref, entry.Operation, group.Version, before?.Content, UserGroupObjectType.Document(group).Content);
    }

    private static Error Invalid(DraftEntry entry, string reason) =>
        Error.Create(ErrorKind.Validation, ConfigurationErrors.EntryInvalid, ("reason", reason), ("type", entry.Ref.Type), ("id", entry.Ref.Id));

    private sealed class Prepared
    {
        public List<IDisposable> Leases { get; } = [];

        public List<UserGroup> Groups { get; } = [];

        public List<UserGroupId> DeletedGroups { get; } = [];

        public List<(UserId User, IReadOnlyList<RightGrant> Grants)> Grants { get; } = [];

        public void Release() => Leases.ForEach(l => l.Dispose());
    }
}
