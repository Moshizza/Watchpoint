using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Watchpoint.Files.Internal.Storage;

/// <summary>
/// Row locks that serialise the nodes of a cluster: a row is created if absent, then updated, which PostgreSQL (and
/// SQLite) hold until the transaction ends. Take the category before the blob.
/// </summary>
internal static class FilesLocks
{
    public static async Task LockCategoryAsync(this FilesDbContext db, string category, CancellationToken ct)
    {
        var sql = $"INSERT INTO {Table<CategoryUsageRecord>(db)} (category, revision) VALUES ({{0}}, 0) ON CONFLICT DO NOTHING";
        await db.Database.ExecuteSqlRawAsync(sql, [category], ct).ConfigureAwait(false);
        await db.Categories.Where(c => c.Category == category)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.Revision, c => c.Revision + 1), ct).ConfigureAwait(false);
    }

    public static async Task LockBlobAsync(this FilesDbContext db, Guid node, string sha256, CancellationToken ct)
    {
        var sql = $"INSERT INTO {Table<BlobRecord>(db)} (node_id, sha256, revision) VALUES ({{0}}, {{1}}, 0) ON CONFLICT DO NOTHING";
        await db.Database.ExecuteSqlRawAsync(sql, [node, sha256], ct).ConfigureAwait(false);
        await db.Blobs.Where(b => b.Node == node && b.Sha256 == sha256)
            .ExecuteUpdateAsync(s => s.SetProperty(b => b.Revision, b => b.Revision + 1), ct).ConfigureAwait(false);
    }

    /// <summary>The node has this content, and its hash was right. Under <see cref="LockBlobAsync"/>.</summary>
    public static Task HaveBlobAsync(this FilesDbContext db, Guid node, string sha256, DateTimeOffset now, CancellationToken ct) =>
        db.Blobs.Where(b => b.Node == node && b.Sha256 == sha256).ExecuteUpdateAsync(
            s => s.SetProperty(b => b.StoredAt, now).SetProperty(b => b.WantedAt, (DateTimeOffset?)null)
                .SetProperty(b => b.PurgeAt, (DateTimeOffset?)null).SetProperty(b => b.UnknownSince, (DateTimeOffset?)null)
                .SetProperty(b => b.WantedPiece, 0).SetProperty(b => b.CameWrong, false), ct);

    /// <summary>The content is off the disk of the node, and nothing is left to do with it. Under <see cref="LockBlobAsync"/>.</summary>
    public static Task RemovedBlobAsync(this FilesDbContext db, Guid node, string sha256, CancellationToken ct) =>
        db.Blobs.Where(b => b.Node == node && b.Sha256 == sha256).ExecuteUpdateAsync(
            s => s.SetProperty(b => b.StoredAt, (DateTimeOffset?)null).SetProperty(b => b.WantedAt, (DateTimeOffset?)null)
                .SetProperty(b => b.PurgeAt, (DateTimeOffset?)null).SetProperty(b => b.UnknownSince, (DateTimeOffset?)null)
                .SetProperty(b => b.WantedPiece, 0).SetProperty(b => b.CameWrong, false), ct);

    /// <summary>
    /// Orders every node that has or had this content to remove it from <paramref name="due"/> on; <paramref name="stored"/> stored a file with it. One node
    /// after the other in one order, so that two that do this never wait for each other. An order given earlier stays.
    /// </summary>
    public static async Task OrderPurgeAsync(this FilesDbContext db, Guid stored, string sha256, DateTimeOffset due, CancellationToken ct)
    {
        // By node, as the key begins with it.
        var all = await db.Stores.Select(s => s.Node).ToListAsync(ct).ConfigureAwait(false);
        var nodes = await db.Blobs.Where(b => all.Contains(b.Node) && b.Sha256 == sha256 && (b.StoredAt != null || b.WantedAt != null || b.UnknownSince != null))
            .Select(b => b.Node).ToListAsync(ct).ConfigureAwait(false);
        foreach (var node in nodes.Append(stored).Distinct().Order())
        {
            await db.LockBlobAsync(node, sha256, ct).ConfigureAwait(false);
            await db.Blobs.Where(b => b.Node == node && b.Sha256 == sha256 && (b.PurgeAt == null || b.PurgeAt > due))
                .ExecuteUpdateAsync(s => s.SetProperty(b => b.PurgeAt, due), ct).ConfigureAwait(false);
        }
    }

    /// <summary>The node does not have this content and does not ask for it; an order to remove it stays.</summary>
    public static Task ForgetBlobAsync(this FilesDbContext db, Guid node, string sha256, CancellationToken ct) =>
        SetBlobAsync(db, node, sha256, null, null, ct);

    /// <summary>The node asks the others for this content.</summary>
    public static async Task WantBlobAsync(this FilesDbContext db, Guid node, string sha256, DateTimeOffset now, CancellationToken ct)
    {
        await db.LockBlobAsync(node, sha256, ct).ConfigureAwait(false);
        await SetBlobAsync(db, node, sha256, null, now, ct).ConfigureAwait(false);
    }

    /// <summary>The same, unless the node got it meanwhile, for example with an upload.</summary>
    public static async Task WantMissingBlobAsync(this FilesDbContext db, Guid node, string sha256, DateTimeOffset since, CancellationToken ct)
    {
        await db.LockBlobAsync(node, sha256, ct).ConfigureAwait(false);
        await db.Blobs.Where(b => b.Node == node && b.Sha256 == sha256 && b.StoredAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(b => b.WantedAt, since), ct).ConfigureAwait(false);
    }

    private static Task<int> SetBlobAsync(FilesDbContext db, Guid node, string sha256, DateTimeOffset? stored, DateTimeOffset? wanted, CancellationToken ct) =>
        db.Blobs.Where(b => b.Node == node && b.Sha256 == sha256)
            .ExecuteUpdateAsync(s => s.SetProperty(b => b.StoredAt, stored).SetProperty(b => b.WantedAt, wanted), ct);

    /// <summary>Locks a file that is not deleted.</summary>
    public static async Task<bool> TryLockFileAsync(this FilesDbContext db, Guid id, CancellationToken ct) =>
        await db.Files.Where(f => f.Id == id && f.State == (short)Contracts.FileState.Available)
            .ExecuteUpdateAsync(s => s.SetProperty(f => f.Revision, f => f.Revision + 1), ct).ConfigureAwait(false) == 1;

    private static string Table<T>(FilesDbContext db)
    {
        var entity = db.Model.FindEntityType(typeof(T))!;
        // The provider's quoting: SQLite ignores the schema.
        return db.GetService<ISqlGenerationHelper>().DelimitIdentifier(entity.GetTableName()!, entity.GetSchema());
    }
}
