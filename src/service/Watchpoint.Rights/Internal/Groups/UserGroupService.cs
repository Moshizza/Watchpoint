using System.Collections.Concurrent;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Rights.Contracts;
using Watchpoint.Rights.Internal.Storage;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Rights.Internal.Groups;

/// <summary>User groups: organisation only, no rights (spec RGT §7).</summary>
internal sealed class UserGroupService(IRightsPersistence persistence, IRightsEvaluator evaluator, IUserBulkActions bulk, TimeProvider time, IRightsChangedSink? sink = null,
    RightsAudit? audit = null)
    : IUserGroupService, IDisposable
{
    private static readonly PermissionCode EditUsers = PermissionCode.FromTrusted("config.users.edit");
    private readonly ConcurrentDictionary<UserGroupId, UserGroup> _groups = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _loaded;

    /// <summary>Holds the other writes back until the lease is disposed: a publish keeps it from its prepare to its complete or abort (CFG §7.1).</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The lease.</returns>
    public Task<IDisposable> LockAsync(CancellationToken ct) => WriteLease.EnterAsync(_gate, ct);

    /// <summary>Sets groups already persisted (configuration publish, after the commit).</summary>
    /// <param name="groups">The groups created or changed.</param>
    /// <param name="deleted">The groups deleted.</param>
    public void SetCommitted(IReadOnlyList<UserGroup> groups, IReadOnlyList<UserGroupId> deleted)
    {
        ArgumentNullException.ThrowIfNull(groups);
        ArgumentNullException.ThrowIfNull(deleted);
        if (Set(groups, deleted) is { Count: > 0 } moved)
        {
            sink?.RightsChanged(moved);
        }
    }

    /// <summary>Changes the groups in memory.</summary>
    /// <returns>Who joined or left one: they may see other alarms than before (ALM §13).</returns>
    private HashSet<UserId> Set(IReadOnlyList<UserGroup> groups, IReadOnlyList<UserGroupId> deleted)
    {
        var moved = new HashSet<UserId>();
        foreach (var group in groups)
        {
            var before = _groups.TryGetValue(group.Id, out var old) ? old.Members.ToHashSet() : [];
            before.SymmetricExceptWith(group.Members);
            moved.UnionWith(before);
            _groups[group.Id] = group;
        }

        foreach (var id in deleted)
        {
            if (_groups.TryRemove(id, out var gone))
            {
                moved.UnionWith(gone.Members);
            }
        }

        return moved;
    }

    public async Task LoadAsync(CancellationToken ct)
    {
        var stored = await persistence.LoadGroupsAsync(ct).ConfigureAwait(false);
        var kept = stored.Select(g => g.Id).ToHashSet();
        UserGroupId[] gone = [.. _groups.Keys.Where(id => !kept.Contains(id))];
        if (_loaded)
        {
            SetCommitted(stored, gone);
            return;
        }

        // The first read tells nobody.
        Set(stored, gone);
        _loaded = true;
    }

    public Result<UserGroup> Get(UserGroupId id) => _groups.TryGetValue(id, out var g) ? g : RightsErrors.GroupNotFound(id);

    public IReadOnlyList<UserGroup> List() => [.. _groups.Values.OrderBy(g => g.Name.Default, StringComparer.Ordinal)];

    public async Task<Result<UserGroup>> CreateAsync(LocalizedName name, string? description, IReadOnlyList<UserId> members, IReadOnlyList<UserId> managers, UserId actor, CancellationToken ct)
    {
        if (!CanEdit(actor))
        {
            return CommonErrors.Forbidden(EditUsers);
        }

        using var lease = await LockAsync(ct).ConfigureAwait(false);
        var group = new UserGroup(UserGroupId.New(), name, description, [.. members.Distinct()], [.. managers.Distinct()], 1);
        await persistence.SaveGroupAsync(group, ct).ConfigureAwait(false);
        SetCommitted([group], []);
        await RecordAsync(actor, null, group).ConfigureAwait(false);
        return group;
    }

    public async Task<Result<UserGroup>> UpdateAsync(UserGroupId id, UserGroupUpdate update, long expectedVersion, UserId actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(update);
        using var lease = await LockAsync(ct).ConfigureAwait(false);
        if (!_groups.TryGetValue(id, out var group))
        {
            return RightsErrors.GroupNotFound(id);
        }

        var onlyMembers = update.Name is null && update.Description is null && update.Managers is null;
        if (!CanEdit(actor) && !(onlyMembers && group.Managers.Contains(actor)))
        {
            return CommonErrors.Forbidden(EditUsers);
        }

        if (group.Version != expectedVersion)
        {
            return CommonErrors.VersionConflict(expectedVersion.ToString(System.Globalization.CultureInfo.InvariantCulture), group.Version.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        var updated = group with
        {
            Name = update.Name ?? group.Name,
            Description = update.Description ?? group.Description,
            Members = update.Members is null ? group.Members : [.. update.Members.Distinct()],
            Managers = update.Managers is null ? group.Managers : [.. update.Managers.Distinct()],
            Version = group.Version + 1,
        };
        if (!await TrySaveAsync(updated, ct).ConfigureAwait(false))
        {
            var now = _groups.TryGetValue(id, out var changed) ? changed.Version : 0;
            return CommonErrors.VersionConflict(expectedVersion.ToString(System.Globalization.CultureInfo.InvariantCulture), now.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        await RecordAsync(actor, group, updated).ConfigureAwait(false);
        return updated;
    }

    /// <summary>
    /// Directory mappings (IDN §8): adds the user to <paramref name="add"/> and removes them from <paramref name="remove"/>.
    /// A system change made at sign-in, so no actor check; unknown groups (deleted since the mapping was written) are skipped.
    /// </summary>
    /// <returns>The groups that did not exist.</returns>
    public async Task<IReadOnlyList<UserGroupId>> SetDirectoryMembershipAsync(UserId user, IReadOnlyList<UserGroupId> add, IReadOnlyList<UserGroupId> remove, CancellationToken ct)
    {
        using var lease = await LockAsync(ct).ConfigureAwait(false);
        var missing = new List<UserGroupId>();
        var changes = new Queue<(UserGroupId Id, bool Member)>(add.Select(g => (g, true)).Concat(remove.Where(g => !add.Contains(g)).Select(g => (g, false))));
        while (changes.TryPeek(out var change))
        {
            var (id, member) = change;
            if (!_groups.TryGetValue(id, out var group))
            {
                // Out of a group that is gone: nothing to do.
                if (member)
                {
                    missing.Add(id);
                }

                changes.Dequeue();
                continue;
            }

            if (group.Members.Contains(user) == member)
            {
                changes.Dequeue();
                continue;
            }

            var updated = group with
            {
                Members = member ? [.. group.Members, user] : [.. group.Members.Where(m => m != user)],
                Version = group.Version + 1,
            };
            // When another node changed the group meanwhile, it was read again: once more on top of that.
            if (await TrySaveAsync(updated, ct).ConfigureAwait(false))
            {
                await RecordAsync(null, group, updated).ConfigureAwait(false);
            }
        }

        return missing;
    }

    public async Task<Result> DeleteAsync(UserGroupId id, UserId actor, CancellationToken ct)
    {
        if (!CanEdit(actor))
        {
            return CommonErrors.Forbidden(EditUsers);
        }

        using var lease = await LockAsync(ct).ConfigureAwait(false);
        if (!_groups.TryGetValue(id, out var group))
        {
            return RightsErrors.GroupNotFound(id);
        }

        await persistence.DeleteGroupAsync(id, ct).ConfigureAwait(false);
        SetCommitted([], [id]);
        await RecordAsync(actor, group, null).ConfigureAwait(false);
        return Result.Success();
    }

    public async Task<Result<IReadOnlyList<UserId>>> BulkAsync(UserGroupId id, GroupBulkAction action, DateTimeOffset? parameter, UserId actor, CancellationToken ct)
    {
        if (!CanEdit(actor))
        {
            return CommonErrors.Forbidden(EditUsers);
        }

        if (!_groups.TryGetValue(id, out var group))
        {
            return RightsErrors.GroupNotFound(id);
        }

        var failed = new List<UserId>();
        foreach (var member in group.Members)
        {
            if (!(await bulk.RunAsync(member, action, parameter, actor, ct).ConfigureAwait(false)).IsSuccess)
            {
                failed.Add(member);
            }
        }

        return failed;
    }

    /// <summary>Saves the next version of a group; when another node saved one first, reads the groups again instead.</summary>
    /// <returns>Whether the group was saved.</returns>
    private async Task<bool> TrySaveAsync(UserGroup group, CancellationToken ct)
    {
        try
        {
            await persistence.SaveGroupAsync(group, ct).ConfigureAwait(false);
        }
        catch (StorageException ex) when (ex.Error.Code.Value == StorageErrors.ConcurrencyConflictCode)
        {
            await LoadAsync(ct).ConfigureAwait(false);
            return false;
        }

        SetCommitted([group], []);
        return true;
    }

    private ValueTask RecordAsync(UserId? actor, UserGroup? before, UserGroup? after) =>
        audit?.GroupChangedAsync(actor, before, after, actor is null ? "directory" : "api") ?? ValueTask.CompletedTask;

    private bool CanEdit(UserId actor) => evaluator.HasPermission(actor, EditUsers, time.GetUtcNow());

    public void Dispose() => _gate.Dispose();
}
