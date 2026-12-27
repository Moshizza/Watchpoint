using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Watchpoint.Files.Contracts;
using Watchpoint.Files.Internal.Blobs;
using Watchpoint.Files.Internal.Storage;

namespace Watchpoint.Files.Internal.Lifecycle;

/// <summary>
/// Re-hashes a sample of this node's blobs (spec FIL §5): 1 % of their bytes, at most 10 GB, at least one. A blob that
/// cannot be repaired from a peer quarantines its files.
/// </summary>
internal sealed class FileIntegrityCheck(IDbContextFactory<FilesDbContext> factory, LocalBlobStore blobs, IFileReplicator replicator,
    FilesSettings settings, StoreIdentity identity, FileStoreStatus status, ILogger<FileIntegrityCheck> logger)
{
    private const long MaxSampleBytes = 10L * 1024 * 1024 * 1024;

    /// <summary>Opens a blob to read it, or <see langword="null"/> when it is not there.</summary>
    internal Func<string, Stream?> Open { get; set; } = blobs.TryOpen;

    /// <returns>The blobs found damaged.</returns>
    public async Task<int> RunAsync(CancellationToken ct)
    {
        if (!await identity.CheckAsync(ct).ConfigureAwait(false))
        {
            return 0;
        }

        var node = settings.Node.Value;
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var all = await db.Files.Where(f => f.Node == node && f.State == (short)FileState.Available)
            .Select(f => new { f.Sha256, f.Size }).Distinct().ToListAsync(ct).ConfigureAwait(false);
        var budget = Math.Min(all.Sum(b => b.Size) / 100, MaxSampleBytes);
        var bad = 0;
        long read = 0;
        var sample = all.ToArray();
        Random.Shared.Shuffle(sample);

        // What was missing is looked for every time, until it is back.
        foreach (var blob in sample.OrderByDescending(b => status.Missing.ContainsKey(b.Sha256)))
        {
            if (!status.Missing.ContainsKey(blob.Sha256))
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

            status.Missing.TryRemove(blob.Sha256, out _);
            FilesLog.IntegrityMismatch(logger, blob.Sha256);
            await db.Files.Where(f => f.Node == node && f.Sha256 == blob.Sha256 && f.State == (short)FileState.Available)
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

    // A blob that cannot be read was not found to be different: it counts as absent.
    private async Task<Found> CheckAsync(string sha256, CancellationToken ct)
    {
        try
        {
            var stream = Open(sha256);
            if (stream is null)
            {
                return Found.Absent;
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
