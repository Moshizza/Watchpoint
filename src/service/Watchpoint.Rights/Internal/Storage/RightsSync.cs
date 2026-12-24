using System.Data.Common;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Rights.Internal.Copy;
using Watchpoint.Rights.Internal.Groups;

namespace Watchpoint.Rights.Internal.Storage;

/// <summary>
/// Keeps the rights in memory equal to <c>wp_rights</c> (spec RGT §11.1). Every transaction that writes there raises the revision
/// row; a node of a cluster compares it every <see cref="ReadInterval"/> and reads everything again when another node wrote.
/// </summary>
internal sealed class RightsSync(GrantStore grants, UserGroupService groups, RightsCopyService copies, IRightsPersistence persistence, TimeProvider clock,
    IWorkOwnership? ownership = null)
{
    /// <summary>How often a node of a cluster looks for changes of the others.</summary>
    public static readonly TimeSpan ReadInterval = TimeSpan.FromSeconds(2);

    /// <summary>After this time without a read a node cannot vouch for a right any more (<see cref="MayMissChanges"/>).</summary>
    public static readonly TimeSpan UnconfirmedAfter = TimeSpan.FromSeconds(60);

    private long _revision;
    private long _lastRead;
    private volatile bool _loaded;

    /// <summary>Whether the rights were read once.</summary>
    public bool IsLoaded => _loaded;

    /// <summary>Whether other nodes write rights too.</summary>
    public bool HasOtherNodes => ownership is { IsClustered: true };

    /// <summary>Whether a right may have been taken away elsewhere without this node knowing: only the operation side stays open then.</summary>
    public bool MayMissChanges => HasOtherNodes && _loaded && clock.GetElapsedTime(Interlocked.Read(ref _lastRead)) > UnconfirmedAfter;

    /// <summary>Reads everything, the first time without telling anyone; later only when the revision moved.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task ReadAsync(CancellationToken ct)
    {
        // The time and the revision first: what is written during the read is read again next time.
        var started = clock.GetTimestamp();
        var revision = await persistence.RevisionAsync(ct).ConfigureAwait(false);
        if (!_loaded)
        {
            await grants.LoadAsync(ct).ConfigureAwait(false);
            await groups.LoadAsync(ct).ConfigureAwait(false);
            await copies.LoadAsync(ct).ConfigureAwait(false);
        }
        else if (revision != Interlocked.Read(ref _revision))
        {
            // Rights first: they decide what is still allowed. The leases keep a write of this node from being undone by what was read before it.
            using (await grants.LockAsync(ct).ConfigureAwait(false))
            {
                await grants.ReloadAllAsync(ct).ConfigureAwait(false);
            }

            using (await groups.LockAsync(ct).ConfigureAwait(false))
            {
                await groups.LoadAsync(ct).ConfigureAwait(false);
            }

            await copies.LoadAsync(ct).ConfigureAwait(false);
        }

        Interlocked.Exchange(ref _revision, revision);
        Interlocked.Exchange(ref _lastRead, started);
        _loaded = true;
    }

    /// <summary>
    /// Begins the rights part of a publish: from here on no other node can write rights until the transaction ends, and this node
    /// knows what they wrote before. The caller holds the leases of the groups and the grants.
    /// </summary>
    /// <param name="connection">The connection of the publish.</param>
    /// <param name="transaction">Its transaction.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task HoldAsync(DbConnection connection, DbTransaction transaction, CancellationToken ct)
    {
        var before = await persistence.RaiseAsync(connection, transaction, ct).ConfigureAwait(false) - 1;
        if (HasOtherNodes && before != Interlocked.Read(ref _revision))
        {
            await groups.LoadAsync(ct).ConfigureAwait(false);
            await grants.ReloadAllAsync(ct).ConfigureAwait(false);
        }
    }
}
