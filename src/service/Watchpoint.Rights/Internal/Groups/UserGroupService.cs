using System.Collections.Concurrent;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Rights.Contracts;
using Watchpoint.Rights.Internal.Storage;

namespace Watchpoint.Rights.Internal.Groups;

/// <summary>User groups: organisation only, no rights (spec RGT §7).</summary>
internal sealed class UserGroupService(IRightsPersistence persistence, IRightsEvaluator evaluator, IUserBulkActions bulk, TimeProvider time) : IUserGroupService
{
    private static readonly PermissionCode EditUsers = PermissionCode.FromTrusted("config.users.edit");
    private readonly ConcurrentDictionary<UserGroupId, UserGroup> _groups = new();

    public async Task LoadAsync(CancellationToken ct)
    {
        _groups.Clear();
        foreach (var g in await persistence.LoadGroupsAsync(ct).ConfigureAwait(false))
        {
            _groups[g.Id] = g;
        }
    }

    public Result<UserGroup> Get(UserGroupId id) => _groups.TryGetValue(id, out var g) ? g : RightsErrors.GroupNotFound(id);

    public IReadOnlyList<UserGroup> List() => [.. _groups.Values.OrderBy(g => g.Name.Default, StringComparer.Ordinal)];

    public async Task<Result<UserGroup>> CreateAsync(LocalizedName name, string? description, IReadOnlyList<UserId> members, IReadOnlyList<UserId> managers, UserId actor, CancellationToken ct)
    {
        if (!CanEdit(actor))
        {
            return CommonErrors.Forbidden(EditUsers);
        }

        var group = new UserGroup(UserGroupId.New(), name, description, [.. members.Distinct()], [.. managers.Distinct()], 1);
        await persistence.SaveGroupAsync(group, ct).ConfigureAwait(false);
        _groups[group.Id] = group;
        return group;
    }

    public async Task<Result<UserGroup>> UpdateAsync(UserGroupId id, UserGroupUpdate update, long expectedVersion, UserId actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(update);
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
        await persistence.SaveGroupAsync(updated, ct).ConfigureAwait(false);
        _groups[id] = updated;
        return updated;
    }

    /// <summary>
    /// Directory mappings (IDN §8): adds the user to <paramref name="add"/> and removes them from <paramref name="remove"/>.
    /// A system change made at sign-in, so no actor check; unknown groups (deleted since the mapping was written) are skipped.
    /// </summary>
    /// <returns>The groups that did not exist.</returns>
    public async Task<IReadOnlyList<UserGroupId>> SetDirectoryMembershipAsync(UserId user, IReadOnlyList<UserGroupId> add, IReadOnlyList<UserGroupId> remove, CancellationToken ct)
    {
        var missing = new List<UserGroupId>();
        foreach (var (id, member) in add.Select(g => (g, true)).Concat(remove.Where(g => !add.Contains(g)).Select(g => (g, false))))
        {
            while (true)
            {
                if (!_groups.TryGetValue(id, out var group))
                {
                    missing.Add(id);
                    break;
                }

                if (group.Members.Contains(user) == member)
                {
                    break;
                }

                var updated = group with
                {
                    Members = member ? [.. group.Members, user] : [.. group.Members.Where(m => m != user)],
                    Version = group.Version + 1,
                };
                if (_groups.TryUpdate(id, updated, group))
                {
                    await persistence.SaveGroupAsync(updated, ct).ConfigureAwait(false);
                    break;
                }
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

        if (!_groups.TryRemove(id, out _))
        {
            return RightsErrors.GroupNotFound(id);
        }

        await persistence.DeleteGroupAsync(id, ct).ConfigureAwait(false);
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

    private bool CanEdit(UserId actor) => evaluator.HasPermission(actor, EditUsers, time.GetUtcNow());
}
