using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Watchpoint.Files.Contracts;
using Watchpoint.Files.Internal.Blobs;
using Watchpoint.Files.Internal.Lifecycle;
using Watchpoint.Files.Internal.Storage;
using FileInfo = Watchpoint.Files.Contracts.FileInfo;

namespace Watchpoint.Files.Internal.Copies;

/// <summary>
/// Gives this node a copy of every file of the site (spec FIL §8). The database says which files there are and which node has which content; a node asks for
/// what it lacks (<c>blobs.wanted_at</c>), a node that has it puts it on the way, and the one that asked keeps it once its hash is right.
/// </summary>
internal sealed class FileCopies(IDbContextFactory<FilesDbContext> factory, LocalBlobStore blobs, IFileCategories categories, FilesSettings settings,
    StoreIdentity identity, FileStoreStatus status, IFileTransport transport, TimeProvider time, ILogger<FileCopies> logger) : IFileReplicator
{
    /// <summary>Larger files stay where they were stored.</summary>
    public const long MaxFileBytes = 1024L * 1024 * 1024;

    /// <summary>How long a reader waits for content that another node has.</summary>
    internal static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(10);

    /// <summary>How long the nodes may be out of reach of each other before health says so.</summary>
    internal static readonly TimeSpan SilenceAllowed = TimeSpan.FromMinutes(5);

    /// <summary>How long one of the nodes that have a content is the one to send it; then it is the turn of the next.</summary>
    private static readonly TimeSpan _turn = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan _askAnewAfter = TimeSpan.FromHours(1);

    private const int BatchSize = 200;

    /// <summary>After so many bytes a step ends and what is new is looked for: a new file does not wait for all the old ones.</summary>
    private const long StepBytes = 64L * 1024 * 1024;

    private const int MaxFailures = 3;

    private readonly CopyRate _rate = new(settings.CopyBytesPerSecond, time);
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _awaited = new(StringComparer.Ordinal);
    private readonly Channel<bool> _news = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private DateTimeOffset? _silentSince;
    private DateTimeOffset? _askedAnew;
    private volatile Count? _counted;

    private Guid Node => settings.Node.Value;

    /// <summary>Looks now instead of at the next interval.</summary>
    public void Wake() => _news.Writer.TryWrite(true);

    /// <summary>Waits until something is new, at most <paramref name="interval"/>.</summary>
    public async Task WaitAsync(TimeSpan interval, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await Task.WhenAny(_news.Reader.WaitToReadAsync(stop.Token).AsTask(), Task.Delay(interval, time, stop.Token)).ConfigureAwait(false);
        await stop.CancelAsync().ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        _news.Reader.TryRead(out _);
    }

    public ValueTask OnStoredAsync(FileInfo file, CancellationToken ct)
    {
        Wake();
        return NotifyAsync(ct);
    }

    public async ValueTask<Stream?> FetchMissingAsync(string sha256, CancellationToken ct)
    {
        var others = Others();
        var arrived = _awaited.GetOrAdd(sha256, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        await using (var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false))
        {
            if (!await Copied(db).AnyAsync(f => f.Sha256 == sha256, ct).ConfigureAwait(false)
                || !await db.Blobs.AnyAsync(b => b.Sha256 == sha256 && b.StoredAt != null && others.Contains(b.Node), ct).ConfigureAwait(false))
            {
                return null;
            }

            // Whatever is on this disk is not what the caller can use.
            await db.WantBlobAsync(Node, sha256, time.GetUtcNow(), ct).ConfigureAwait(false);
        }

        Wake();
        await NotifyAsync(ct).ConfigureAwait(false);
        try
        {
            await arrived.Task.WaitAsync(FetchTimeout, time, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // It still comes; who asks again finds it.
        }

        return null;
    }

    /// <summary>The copies that running nodes still lack, counted once a minute.</summary>
    public async Task<long> CountMissingAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        if (_counted is { } last && now - last.At < TimeSpan.FromMinutes(1))
        {
            return last.Missing;
        }

        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        long missing = 0;
        foreach (var node in transport.Nodes.Select(n => n.Value))
        {
            missing += await Copied(db).Where(f => !db.Blobs.Any(b => b.Node == node && b.Sha256 == f.Sha256 && b.StoredAt != null))
                .Select(f => f.Sha256).Distinct().LongCountAsync(ct).ConfigureAwait(false);
        }

        _counted = new Count(now, missing);
        return missing;
    }

    /// <summary>One step: asks for what this node lacks, takes what is there for it, sends what others ask for, and clears the way.</summary>
    /// <returns>Whether anything was done, so that another step may find more.</returns>
    public async Task<bool> StepAsync(CancellationToken ct)
    {
        // A directory that is not the database's has no copies to offer, and none belong there.
        if (!await identity.CheckAsync(ct).ConfigureAwait(false))
        {
            return false;
        }

        var worked = await AskAsync(ct).ConfigureAwait(false);
        if (await ListAsync(ct).ConfigureAwait(false) is not { } underway)
        {
            return worked;
        }

        var moved = await TakeAsync(underway, ct).ConfigureAwait(false);
        moved |= await SendAsync(underway, ct).ConfigureAwait(false);
        moved |= await ClearAsync(underway, ct).ConfigureAwait(false);
        if (moved)
        {
            await NotifyAsync(ct).ConfigureAwait(false);
        }

        return worked || moved;
    }

    private List<Guid> Others() => [.. transport.Nodes.Select(n => n.Value).Where(n => n != Node)];

    // Checked, not set aside and not deleted, in any of its files.
    private IQueryable<FileRecord> Copied(FilesDbContext db)
    {
        var local = ((FileCategories)categories).All().Where(c => !c.Replicated).Select(c => c.Code).ToList();
        return db.Files.Where(f => f.State == (short)FileState.Available && !f.IntegrityFailed && f.Size <= MaxFileBytes && !local.Contains(f.Category)
            && !db.Files.Any(o => o.Sha256 == f.Sha256 && (o.State == (short)FileState.Quarantined || o.IntegrityFailed)));
    }

    private async Task<bool> AskAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);

        // From time to time from the start: content that was asked for in vain may be on this disk again.
        if (_askedAnew is not { } last || time.GetUtcNow() - last >= _askAnewAfter)
        {
            await db.Blobs.Where(b => b.Node == Node && b.WantedAt != null)
                .ExecuteUpdateAsync(s => s.SetProperty(b => b.WantedAt, (DateTimeOffset?)null), ct).ConfigureAwait(false);
            _askedAnew = time.GetUtcNow();
        }

        // What only a stopped node has is not asked for: it would keep the place of what can be had.
        var others = Others();
        var missing = await Copied(db).Where(f => !db.Blobs.Any(b => b.Node == Node && b.Sha256 == f.Sha256 && b.StoredAt != null))
            .Select(f => new { f.Sha256, f.Size, f.CreatedAt, Own = f.Node == Node, Wanted = db.Blobs.Any(b => b.Node == Node && b.Sha256 == f.Sha256 && b.WantedAt != null) })
            .Where(f => (f.Own && !f.Wanted) || db.Blobs.Any(b => b.Sha256 == f.Sha256 && b.StoredAt != null && others.Contains(b.Node)))
            .OrderByDescending(f => f.CreatedAt).Take(BatchSize).ToListAsync(ct).ConfigureAwait(false);
        var (worked, asked) = (false, false);
        long needed = 0;
        long read = 0;
        foreach (var file in missing.DistinctBy(f => f.Sha256))
        {
            // What is here already, for example from before this node was in a cluster, counts once it was read.
            if (!file.Wanted && blobs.Exists(file.Sha256))
            {
                if (read >= StepBytes)
                {
                    break;
                }

                read += file.Size;
                if (await IsGoodAsync(file.Sha256, ct).ConfigureAwait(false))
                {
                    await KeepAsync(file.Sha256, null, ct).ConfigureAwait(false);
                    worked = true;
                    continue;
                }
            }

            needed += file.Size;
            if (!blobs.HasRoomFor(needed))
            {
                HoldForDisk();
                break;
            }

            if (!file.Wanted)
            {
                // The time of the file, not of the question: new files come first, and what somebody reads now before all.
                await db.WantMissingBlobAsync(Node, file.Sha256, file.CreatedAt, ct).ConfigureAwait(false);
                asked = true;
            }
        }

        if (status.CopyProblem == FileStoreStatus.CopiesDiskFull && blobs.HasRoomFor(needed))
        {
            status.CopyProblem = null;
        }

        if (asked)
        {
            await NotifyAsync(ct).ConfigureAwait(false);
        }

        return worked;
    }

    private async Task<bool> TakeAsync(FilesUnderway underway, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var names = underway.Sizes.Keys.ToList();
        var ready = await db.Blobs.Where(b => b.Node == Node && b.WantedAt != null && names.Contains(b.Sha256))
            .Join(Copied(db), b => b.Sha256, f => f.Sha256, (b, f) => new { f.Sha256, f.Size, b.WantedAt })
            .OrderByDescending(f => f.WantedAt).ThenBy(f => f.Sha256).ToListAsync(ct).ConfigureAwait(false);
        var steps = new Steps(logger, "fetched", ct);
        foreach (var file in ready.DistinctBy(f => f.Sha256))
        {
            if (!await steps.TryAsync(file.Sha256, file.Size, () => TakeAsync(file.Sha256, file.Size, ct)).ConfigureAwait(false))
            {
                break;
            }
        }

        return steps.Done;
    }

    private async Task<bool> TakeAsync(string sha256, long size, CancellationToken ct)
    {
        if (await transport.OpenAsync(sha256, ct).ConfigureAwait(false) is not { } content)
        {
            return false;
        }

        try
        {
            var stream = new CopyStream(content, _rate);
            await using (stream.ConfigureAwait(false))
            {
                var written = await blobs.WriteTempAsync(stream, size, null, ct).ConfigureAwait(false);
                if (!written.TryGetValue(out var temp, out var error))
                {
                    if (error.Code.Value == FileErrors.DiskFull)
                    {
                        // Ask again when there is room: until then nobody sends for nothing.
                        HoldForDisk();
                        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
                        await db.Blobs.Where(b => b.Node == Node && b.WantedAt != null)
                            .ExecuteUpdateAsync(s => s.SetProperty(b => b.WantedAt, (DateTimeOffset?)null), ct).ConfigureAwait(false);
                        return false;
                    }

                    throw new InvalidDataException("It is longer than the file.");
                }

                using (temp)
                {
                    if (temp.Sha256 != sha256)
                    {
                        throw new InvalidDataException("Its hash is another one.");
                    }

                    await KeepAsync(sha256, temp, ct).ConfigureAwait(false);
                    return true;
                }
            }
        }
        catch (InvalidDataException)
        {
            // Off the way with it, so that it is sent again.
            await transport.RemoveAsync(sha256, ct).ConfigureAwait(false);
            throw;
        }
    }

    // The collector takes the same lock: a file that was deleted meanwhile gets no copy.
    private async Task KeepAsync(string sha256, TempBlob? temp, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await db.LockBlobAsync(Node, sha256, ct).ConfigureAwait(false);
        if (await Copied(db).AnyAsync(f => f.Sha256 == sha256, ct).ConfigureAwait(false) && (temp is not null || blobs.Exists(sha256)))
        {
            if (temp is not null)
            {
                blobs.Commit(temp);
            }

            await db.HaveBlobAsync(Node, sha256, time.GetUtcNow(), ct).ConfigureAwait(false);
        }
        else
        {
            await db.ForgetBlobAsync(Node, sha256, ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        if (_awaited.TryRemove(sha256, out var arrived))
        {
            arrived.TrySetResult();
        }
    }

    private async Task<bool> SendAsync(FilesUnderway underway, CancellationToken ct)
    {
        var nodes = transport.Nodes.Select(n => n.Value).ToList();
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var names = underway.Sizes.Keys.ToList();
        var largest = Room(underway.Capacity);
        var asked = await db.Blobs.Where(b => b.WantedAt != null && b.Node != Node && nodes.Contains(b.Node) && !names.Contains(b.Sha256)
                && db.Blobs.Any(h => h.Node == Node && h.Sha256 == b.Sha256 && h.StoredAt != null))
            .Join(Copied(db), b => b.Sha256, f => f.Sha256, (b, f) => new { f.Sha256, f.Size, b.WantedAt })
            .Where(f => f.Size <= largest)
            .OrderByDescending(f => f.WantedAt).ThenBy(f => f.Sha256).Take(BatchSize).ToListAsync(ct).ConfigureAwait(false);
        if (asked.Count == 0)
        {
            return false;
        }

        var hashes = asked.Select(f => f.Sha256).Distinct().ToList();
        var holders = (await db.Blobs.Where(b => hashes.Contains(b.Sha256) && b.StoredAt != null && nodes.Contains(b.Node))
            .Select(b => new { b.Sha256, b.Node }).ToListAsync(ct).ConfigureAwait(false)).ToLookup(b => b.Sha256, b => b.Node, StringComparer.Ordinal);
        var turn = time.GetUtcNow().Ticks / _turn.Ticks;
        var used = underway.Used;
        var steps = new Steps(logger, "sent", ct);
        foreach (var file in asked.DistinctBy(f => f.Sha256))
        {
            // One of those that have it sends it; when it does not, the next one does.
            var having = holders[file.Sha256].Order().ToList();
            if (having.Count == 0 || having[(int)(turn % having.Count)] != Node)
            {
                continue;
            }

            // In order: a large file does not wait for ever behind small ones.
            if (used + file.Size > largest
                || !await steps.TryAsync(file.Sha256, file.Size, () => SendAsync(file.Sha256, ct)).ConfigureAwait(false))
            {
                break;
            }

            used += file.Size;
        }

        return steps.Done;
    }

    // The parts of a file take a little more than the file.
    private static long Room(long capacity) => capacity - (capacity / 50);

    private async Task<bool> SendAsync(string sha256, CancellationToken ct)
    {
        try
        {
            if (blobs.TryOpen(sha256) is { } file)
            {
                var stream = new CopyStream(file, _rate);
                await using (stream.ConfigureAwait(false))
                {
                    await transport.SendAsync(sha256, stream, ct).ConfigureAwait(false);
                    if (stream.Sha256() == sha256)
                    {
                        return true;
                    }
                }

                await transport.RemoveAsync(sha256, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            FilesLog.CopyFailed(logger, sha256, "read", ex.Message);
        }

        // This node does not have it after all: it asks for it like any other.
        FilesLog.CopyLost(logger, sha256);
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.ForgetBlobAsync(Node, sha256, ct).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> ClearAsync(FilesUnderway underway, CancellationToken ct)
    {
        if (underway.Sizes.Count == 0)
        {
            return false;
        }

        var nodes = transport.Nodes.Select(n => n.Value).ToList();
        var names = underway.Sizes.Keys.ToList();
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var copied = Copied(db);
        var wanted = await db.Blobs.Where(b => b.WantedAt != null && nodes.Contains(b.Node) && names.Contains(b.Sha256)
            && copied.Any(f => f.Sha256 == b.Sha256)).Select(b => b.Sha256).Distinct().ToListAsync(ct).ConfigureAwait(false);
        var done = names.Except(wanted, StringComparer.Ordinal).ToList();
        foreach (var sha256 in done)
        {
            await transport.RemoveAsync(sha256, ct).ConfigureAwait(false);
        }

        return done.Count > 0;
    }

    private async Task<bool> IsGoodAsync(string sha256, CancellationToken ct)
    {
        try
        {
            if (blobs.TryOpen(sha256) is not { } file)
            {
                return false;
            }

            var stream = new CopyStream(file, _rate);
            await using (stream.ConfigureAwait(false))
            {
                await stream.CopyToAsync(Stream.Null, ct).ConfigureAwait(false);
                return stream.Sha256() == sha256;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            FilesLog.CopyFailed(logger, sha256, "read", ex.Message);
            return false;
        }
    }

    private async Task<FilesUnderway?> ListAsync(CancellationToken ct)
    {
        FilesUnderway? underway = null;
        try
        {
            underway = await transport.ListAsync(ct).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Whatever the transport throws means the same: nothing can be sent now.
        catch (Exception ex) when (!ct.IsCancellationRequested)
#pragma warning restore CA1031
        {
            FilesLog.CopiesUnreachable(logger, ex.Message);
        }

        if (underway is not null)
        {
            _silentSince = null;
            if (status.CopyProblem == FileStoreStatus.CopiesUnreachable)
            {
                status.CopyProblem = null;
            }
        }
        else if (time.GetUtcNow() - (_silentSince ??= time.GetUtcNow()) >= SilenceAllowed)
        {
            status.CopyProblem ??= FileStoreStatus.CopiesUnreachable;
        }

        return underway;
    }

    private async ValueTask NotifyAsync(CancellationToken ct)
    {
        try
        {
            await transport.NotifyAsync(ct).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The file is stored; the other nodes look by themselves later.
        catch (Exception ex) when (!ct.IsCancellationRequested)
#pragma warning restore CA1031
        {
            FilesLog.CopiesUnreachable(logger, ex.Message);
        }
    }

    private void HoldForDisk()
    {
        if (status.CopyProblem != FileStoreStatus.CopiesDiskFull)
        {
            FilesLog.CopiesHeld(logger);
        }

        status.CopyProblem = FileStoreStatus.CopiesDiskFull;
    }

    private sealed record Count(DateTimeOffset At, long Missing);

    /// <summary>One file after the other: one that fails does not stop the rest, several in a row do.</summary>
    private sealed class Steps(ILogger logger, string what, CancellationToken ct)
    {
        private long _bytes;
        private int _failures;

        public bool Done { get; private set; }

        /// <returns>Whether there is time for another one.</returns>
        public async Task<bool> TryAsync(string sha256, long size, Func<Task<bool>> body)
        {
            try
            {
                if (await body().ConfigureAwait(false))
                {
                    Done = true;
                    _bytes += size;
                }

                _failures = 0;
            }
#pragma warning disable CA1031 // The next step tries this file again.
            catch (Exception ex) when (!ct.IsCancellationRequested)
#pragma warning restore CA1031
            {
                FilesLog.CopyFailed(logger, sha256, what, ex.Message);
                _failures++;
            }

            return _bytes < StepBytes && _failures < MaxFailures;
        }
    }
}
