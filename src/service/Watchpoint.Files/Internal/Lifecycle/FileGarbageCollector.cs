using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Watchpoint.Files.Contracts;
using Watchpoint.Files.Internal.Blobs;
using Watchpoint.Files.Internal.Storage;

namespace Watchpoint.Files.Internal.Lifecycle;

/// <summary>
/// Retention and collection (spec FIL §7). It runs on every node at any time: each removal locks its file or blob row, the
/// same rows that a reference or an upload locks, and looks again under the lock.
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
        var (purged, freed) = await PurgeAsync(ct).ConfigureAwait(false);
        await RemoveUploadsAsync(ct).ConfigureAwait(false);
        var (orphans, orphanBytes) = await SweepOrphansAsync(ct).ConfigureAwait(false);
        var report = new GcReport(deleted, purged + orphans, freed + orphanBytes);
        if (report is not { Deleted: 0, Purged: 0 })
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

    private async Task<(int Count, long Bytes)> PurgeAsync(CancellationToken ct)
    {
        var count = 0;
        long bytes = 0;
        (int Taken, int Count, long Bytes) batch;
        do
        {
            batch = await PurgeBatchAsync(ct).ConfigureAwait(false);
            count += batch.Count;
            bytes += batch.Bytes;
        }
        while (batch.Taken >= BatchSize && batch.Count > 0);

        return (count, bytes);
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

    // Each node purges what it stored: only it has the content.
    private async Task<(int Taken, int Count, long Bytes)> PurgeBatchAsync(CancellationToken ct)
    {
        var before = time.GetUtcNow() - PurgeAfter;
        var node = settings.Node.Value;
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var due = await db.Files.Where(f => f.State == (short)FileState.Deleted && f.Node == node && f.DeletedAt < before)
            .Select(f => new { f.Id, f.Sha256 }).Take(BatchSize).ToListAsync(ct).ConfigureAwait(false);
        var count = 0;
        long bytes = 0;
        foreach (var file in due)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            await db.LockBlobAsync(node, file.Sha256, ct).ConfigureAwait(false);
            await db.References.Where(r => r.FileId == file.Id).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            count += await db.Files.Where(f => f.Id == file.Id && f.State == (short)FileState.Deleted)
                .ExecuteDeleteAsync(ct).ConfigureAwait(false);
            if (!await db.Files.AnyAsync(f => f.Sha256 == file.Sha256 && f.State != (short)FileState.Deleted, ct).ConfigureAwait(false))
            {
                bytes += blobs.Delete(file.Sha256);
                await db.ForgetBlobAsync(node, file.Sha256, ct).ConfigureAwait(false);
            }

            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }

        return (due.Count, count, bytes);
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
    }

    // What a crash left between the rename and the row. Old only, and checked again under the blob's lock.
    private async Task<(int Count, long Bytes)> SweepOrphansAsync(CancellationToken ct)
    {
        // As long as a purge waits: a database restored from yesterday's backup still finds what is newer.
        var before = time.GetUtcNow() - PurgeAfter;
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var count = 0;
        long bytes = 0;
        // Asked in groups: most blobs have a row, and there may be very many.
        var total = 0;
        List<string> orphans = [];
        foreach (var group in blobs.Enumerate().Chunk(500))
        {
            total += group.Length;
            var old = group.Where(b => b.Written < before).Select(b => b.Sha256).ToArray();
            var known = await db.Files.Where(f => old.Contains(f.Sha256)).Select(f => f.Sha256).Distinct().ToListAsync(ct).ConfigureAwait(false);
            orphans.AddRange(old.Except(known));
        }

        // So many at once is more likely a mistake than what crashes leave: an operator looks first.
        if (orphans.Count > LargeSweep && orphans.Count * 10 > total && !settings.AllowLargeSweep)
        {
            if (status.Problem != FileStoreStatus.SweepHeld)
            {
                FilesLog.SweepHeld(logger, orphans.Count, total);
            }

            status.Problem = FileStoreStatus.SweepHeld;
            return (0, 0);
        }

        if (status.Problem == FileStoreStatus.SweepHeld)
        {
            status.Problem = null;
        }

        foreach (var sha256 in orphans)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            await db.LockBlobAsync(settings.Node.Value, sha256, ct).ConfigureAwait(false);
            if (!await db.Files.AnyAsync(f => f.Sha256 == sha256, ct).ConfigureAwait(false))
            {
                bytes += blobs.Delete(sha256);
                await db.ForgetBlobAsync(settings.Node.Value, sha256, ct).ConfigureAwait(false);
                count++;
            }

            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }

        return (count, bytes);
    }
}

/// <summary>What one collection did.</summary>
internal sealed record GcReport(int Deleted, int Purged, long FreedBytes);
