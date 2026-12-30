using System.Data.Common;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Configuration.Internal.Publish;

/// <summary>A published version as stored (<c>wp_config.versions</c> + <c>version_entries</c>, spec CFG §7.1 step 5, §11).</summary>
/// <param name="Version">The version row.</param>
/// <param name="ChangeSet">The change set it applied.</param>
/// <param name="Entries">What was applied, documents before and after.</param>
/// <param name="Inverse">The entries that undo it (rollback, §7.3).</param>
/// <param name="Diff">The diff (§7.4).</param>
internal sealed record VersionRecord(ConfigVersion Version, ChangeSetId ChangeSet, IReadOnlyList<AppliedEntry> Entries, IReadOnlyList<DraftEntry> Inverse,
    IReadOnlyList<DiffEntry> Diff);

/// <summary>The versions in the configuration database, and the publish transaction.</summary>
internal interface IPublishStore
{
    /// <summary>
    /// Opens the configuration database connection, takes the publish lock (one publish at a time per site) and begins the transaction. The lock
    /// belongs to the connection: it is held until the transaction is disposed, also after the commit, and ends with the node.
    /// </summary>
    Task<IPublishTransaction> BeginAsync(CancellationToken ct);

    /// <summary>Like <see cref="BeginAsync"/>, without waiting: <see langword="null"/> when somebody is publishing.</summary>
    Task<IPublishTransaction?> TryBeginAsync(CancellationToken ct);

    /// <summary>The version a draft became, or <see langword="null"/>.</summary>
    Task<VersionRecord?> OfDraftAsync(DraftId draft, CancellationToken ct);

    /// <summary>Whether a draft became a version.</summary>
    Task<bool> HasVersionAsync(DraftId draft, CancellationToken ct);

    Task<VersionRecord?> GetAsync(long version, CancellationToken ct);

    /// <summary>Versions matching <paramref name="query"/>, newest first.</summary>
    Task<IReadOnlyList<ConfigVersion>> ListAsync(VersionQuery query, int skip, int take, CancellationToken ct);

    /// <summary>The versions after <paramref name="version"/>, newest first.</summary>
    Task<IReadOnlyList<VersionRecord>> AfterAsync(long version, CancellationToken ct);

    /// <summary>The last applied entry of an object at or before <paramref name="version"/>.</summary>
    Task<AppliedEntry?> ObjectAtAsync(ConfigObjectRef obj, long version, CancellationToken ct);

    /// <summary>The last applied entry of each of the objects; one that was never published is absent.</summary>
    Task<IReadOnlyList<AppliedEntry>> LastAsync(IReadOnlyCollection<ConfigObjectRef> objects, CancellationToken ct);

    /// <summary>The applied entry that gave an object the version <paramref name="objectVersion"/> (the base of a three-way merge, §8).</summary>
    Task<AppliedEntry?> RevisionAsync(ConfigObjectRef obj, long objectVersion, CancellationToken ct);
}

/// <summary>A publish transaction, holding the publish lock until it is disposed.</summary>
internal interface IPublishTransaction : IAsyncDisposable
{
    DbConnection Connection { get; }

    DbTransaction Transaction { get; }

    /// <summary>The next version number (inside the lock).</summary>
    Task<long> NextVersionAsync(CancellationToken ct);

    Task WriteAsync(VersionRecord record, CancellationToken ct);

    Task CommitAsync(CancellationToken ct);

    /// <summary>Undoes everything written; the lock is still held.</summary>
    Task RollbackAsync();

    /// <summary>Undoes everything written and begins a new transaction under the same lock.</summary>
    Task BeginAgainAsync(CancellationToken ct);
}
