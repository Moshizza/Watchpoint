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
    FilesSettings settings, ILogger<FileIntegrityCheck> logger)
{
    private const long MaxSampleBytes = 10L * 1024 * 1024 * 1024;

    /// <returns>The blobs found bad.</returns>
    public async Task<int> RunAsync(CancellationToken ct)
    {
        var node = settings.Node.Value;
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var all = await db.Files.Where(f => f.Node == node && f.State == (short)FileState.Available)
            .Select(f => new { f.Sha256, f.Size }).Distinct().ToListAsync(ct).ConfigureAwait(false);
        var budget = Math.Min(all.Sum(b => b.Size) / 100, MaxSampleBytes);
        var bad = 0;
        long read = 0;
        var sample = all.ToArray();
        Random.Shared.Shuffle(sample);
        foreach (var blob in sample)
        {
            if (read > 0 && read + blob.Size > budget)
            {
                break;
            }

            read += Math.Max(blob.Size, 1);
            if (await IsGoodAsync(blob.Sha256, ct).ConfigureAwait(false) || await RepairAsync(blob.Sha256, blob.Size, ct).ConfigureAwait(false))
            {
                continue;
            }

            FilesLog.IntegrityMismatch(logger, blob.Sha256);
            await db.Files.Where(f => f.Node == node && f.Sha256 == blob.Sha256 && f.State == (short)FileState.Available)
                .ExecuteUpdateAsync(s => s.SetProperty(f => f.State, (short)FileState.Quarantined)
                    .SetProperty(f => f.IntegrityFailed, true).SetProperty(f => f.Revision, f => f.Revision + 1), ct).ConfigureAwait(false);
            bad++;
        }

        return bad;
    }

    private async Task<bool> IsGoodAsync(string sha256, CancellationToken ct)
    {
        var stream = blobs.TryOpen(sha256);
        if (stream is null)
        {
            return false;
        }

        await using (stream.ConfigureAwait(false))
        {
            return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false)) == sha256;
        }
    }

    private async Task<bool> RepairAsync(string sha256, long size, CancellationToken ct)
    {
        var remote = await replicator.FetchMissingAsync(sha256, ct).ConfigureAwait(false);
        if (remote is null)
        {
            return false;
        }

        await using (remote.ConfigureAwait(false))
        {
            var written = await blobs.WriteTempAsync(remote, size, null, ct).ConfigureAwait(false);
            if (!written.TryGetValue(out var temp, out _))
            {
                return false;
            }

            using (temp)
            {
                if (temp.Sha256 != sha256)
                {
                    return false;
                }

                blobs.Commit(temp);
                return true;
            }
        }
    }
}
