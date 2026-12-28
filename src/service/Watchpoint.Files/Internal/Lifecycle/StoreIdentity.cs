using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Watchpoint.Files.Internal.Blobs;
using Watchpoint.Files.Internal.Storage;

namespace Watchpoint.Files.Internal.Lifecycle;

/// <summary>
/// One random id in the file directory and in the database (spec FIL §7). Nothing is removed or set aside unless both say the
/// same: a fresh or wrong database, or a disk that is not mounted, must not cost a file.
/// </summary>
internal sealed class StoreIdentity(IDbContextFactory<FilesDbContext> factory, LocalBlobStore blobs, FilesSettings settings,
    FileStoreStatus status, ILogger<StoreIdentity> logger)
{
    private const string Marker = "store-id";

    /// <summary>The id both said last; another one is another directory.</summary>
    public string? Current { get; private set; }

    public async Task<bool> CheckAsync(CancellationToken ct)
    {
        var node = settings.Node.Value;
        var path = Path.Combine(blobs.Root, Marker);
        var onDisk = File.Exists(path) ? (await File.ReadAllTextAsync(path, ct).ConfigureAwait(false)).Trim() : null;
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var recorded = (await db.Stores.SingleOrDefaultAsync(s => s.Node == node, ct).ConfigureAwait(false))?.StoreId.ToString("D");
        if (onDisk is not null && onDisk == recorded)
        {
            return Trusted(recorded);
        }

        var adopt = (onDisk ?? "none") + ":" + (recorded ?? "none");

        // With no blob and no row of this node there is nothing to lose: the first start.
        var empty = !blobs.Enumerate().Any() && !await db.Files.AnyAsync(f => f.Node == node, ct).ConfigureAwait(false);
        if (!empty && settings.AdoptStore != adopt)
        {
            if (status.AdoptValue != adopt)
            {
                FilesLog.NotThisDatabase(logger, blobs.Root, adopt);
            }

            (status.Problem, status.AdoptValue) = (FileStoreStatus.NotThisDatabase, adopt);
            return false;
        }

        // A new id each time, so that a setting left behind adopts nothing twice.
        var id = Guid.NewGuid();
        await db.Stores.Where(s => s.Node == node).ExecuteDeleteAsync(ct).ConfigureAwait(false);

        // Another directory: what it holds is looked at anew.
        await db.Blobs.Where(b => b.Node == node).ExecuteUpdateAsync(
            s => s.SetProperty(b => b.StoredAt, (DateTimeOffset?)null).SetProperty(b => b.WantedAt, (DateTimeOffset?)null)
                .SetProperty(b => b.UnknownSince, (DateTimeOffset?)null), ct).ConfigureAwait(false);
        db.Stores.Add(new StoreRecord { Node = node, StoreId = id });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        Directory.CreateDirectory(blobs.Root);
        await File.WriteAllTextAsync(path + ".new", id.ToString("D"), ct).ConfigureAwait(false);
        File.Move(path + ".new", path, overwrite: true);
        return Trusted(id.ToString("D"));
    }

    private bool Trusted(string id)
    {
        Current = id;
        if (status.Problem == FileStoreStatus.NotThisDatabase)
        {
            (status.Problem, status.AdoptValue) = (null, null);
        }

        return true;
    }
}
