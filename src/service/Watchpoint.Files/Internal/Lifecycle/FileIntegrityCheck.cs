using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Watchpoint.Files.Contracts;
using Watchpoint.Files.Internal.Blobs;
using Watchpoint.Files.Internal.Storage;

namespace Watchpoint.Files.Internal.Lifecycle;

/// <summary>
/// Re-hashes a sample of what this node has, whichever node stored the file (spec FIL §7): 1 % of the bytes, at most 10 GB, at least one. A damaged blob
/// comes back from another node; only when none has a good copy its files are quarantined.
/// </summary>
internal sealed class FileIntegrityCheck(IDbContextFactory<FilesDbContext> factory, LocalBlobStore blobs, IFileReplicator replicator,
    FilesSettings settings, StoreIdentity identity, FileStoreStatus status, TimeProvider time, ILogger<FileIntegrityCheck> logger, IFileTransport? transport = null)
{
    private const long MaxSampleBytes = 10L * 1024 * 1024 * 1024;

    /// <summary>Opens a blob to read it, or <see langword="null"/> when it is not there.</summary>
    internal Func<string, Stream?> Open { get; set; } = blobs.TryOpen;

    /// <summary>Called before damaged content is set aside; for tests.</summary>
    internal Func<Task> SettingAside { get; set; } = () => Task.CompletedTask;

    /// <returns>The blobs found damaged.</returns>
    public async Task<int> RunAsync(CancellationToken ct)
    {
        if (!await identity.CheckAsync(ct).ConfigureAwait(false))
        {
            return 0;
        }

        var node = settings.Node.Value;
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var aside = blobs.EnumerateSetAside().ToHashSet(StringComparer.Ordinal);
        var all = await db.Files.Where(f => f.State == (short)FileState.Available
                && (f.Node == node || db.Blobs.Any(b => b.Node == node && b.Sha256 == f.Sha256 && b.StoredAt != null) || aside.Contains(f.Sha256)))
            .Select(f => new { f.Sha256, f.Size }).Distinct().ToListAsync(ct).ConfigureAwait(false);
        var budget = Math.Min(all.Sum(b => b.Size) / 100, MaxSampleBytes);
        var bad = 0;
        long read = 0;
        var sample = all.ToArray();
        Random.Shared.Shuffle(sample);

        // What was missing or waits for a good copy is looked for every time, until it is back.
        bool First(string sha256) => status.Missing.ContainsKey(sha256) || aside.Contains(sha256);
        foreach (var blob in sample.OrderByDescending(b => First(b.Sha256)))
        {
            if (!First(blob.Sha256))
            {
                if (read > 0 && read + blob.Size > budget)
                {
                    break;
                }

                read += Math.Max(blob.Size, 1);
            }

            var found = await CheckAsync(blob.Sha256, ct).ConfigureAwait(false);

            // A read can fail in memory or on the way from the disk: a second one must say the same.
            if (found == Found.Damaged)
            {
                found = await CheckAsync(blob.Sha256, ct).ConfigureAwait(false);
            }

            var repair = found == Found.Good ? Repair.Done : await RepairAsync(blob.Sha256, blob.Size, ct).ConfigureAwait(false);
            if (repair == Repair.Done)
            {
                status.Missing.TryRemove(blob.Sha256, out _);
                continue;
            }

            // Absent is not damaged: reading says so, and the file works again when the blob is back. A good copy that could
            // not be put in place is tried again next time.
            if (found == Found.Absent || repair == Repair.NotPlaced)
            {
                status.Missing[blob.Sha256] = true;
                continue;
            }

            if (await ElsewhereAsync(db, blob.Sha256, ct).ConfigureAwait(false))
            {
                if (await SetAsideAsync(db, blob.Sha256, ct).ConfigureAwait(false) || await CheckAsync(blob.Sha256, ct).ConfigureAwait(false) != Found.Good)
                {
                    status.Missing[blob.Sha256] = true;
                    FilesLog.CopyLost(logger, blob.Sha256);
                }

                continue;
            }

            status.Missing.TryRemove(blob.Sha256, out _);
            FilesLog.IntegrityMismatch(logger, blob.Sha256);
            await db.Files.Where(f => f.Sha256 == blob.Sha256 && f.State == (short)FileState.Available)
                .ExecuteUpdateAsync(s => s.SetProperty(f => f.State, (short)FileState.Quarantined)
                    .SetProperty(f => f.IntegrityFailed, true).SetProperty(f => f.Revision, f => f.Revision + 1), ct).ConfigureAwait(false);
            bad++;
        }

        return bad;
    }

    private enum Found
    {
        Good,
        Damaged,
        Absent,
    }

    private enum Repair
    {
        Done,
        NoCopy,
        NotPlaced,
    }

    // Whether another node says that it has the content, also one that does not run now: then it waits for that one. First this node says that it has
    // not, so that of two nodes with damaged content the second one finds nobody.
    private async Task<bool> ElsewhereAsync(FilesDbContext db, string sha256, CancellationToken ct)
    {
        if (transport is null)
        {
            return false;
        }

        var node = settings.Node.Value;
        await db.WantBlobAsync(node, sha256, time.GetUtcNow(), ct).ConfigureAwait(false);
        var members = transport.Members.Select(m => m.Value).ToList();
        return !members.Contains(node)
            || await db.Blobs.AnyAsync(b => b.Sha256 == sha256 && b.Node != node && b.StoredAt != null && members.Contains(b.Node), ct).ConfigureAwait(false);
    }

    // Under the lock of the blob, which a copy that arrives takes as well: what is there then may be the good one.
    private async Task<bool> SetAsideAsync(FilesDbContext db, string sha256, CancellationToken ct)
    {
        await SettingAside().ConfigureAwait(false);
        var node = settings.Node.Value;
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await db.LockBlobAsync(node, sha256, ct).ConfigureAwait(false);
        var lacking = await db.Blobs.AnyAsync(b => b.Node == node && b.Sha256 == sha256 && b.StoredAt == null, ct).ConfigureAwait(false);
        if (lacking)
        {
            blobs.SetAside(sha256);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return lacking;
    }

    // A blob that cannot be read was not found to be different: it counts as absent.
    private async Task<Found> CheckAsync(string sha256, CancellationToken ct)
    {
        try
        {
            var stream = Open(sha256);
            if (stream is null)
            {
                return blobs.IsSetAside(sha256) ? Found.Damaged : Found.Absent;
            }

            await using (stream.ConfigureAwait(false))
            {
                return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false)) == sha256
                    ? Found.Good
                    : Found.Damaged;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Found.Absent;
        }
    }

    private async Task<Repair> RepairAsync(string sha256, long size, CancellationToken ct)
    {
        var remote = await replicator.FetchMissingAsync(sha256, ct).ConfigureAwait(false);
        if (remote is null)
        {
            // None, or put in its place already.
            return await CheckAsync(sha256, ct).ConfigureAwait(false) == Found.Good ? Repair.Done : Repair.NoCopy;
        }

        await using (remote.ConfigureAwait(false))
        {
            var written = await blobs.WriteTempAsync(remote, size, null, ct).ConfigureAwait(false);
            if (!written.TryGetValue(out var temp, out _))
            {
                return Repair.NoCopy;
            }

            using (temp)
            {
                if (temp.Sha256 != sha256)
                {
                    return Repair.NoCopy;
                }

                // Windows keeps a blob that is being read, here the damaged one: read what is there now.
                blobs.Commit(temp);
                return await CheckAsync(sha256, ct).ConfigureAwait(false) == Found.Good ? Repair.Done : Repair.NotPlaced;
            }
        }
    }
}
