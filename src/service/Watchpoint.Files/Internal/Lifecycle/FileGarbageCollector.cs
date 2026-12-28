using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Watchpoint.Files.Contracts;
using Watchpoint.Files.Internal.Blobs;
using Watchpoint.Files.Internal.Storage;

namespace Watchpoint.Files.Internal.Lifecycle;

/// <summary>
/// Retention and collection (spec FIL §7). It runs on every node at any time: each removal locks its file or blob row, the
/// same rows that a reference or an upload locks, and looks again under the lock. Content goes on every node that has it, by orders in the database
/// (<c>blobs.purge_at</c>).
/// </summary>
internal sealed class FileGarbageCollector(IDbContextFactory<FilesDbContext> factory, LocalBlobStore blobs, FilesSettings settings,
    StoreIdentity identity, FileStoreStatus status, TimeProvider time, ILogger<FileGarbageCollector> logger)
{
    /// <summary>How long a deleted file keeps its row and its content.</summary>
    public static readonly TimeSpan PurgeAfter = TimeSpan.FromDays(7);

    private const int LargeSweep = 1000;

    /// <summary>How many files one query takes; a pass asks again until none is left.</summary>
    internal int BatchSize { get; set; } = 1000;

    public async Task<GcReport> RunAsync(CancellationToken ct)
    {
        if (!await identity.CheckAsync(ct).ConfigureAwait(false))
        {
            return new GcReport(0, 0, 0);
        }

        var deleted = await SoftDeleteAsync(ct).ConfigureAwait(false);
        var purged = await PurgeAsync(ct).ConfigureAwait(false);
        var freed = await CarryOutOrdersAsync(ct).ConfigureAwait(false);
        await RemoveUploadsAsync(ct).ConfigureAwait(false);
        var (unknown, unknownBytes) = await SweepUnknownAsync(ct).ConfigureAwait(false);
        var report = new GcReport(deleted, purged + unknown, freed + unknownBytes);
        if (report != new GcReport(0, 0, 0))
        {
            FilesLog.Collected(logger, report.Deleted, report.Purged, report.FreedBytes);
        }

        return report;
    }

    // Retention removes referenced files too; a file without retention goes when it has had no reference for the grace.
    private static IQueryable<FileRecord> Due(FilesDbContext db, DateTimeOffset now, DateTimeOffset unused) =>
        db.Files.Where(f => f.State != (short)FileState.Deleted
            && (f.ExpiresAt <= now
                || (f.ExpiresAt == null && !f.IntegrityFailed && f.CreatedAt < unused && (f.ReleasedAt == null || f.ReleasedAt < unused)
                    && !db.References.Any(r => r.FileId == f.Id))));

    // Batch after batch, so that a site with many files does not fall behind; a batch that changes nothing ends the pass.
    private async Task<int> SoftDeleteAsync(CancellationToken ct)
    {
        var deleted = 0;
        (int Taken, int Deleted) batch;
        do
        {
            batch = await SoftDeleteBatchAsync(ct).ConfigureAwait(false);
            deleted += batch.Deleted;
        }
        while (batch.Taken >= BatchSize && batch.Deleted > 0);

        return deleted;
    }

    private async Task<int> PurgeAsync(CancellationToken ct)
    {
        var count = 0;
        (int Taken, int Count) batch;
        do
        {
            batch = await PurgeBatchAsync(ct).ConfigureAwait(false);
            count += batch.Count;
        }
        while (batch.Taken >= BatchSize && batch.Count > 0);

        return count;
    }

    private async Task<(int Taken, int Deleted)> SoftDeleteBatchAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var unused = now - settings.UnreferencedGrace;
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var due = await Due(db, now, unused).Select(f => f.Id).Take(BatchSize).ToListAsync(ct).ConfigureAwait(false);
        var deleted = 0;
        foreach (var id in due)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            await db.Files.Where(f => f.Id == id)
                .ExecuteUpdateAsync(s => s.SetProperty(f => f.Revision, f => f.Revision + 1), ct).ConfigureAwait(false);

            // A second statement: it sees what was committed while the first waited for the lock.
            if (await Due(db, now, unused).AnyAsync(f => f.Id == id, ct).ConfigureAwait(false))
            {
                await db.Files.Where(f => f.Id == id).ExecuteUpdateAsync(
                    s => s.SetProperty(f => f.State, (short)FileState.Deleted).SetProperty(f => f.DeletedAt, now), ct).ConfigureAwait(false);
                deleted++;
            }

            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }

        return (due.Count, deleted);
    }

    // Any node purges any file, also of a node that is gone; the content goes by an order to each node that has it.
    private async Task<(int Taken, int Count)> PurgeBatchAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var before = now - PurgeAfter;
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var due = await db.Files.Where(f => f.State == (short)FileState.Deleted && f.DeletedAt < before)
            .Select(f => new { f.Id, f.Sha256, f.Node }).Take(BatchSize).ToListAsync(ct).ConfigureAwait(false);
        var count = 0;
        foreach (var file in due)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

            // None when another node was faster.
            var removed = await db.Files.Where(f => f.Id == file.Id && f.State == (short)FileState.Deleted).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            if (removed > 0)
            {
                await db.References.Where(r => r.FileId == file.Id).ExecuteDeleteAsync(ct).ConfigureAwait(false);
                if (!await InUse(db, file.Sha256).AnyAsync(ct).ConfigureAwait(false))
                {
                    await db.OrderPurgeAsync(file.Node, file.Sha256, now, ct).ConfigureAwait(false);
                }
            }

            await transaction.CommitAsync(ct).ConfigureAwait(false);
            count += removed;
        }

        return (due.Count, count);
    }

    // The orders to this node, also those from while it was away. Content that a file has again meanwhile stays.
    private async Task<long> CarryOutOrdersAsync(CancellationToken ct)
    {
        var node = settings.Node.Value;
        var now = time.GetUtcNow();
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        long bytes = 0;
        List<string> stay = [];
        List<string> orders;
        do
        {
            orders = await db.Blobs.Where(b => b.Node == node && b.PurgeAt <= now && !stay.Contains(b.Sha256))
                .OrderBy(b => b.Sha256).Select(b => b.Sha256).Take(BatchSize).ToListAsync(ct).ConfigureAwait(false);
            foreach (var sha256 in orders)
            {
                if (await RemoveAsync(db, sha256, InUse(db, sha256), ct).ConfigureAwait(false) is { } freed)
                {
                    bytes += freed;
                }
                else
                {
                    stay.Add(sha256);
                }
            }
        }
        while (orders.Count >= BatchSize);

        return bytes;
    }

    private static IQueryable<FileRecord> InUse(FilesDbContext db, string sha256) =>
        db.Files.Where(f => f.Sha256 == sha256 && f.State != (short)FileState.Deleted);

    /// <summary>Removes content from the disk under the lock of its blob, unless <paramref name="users"/> has a file.</summary>
    /// <returns>The bytes freed; <see langword="null"/> when it stays.</returns>
    private async Task<long?> RemoveAsync(FilesDbContext db, string sha256, IQueryable<FileRecord> users, CancellationToken ct)
    {
        var node = settings.Node.Value;
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await db.LockBlobAsync(node, sha256, ct).ConfigureAwait(false);
        long? bytes = null;
        if (await users.AnyAsync(ct).ConfigureAwait(false))
        {
            await db.Blobs.Where(b => b.Node == node && b.Sha256 == sha256).ExecuteUpdateAsync(
                s => s.SetProperty(b => b.PurgeAt, (DateTimeOffset?)null).SetProperty(b => b.UnknownSince, (DateTimeOffset?)null), ct).ConfigureAwait(false);
        }
        else
        {
            try
            {
                bytes = blobs.Delete(sha256);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Windows does not remove a file that is being read: the next pass does. One file does not hold up the others.
                FilesLog.NotRemoved(logger, sha256, ex.Message);
                return null;
            }

            await db.RemovedBlobAsync(node, sha256, ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return bytes;
    }

    // Upload sessions that expired, and assembled files that lost their session.
    private async Task RemoveUploadsAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var node = settings.Node.Value;
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.Uploads.Where(u => u.ExpiresAt <= now && u.Node == node).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        foreach (var (session, written) in blobs.EnumerateUploads())
        {
            if (written < now - TimeSpan.FromHours(1) && !await db.Uploads.AnyAsync(u => u.Id == session, ct).ConfigureAwait(false))
            {
                blobs.DeleteUpload(session);
            }
        }

        // Pieces of content that this node does not ask for any more.
        foreach (var sha256 in blobs.EnumeratePieces())
        {
            if (!await db.Blobs.AnyAsync(b => b.Node == node && b.Sha256 == sha256 && b.WantedAt != null, ct).ConfigureAwait(false))
            {
                blobs.DeletePieces(sha256);
            }
        }
    }

    // Content that no file knows, not even a deleted one: a crash left it between the rename and the row, or the database is older than the disk. Never
    // removed at once: seven days from the day it was first found, whatever its own age, and looked at again under the lock.
    private async Task<(int Count, long Bytes)> SweepUnknownAsync(CancellationToken ct)
    {
        var node = settings.Node.Value;
        var now = time.GetUtcNow();
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var since = await db.Blobs.Where(b => b.Node == node && b.UnknownSince != null)
            .ToDictionaryAsync(b => b.Sha256, b => b.UnknownSince!.Value, StringComparer.Ordinal, ct).ConfigureAwait(false);

        // Asked in groups: most blobs have a row, and there may be very many.
        var total = 0;
        HashSet<string> unknown = new(StringComparer.Ordinal);
        foreach (var group in blobs.Enumerate().Chunk(500))
        {
            total += group.Length;
            var known = await db.Files.Where(f => group.Contains(f.Sha256)).Select(f => f.Sha256).Distinct().ToListAsync(ct).ConfigureAwait(false);

            // What has an order goes by it, also when it could not be removed yet.
            var ordered = await db.Blobs.Where(b => b.Node == node && b.PurgeAt != null && group.Contains(b.Sha256)).Select(b => b.Sha256).ToListAsync(ct).ConfigureAwait(false);
            unknown.UnionWith(group.Except(known, StringComparer.Ordinal).Except(ordered, StringComparer.Ordinal));
        }

        // Known again, or not on the disk any more.
        foreach (var group in since.Keys.Where(s => !unknown.Contains(s)).Chunk(500))
        {
            await db.Blobs.Where(b => b.Node == node && group.Contains(b.Sha256))
                .ExecuteUpdateAsync(s => s.SetProperty(b => b.UnknownSince, (DateTimeOffset?)null), ct).ConfigureAwait(false);
        }

        await NoteUnknownAsync(db, [.. unknown.Where(s => !since.ContainsKey(s))], now, ct).ConfigureAwait(false);
        var due = unknown.Where(s => since.TryGetValue(s, out var found) && found <= now - PurgeAfter).ToList();

        // So many at once is more likely a mistake than what crashes leave: an operator looks first.
        if (due.Count > LargeSweep && due.Count * 10 > total && !settings.AllowLargeSweep)
        {
            if (status.Problem != FileStoreStatus.SweepHeld)
            {
                FilesLog.SweepHeld(logger, due.Count, total);
            }

            status.Problem = FileStoreStatus.SweepHeld;
            return (0, 0);
        }

        if (status.Problem == FileStoreStatus.SweepHeld)
        {
            status.Problem = null;
        }

        var count = 0;
        long bytes = 0;
        foreach (var sha256 in due)
        {
            if (await RemoveAsync(db, sha256, db.Files.Where(f => f.Sha256 == sha256), ct).ConfigureAwait(false) is { } freed)
            {
                count++;
                bytes += freed;
            }
        }

        return (count, bytes);
    }

    private async Task NoteUnknownAsync(FilesDbContext db, List<string> found, DateTimeOffset now, CancellationToken ct)
    {
        var node = settings.Node.Value;
        var noted = 0;
        foreach (var sha256 in found)
        {
            // An upload holds the lock from the rename to the row: after it the file is there.
            await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            await db.LockBlobAsync(node, sha256, ct).ConfigureAwait(false);
            if (!await db.Files.AnyAsync(f => f.Sha256 == sha256, ct).ConfigureAwait(false))
            {
                noted += await db.Blobs.Where(b => b.Node == node && b.Sha256 == sha256)
                    .ExecuteUpdateAsync(s => s.SetProperty(b => b.UnknownSince, now), ct).ConfigureAwait(false);
            }

            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }

        if (noted > 0)
        {
            FilesLog.UnknownFound(logger, noted, now + PurgeAfter);
        }
    }
}

/// <summary>What one collection did.</summary>
internal sealed record GcReport(int Deleted, int Purged, long FreedBytes);
