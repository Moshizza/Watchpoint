using Watchpoint.Kernel.Ids;
using Watchpoint.Rights.Contracts;
using Watchpoint.Rights.Internal.Copy;

namespace Watchpoint.Rights.Internal.Storage;

/// <summary>Persistence port of the rights module (tables of spec RGT §11).</summary>
internal interface IRightsPersistence
{
    Task<IReadOnlyList<RightGrant>> LoadGrantsAsync(CancellationToken ct);

    Task SaveGrantsAsync(UserId user, IReadOnlyList<RightGrant> grants, CancellationToken ct);

    /// <summary>Writes the grants of a user in a transaction of the configuration database owned by the caller (CFG publish).</summary>
    Task SaveGrantsAsync(UserId user, IReadOnlyList<RightGrant> grants, System.Data.Common.DbConnection connection, System.Data.Common.DbTransaction transaction,
        CancellationToken ct);

    Task<IReadOnlyList<UserGroup>> LoadGroupsAsync(CancellationToken ct);

    Task SaveGroupAsync(UserGroup group, CancellationToken ct);

    Task DeleteGroupAsync(UserGroupId id, CancellationToken ct);

    /// <summary>Writes and deletes groups in a transaction of the configuration database owned by the caller (CFG publish).</summary>
    Task SaveGroupsAsync(IReadOnlyList<UserGroup> groups, IReadOnlyList<UserGroupId> deleted, System.Data.Common.DbConnection connection,
        System.Data.Common.DbTransaction transaction, CancellationToken ct);

    Task<IReadOnlyList<StoredOperation>> LoadOperationsAsync(CancellationToken ct);

    Task SaveOperationAsync(StoredOperation operation, CancellationToken ct);
}

/// <summary>Non-persistent implementation (tests, single-process use).</summary>
internal sealed class InMemoryRightsPersistence : IRightsPersistence
{
    private readonly Dictionary<UserId, IReadOnlyList<RightGrant>> _grants = [];
    private readonly Dictionary<UserGroupId, UserGroup> _groups = [];
    private readonly Dictionary<Guid, StoredOperation> _operations = [];

    public Task<IReadOnlyList<RightGrant>> LoadGrantsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<RightGrant>>([.. _grants.Values.SelectMany(x => x)]);

    public Task SaveGrantsAsync(UserId user, IReadOnlyList<RightGrant> grants, CancellationToken ct)
    {
        _grants[user] = grants;
        return Task.CompletedTask;
    }

    public Task SaveGrantsAsync(UserId user, IReadOnlyList<RightGrant> grants, System.Data.Common.DbConnection connection, System.Data.Common.DbTransaction transaction,
        CancellationToken ct) => SaveGrantsAsync(user, grants, ct);

    public Task<IReadOnlyList<UserGroup>> LoadGroupsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<UserGroup>>([.. _groups.Values]);

    public Task SaveGroupAsync(UserGroup group, CancellationToken ct)
    {
        _groups[group.Id] = group;
        return Task.CompletedTask;
    }

    public Task DeleteGroupAsync(UserGroupId id, CancellationToken ct)
    {
        _groups.Remove(id);
        return Task.CompletedTask;
    }

    public Task SaveGroupsAsync(IReadOnlyList<UserGroup> groups, IReadOnlyList<UserGroupId> deleted, System.Data.Common.DbConnection connection,
        System.Data.Common.DbTransaction transaction, CancellationToken ct)
    {
        foreach (var group in groups)
        {
            _groups[group.Id] = group;
        }

        foreach (var id in deleted)
        {
            _groups.Remove(id);
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<StoredOperation>> LoadOperationsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<StoredOperation>>([.. _operations.Values]);

    public Task SaveOperationAsync(StoredOperation operation, CancellationToken ct)
    {
        _operations[operation.Operation.Id] = operation;
        return Task.CompletedTask;
    }
}
