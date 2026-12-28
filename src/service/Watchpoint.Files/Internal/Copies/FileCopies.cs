using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Watchpoint.Files.Contracts;
using Watchpoint.Files.Internal.Blobs;
using Watchpoint.Files.Internal.Lifecycle;
using Watchpoint.Files.Internal.Storage;
using Watchpoint.Kernel.Ids;
using FileInfo = Watchpoint.Files.Contracts.FileInfo;

namespace Watchpoint.Files.Internal.Copies;

/// <summary>
/// Gives this node a copy of every file of the site (spec FIL §8). The database says which files there are and which node has which content; a node asks for
/// what it lacks (<c>blobs.wanted_at</c>), a node that has it puts it on the way, and the one that asked keeps it once its hash is right.
/// </summary>
internal sealed class FileCopies(IDbContextFactory<FilesDbContext> factory, LocalBlobStore blobs, IFileCategories categories, FilesSettings settings,
    StoreIdentity identity, FileStoreStatus status, IFileTransport transport, TimeProvider time, ILogger<FileCopies> logger) : IFileReplicator
{
    /// <summary>Larger files are copied only when somebody reads them on another node.</summary>
    public const long MaxFileBytes = 1024L * 1024 * 1024;

    /// <summary>Larger content is sent in pieces of this size, so that the way does not need room for a whole file. The same on every node.</summary>
    internal const long DefaultPieceBytes = 64L * 1024 * 1024;

    /// <summary>How long what a node read and found good counts, when content came wrong and it is to send it again.</summary>
    private static readonly TimeSpan _readAgainAfter = TimeSpan.FromHours(1);

    /// <summary>How long a reader waits for content that another node has.</summary>
    internal static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(10);

    /// <summary>How long the nodes may be out of reach of each other before health says so.</summary>
    internal static readonly TimeSpan SilenceAllowed = TimeSpan.FromMinutes(5);

    /// <summary>How long a node waits for news before it looks by itself.</summary>
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    /// <summary>The first wait after the others could not be reached; it doubles up to <see cref="Interval"/>.</summary>
    internal static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(1);

    /// <summary>How long one of the nodes that have a content is the one to send it; then it is the turn of the next.</summary>
    private static readonly TimeSpan _turn = TimeSpan.FromMinutes(1);

    /// <summary>How often all files are looked at; the new ones each time.</summary>
    internal static readonly TimeSpan LookAllAfter = TimeSpan.FromMinutes(10);

    /// <summary>After copies came, the count of health is out of date.</summary>
    private static readonly TimeSpan _countAgainAfter = TimeSpan.FromMinutes(1);

    /// <summary>A file that is stored now can have a time a little back: clocks differ, and a transaction ends later.</summary>
    private static readonly TimeSpan _overlap = TimeSpan.FromMinutes(2);

    /// <summary>So many contents a node asks for at a time, and as many again for new files: these never wait for the old ones.</summary>
    internal const int MaxAsked = 200;

    /// <summary>So many files one question to the database looks at.</summary>
    internal const int PageSize = 2000;

    /// <summary>After so many bytes a step ends and what is new is looked for: a new file does not wait for all the old ones.</summary>
    private const long StepBytes = 64L * 1024 * 1024;

    private const int MaxFailures = 3;

    private readonly CopyRate _rate = new(settings.CopyBytesPerSecond, time);
    private readonly Dictionary<string, Awaited> _awaited = new(StringComparer.Ordinal);
    private readonly Channel<bool> _news = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private DateTimeOffset? _silentSince;
    private readonly Dictionary<string, DateTimeOffset> _foundGood = new(StringComparer.Ordinal);

    // Two ways through all files, from the newest to the oldest: one asks and waits while enough is on the way, one only counts.
    private DateTimeOffset? _askBefore;
    private DateTimeOffset? _countBefore;
    private DateTimeOffset _askedAll;
    private DateTimeOffset _countedAll;
    private DateTimeOffset? _lookedNew;
    private bool _askAgain;
    private bool _askFull;
    private bool _arrived;
    private (long Missing, long Alone, long LeftOut) _counting;
    private long? _counted;
    private HashSet<NodeId> _nodes = [];
    private string? _store;

    private Guid Node => settings.Node.Value;

    /// <summary><see cref="DefaultPieceBytes"/>, and less in tests.</summary>
    internal long PieceBytes { get; set; } = DefaultPieceBytes;

    /// <summary><see cref="MaxFileBytes"/>, and less in tests.</summary>
    internal long UnaskedBytes { get; set; } = MaxFileBytes;

    /// <summary>
    /// How long to wait before the next step. Short after a failure: the news that came while the others could not be reached is used up, and without this every
    /// node would wait its half minute after the other one.
    /// </summary>
    public TimeSpan Pause { get; private set; } = Interval;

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
        var arrived = Await(sha256);
        try
        {
            await using (var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false))
            {
                var size = await Good(db).Where(f => f.Sha256 == sha256).Select(f => (long?)f.Size).FirstOrDefaultAsync(ct).ConfigureAwait(false);
                if (size is null
                    || !await db.Blobs.AnyAsync(b => b.Sha256 == sha256 && b.StoredAt != null && others.Contains(b.Node), ct).ConfigureAwait(false))
                {
                    return null;
                }

                // One large file for which there is no room does not stop the copies of the others.
                if (size > UnaskedBytes)
                {
                    var here = await db.Blobs.Where(b => b.Node == Node && b.Sha256 == sha256).Select(b => b.WantedPiece).FirstOrDefaultAsync(ct).ConfigureAwait(false);
                    if (!blobs.HasRoomFor(size.Value - (here * PieceBytes)))
                    {
                        FilesLog.CopyFailed(logger, sha256, "fetched", "There is no room for it on the disk.");
                        return null;
                    }
                }

                // Whatever is on this disk is not what the caller can use.
                await db.WantBlobAsync(Node, sha256, time.GetUtcNow(), ct).ConfigureAwait(false);
            }

            Wake();
            await NotifyAsync(ct).ConfigureAwait(false);
            await arrived.Arrived.Task.WaitAsync(FetchTimeout, time, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // It still comes; who asks again finds it.
        }
        finally
        {
            Leave(sha256, arrived);
        }

        return null;
    }

    /// <summary>The files that running nodes lacked when each of them last looked.</summary>
    public async Task<long> CountMissingAsync(CancellationToken ct)
    {
        var nodes = transport.Nodes.Select(n => n.Value).ToList();
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Stores.Where(s => nodes.Contains(s.Node)).SumAsync(s => s.CopiesMissing, ct).ConfigureAwait(false);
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

        var underway = await ListAsync(ct).ConfigureAwait(false);
        var worked = await AskAsync(ct).ConfigureAwait(false);
        if (underway is null)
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

    private IQueryable<FileRecord> Replicated(FilesDbContext db)
    {
        var local = ((FileCategories)categories).All().Where(c => !c.Replicated).Select(c => c.Code).ToList();
        return db.Files.Where(f => !local.Contains(f.Category));
    }

    // Checked, not set aside and not deleted, in any of its files.
    private IQueryable<FileRecord> Good(FilesDbContext db) =>
        Replicated(db).Where(f => f.State == (short)FileState.Available && !f.IntegrityFailed
            && !db.Files.Any(o => o.Sha256 == f.Sha256 && (o.State == (short)FileState.Quarantined || o.IntegrityFailed)));

    // What a node asks for by itself: what it stored it is to have, whatever the size.
    private IQueryable<FileRecord> Unasked(FilesDbContext db) => Good(db).Where(f => f.Size <= UnaskedBytes || f.Node == Node);

    /// <summary>What a piece is called on the way; content that is not larger than a piece has only its hash.</summary>
    private string NameOf(string sha256, long size, int piece) =>
        size <= PieceBytes ? sha256 : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{sha256}.{piece}");

    private long LengthOf(long size, int piece) => size <= PieceBytes ? size : Math.Min(PieceBytes, size - (piece * PieceBytes));

    /// <summary>
    /// Looks at the files that are new, each time, and from time to time at all of them, a page in each step: no question to the database grows with the
    /// number of files.
    /// </summary>
    private async Task<bool> AskAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var now = time.GetUtcNow();
        var others = Others();
        var nodes = transport.Nodes.ToHashSet();

        // Another node is back, or this directory is another one: what was looked at says nothing now.
        _askAgain |= !nodes.SetEquals(_nodes) || _store != identity.Current;
        (_nodes, _store) = (nodes, identity.Current);
        if (_askBefore is null && (_askAgain || now - _askedAll >= LookAllAfter))
        {
            // What was asked for in vain may be on this disk again, or in no file any more.
            // A large file that somebody wanted to read waits for the node that has it: nobody asks for it again by himself.
            var good = Good(db);
            var members = transport.Members.Select(m => m.Value).Where(m => m != Node).ToList();
            await db.Blobs.Where(b => b.Node == Node && b.WantedAt != null
                    && !(good.Any(f => f.Sha256 == b.Sha256) && db.Blobs.Any(h => h.Sha256 == b.Sha256 && h.StoredAt != null
                        && (others.Contains(h.Node) || (members.Contains(h.Node) && db.Files.Any(f => f.Sha256 == b.Sha256 && f.Size > UnaskedBytes))))))
                .ExecuteUpdateAsync(s => s.SetProperty(b => b.WantedAt, (DateTimeOffset?)null), ct).ConfigureAwait(false);
            (_askBefore, _askedAll, _askAgain, _askFull) = (DateTimeOffset.MaxValue, now, false, false);
        }

        var asked = await db.Blobs.Where(b => b.Node == Node && b.WantedAt != null && db.Blobs.Any(h => h.Sha256 == b.Sha256 && h.StoredAt != null && others.Contains(h.Node)))
            .Select(b => (db.Files.Where(f => f.Sha256 == b.Sha256).Max(f => (long?)f.Size) ?? 0) - (b.WantedPiece * PieceBytes)).ToListAsync(ct).ConfigureAwait(false);
        var ask = new Ask(asked.Count, asked.Sum());
        var worked = await AskPageAsync(db, ask, 2 * MaxAsked, (_lookedNew ?? now) - _overlap, DateTimeOffset.MaxValue, ct).ConfigureAwait(false);
        _askAgain |= ask.Stopped;
        _lookedNew = now;

        if (_askBefore is { } before && !(_askFull && ask.Count > MaxAsked / 2))
        {
            ask.Stopped = false;
            var from = await PageAsync(db, before, ct).ConfigureAwait(false);
            worked |= await AskPageAsync(db, ask, MaxAsked, from, before, ct).ConfigureAwait(false);
            _askFull = ask.Stopped && ask.Count >= MaxAsked;
            if (!ask.Stopped)
            {
                _askBefore = from;
                worked |= from is not null;
            }

            if (!ask.DiskFull && status.CopyProblem == FileStoreStatus.CopiesDiskFull)
            {
                status.CopyProblem = null;
            }
        }

        if (ask.New)
        {
            await NotifyAsync(ct).ConfigureAwait(false);
        }

        return worked | await CountAsync(db, now, ct).ConfigureAwait(false);
    }

    /// <summary>The time from which the files before <paramref name="before"/> make a page; none when it is the last one.</summary>
    private static Task<DateTimeOffset?> PageAsync(FilesDbContext db, DateTimeOffset before, CancellationToken ct) =>
        db.Files.Where(f => f.CreatedAt < before).OrderByDescending(f => f.CreatedAt).Skip(PageSize - 1).Select(f => (DateTimeOffset?)f.CreatedAt).FirstOrDefaultAsync(ct);

    private IQueryable<FileRecord> Lacking(FilesDbContext db, DateTimeOffset? from, DateTimeOffset before)
    {
        var oldest = from ?? DateTimeOffset.MinValue;
        return Unasked(db).Where(f => f.CreatedAt >= oldest && f.CreatedAt < before && !db.Blobs.Any(b => b.Node == Node && b.Sha256 == f.Sha256 && b.StoredAt != null));
    }

    /// <summary>Asks for what this node lacks of the files of a time.</summary>
    /// <returns>Whether content that was here already counts now.</returns>
    private async Task<bool> AskPageAsync(FilesDbContext db, Ask ask, int most, DateTimeOffset? from, DateTimeOffset before, CancellationToken ct)
    {
        // What only a stopped node has is not asked for: it would keep the place of what can be had.
        var others = Others();
        var missing = await Lacking(db, from, before)
            .Select(f => new
            {
                f.Sha256,
                f.Size,
                f.CreatedAt,
                Own = f.Node == Node,
                Wanted = db.Blobs.Any(b => b.Node == Node && b.Sha256 == f.Sha256 && b.WantedAt != null),
                There = db.Blobs.Any(b => b.Sha256 == f.Sha256 && b.StoredAt != null && others.Contains(b.Node)),
            })
            .Where(f => !f.Wanted && (f.Own || f.There)).OrderByDescending(f => f.CreatedAt).ToListAsync(ct).ConfigureAwait(false);
        var worked = false;
        long read = 0;
        foreach (var file in missing.DistinctBy(f => f.Sha256))
        {
            // What is here already, for example from before this node was in a cluster, counts once it was read.
            var here = blobs.Exists(file.Sha256);
            if (here)
            {
                if (read >= StepBytes)
                {
                    ask.Stopped = true;
                    return true;
                }

                read += file.Size;
                if (await IsGoodAsync(file.Sha256, ct).ConfigureAwait(false))
                {
                    await KeepAsync(file.Sha256, null, ct).ConfigureAwait(false);
                    worked = true;
                    continue;
                }
            }

            if (file.There)
            {
                if (ask.Count >= most)
                {
                    ask.Stopped = true;
                    return worked;
                }

                if (!blobs.HasRoomFor(ask.Bytes + file.Size))
                {
                    HoldForDisk();
                    (ask.Stopped, ask.DiskFull) = (true, true);
                    return worked;
                }

                (ask.Count, ask.Bytes, ask.New) = (ask.Count + 1, ask.Bytes + file.Size, true);
            }
            else if (!here)
            {
                continue;
            }

            // The time of the file, not of the question: new files come first, and what somebody reads now before all. Damaged content that no
            // node has is marked as well: it is not read again in each step.
            await db.WantMissingBlobAsync(Node, file.Sha256, file.CreatedAt, ct).ConfigureAwait(false);
        }

        return worked;
    }

    /// <summary>Counts the files this node lacks, for health, a page in each step.</summary>
    private async Task<bool> CountAsync(FilesDbContext db, DateTimeOffset now, CancellationToken ct)
    {
        if (_countBefore is not { } before)
        {
            if (now - _countedAll < (_arrived && _counted > 0 ? _countAgainAfter : LookAllAfter))
            {
                return false;
            }

            (before, _countedAll, _arrived, _counting) = (DateTimeOffset.MaxValue, now, false, default);
        }

        var from = await PageAsync(db, before, ct).ConfigureAwait(false);
        _counting.Missing += await Lacking(db, from, before).LongCountAsync(ct).ConfigureAwait(false);

        // New files get their copies first: they say nothing yet.
        var members = transport.Members.Select(m => m.Value).ToList();
        var (oldest, settled) = (from ?? DateTimeOffset.MinValue, before < now - LookAllAfter ? before : now - LookAllAfter);
        if (members.Count > 1)
        {
            var alone = Good(db).Where(f => f.CreatedAt >= oldest && f.CreatedAt < before
                && db.Blobs.Count(b => members.Contains(b.Node) && b.Sha256 == f.Sha256 && b.StoredAt != null) < 2);
            _counting.Alone += await alone.LongCountAsync(f => f.Size <= UnaskedBytes && f.CreatedAt < settled, ct).ConfigureAwait(false);
            _counting.LeftOut += await alone.LongCountAsync(f => f.Size > UnaskedBytes, ct).ConfigureAwait(false);
        }

        _countBefore = from;
        if (from is not null)
        {
            return true;
        }

        (status.CopiesAlone, status.CopiesLeftOut) = (_counting.Alone, _counting.LeftOut);
        _counted = _counting.Missing;
        await db.Stores.Where(s => s.Node == Node && s.CopiesMissing != _counting.Missing)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.CopiesMissing, _counting.Missing), ct).ConfigureAwait(false);
        return false;
    }

    private async Task<bool> TakeAsync(FilesUnderway underway, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var hashes = HashesOf(underway);
        var ready = await db.Blobs.Where(b => b.Node == Node && b.WantedAt != null && hashes.Contains(b.Sha256))
            .Join(Good(db), b => b.Sha256, f => f.Sha256, (b, f) => new { f.Sha256, f.Size, b.WantedAt, b.WantedPiece })
            .OrderByDescending(f => f.WantedAt).ThenBy(f => f.Sha256).ToListAsync(ct).ConfigureAwait(false);
        var steps = new Steps(logger, "fetched", ct);
        foreach (var file in ready.DistinctBy(f => f.Sha256).Where(f => underway.Hashes.Contains(NameOf(f.Sha256, f.Size, f.WantedPiece))))
        {
            if (!await steps.TryAsync(file.Sha256, LengthOf(file.Size, file.WantedPiece),
                () => file.Size <= PieceBytes ? TakeAsync(file.Sha256, file.Size, ct) : TakePieceAsync(file.Sha256, file.Size, file.WantedPiece, ct)).ConfigureAwait(false))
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
                        await AskNothingAsync(ct).ConfigureAwait(false);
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
                    _arrived = true;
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

    /// <summary>Takes one piece; the last one makes the content whole. What was right so far is kept when the rest does not come.</summary>
    private async Task<bool> TakePieceAsync(string sha256, long size, int piece, CancellationToken ct)
    {
        var name = NameOf(sha256, size, piece);
        if (await transport.OpenAsync(name, ct).ConfigureAwait(false) is not { } content)
        {
            return false;
        }

        try
        {
            var stream = new CopyStream(content, _rate);
            await using (stream.ConfigureAwait(false))
            {
                var length = LengthOf(size, piece);
                var written = await blobs.AppendPieceAsync(sha256, piece * PieceBytes, stream, length, ct).ConfigureAwait(false);
                if (!written.TryGetValue(out var bytes, out _))
                {
                    await AskNothingAsync(ct).ConfigureAwait(false);
                    return false;
                }

                if (bytes is null)
                {
                    // What came before is gone, for example with another directory.
                    await AskPieceAsync(sha256, 0, false, ct).ConfigureAwait(false);
                    return true;
                }

                if (bytes != length)
                {
                    throw new InvalidDataException("A piece has another length.");
                }
            }

            if ((piece + 1) * PieceBytes < size)
            {
                await AskPieceAsync(sha256, piece + 1, null, ct).ConfigureAwait(false);
                return true;
            }

            using var whole = await blobs.JoinPiecesAsync(sha256, ct).ConfigureAwait(false);
            if (whole.Sha256 != sha256)
            {
                // Each piece came as it was sent: one of the nodes that sent them has damaged content.
                await AskPieceAsync(sha256, 0, true, ct).ConfigureAwait(false);
                throw new InvalidDataException("Its hash is another one.");
            }

            await KeepAsync(sha256, whole, ct).ConfigureAwait(false);
            _arrived = true;
            return true;
        }
        catch (InvalidDataException)
        {
            await transport.RemoveAsync(name, ct).ConfigureAwait(false);
            throw;
        }
    }

    private async Task AskPieceAsync(string sha256, int piece, bool? cameWrong, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.Blobs.Where(b => b.Node == Node && b.Sha256 == sha256)
            .ExecuteUpdateAsync(s => s.SetProperty(b => b.WantedPiece, piece).SetProperty(b => b.CameWrong, b => cameWrong ?? b.CameWrong), ct).ConfigureAwait(false);
    }

    /// <summary>Asks again when there is room: until then nobody sends for nothing.</summary>
    private async Task AskNothingAsync(CancellationToken ct)
    {
        HoldForDisk();
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.Blobs.Where(b => b.Node == Node && b.WantedAt != null)
            .ExecuteUpdateAsync(s => s.SetProperty(b => b.WantedAt, (DateTimeOffset?)null), ct).ConfigureAwait(false);
        _askAgain = true;
    }

    private static List<string> HashesOf(FilesUnderway underway) => [.. underway.Hashes.Select(n => n.Split('.')[0]).Distinct(StringComparer.Ordinal)];

    // The collector takes the same lock: a file that was deleted meanwhile gets no copy.
    private async Task KeepAsync(string sha256, TempBlob? temp, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await db.LockBlobAsync(Node, sha256, ct).ConfigureAwait(false);
        if (await Good(db).AnyAsync(f => f.Sha256 == sha256, ct).ConfigureAwait(false) && (temp is not null || blobs.Exists(sha256)))
        {
            if (temp is not null)
            {
                blobs.Commit(temp);
            }

            await db.HaveBlobAsync(Node, sha256, time.GetUtcNow(), ct).ConfigureAwait(false);
            status.Missing.TryRemove(sha256, out _);
        }
        else
        {
            await db.ForgetBlobAsync(Node, sha256, ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        lock (_awaited)
        {
            if (_awaited.Remove(sha256, out var awaited))
            {
                awaited.Arrived.TrySetResult();
            }
        }
    }

    private async Task<bool> SendAsync(FilesUnderway underway, CancellationToken ct)
    {
        var nodes = transport.Nodes.Select(n => n.Value).ToList();
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var names = underway.Hashes.ToList();
        var room = Room(underway.Capacity);
        var asked = (await db.Blobs.Where(b => b.WantedAt != null && b.Node != Node && nodes.Contains(b.Node) && !names.Contains(b.Sha256)
                && db.Blobs.Any(h => h.Node == Node && h.Sha256 == b.Sha256 && h.StoredAt != null))
            .Join(Good(db), b => b.Sha256, f => f.Sha256, (b, f) => new { f.Sha256, f.Size, b.WantedAt, b.WantedPiece, b.CameWrong })
            .OrderByDescending(f => f.WantedAt).ThenBy(f => f.Sha256).Take(MaxAsked + names.Count).ToListAsync(ct).ConfigureAwait(false))
            .Where(f => !underway.Hashes.Contains(NameOf(f.Sha256, f.Size, f.WantedPiece))).ToList();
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
        foreach (var file in asked.DistinctBy(f => NameOf(f.Sha256, f.Size, f.WantedPiece)))
        {
            // One of those that have it sends it; when it does not, the next one does.
            var having = holders[file.Sha256].Order().ToList();
            if (having.Count == 0 || having[(int)(turn % having.Count)] != Node)
            {
                continue;
            }

            // In order: a large file does not wait for ever behind small ones.
            var length = LengthOf(file.Size, file.WantedPiece);
            if (used + length > room || !await steps.TryAsync(file.Sha256, length, () => file.Size <= PieceBytes
                ? SendAsync(file.Sha256, ct)
                : SendPieceAsync(file.Sha256, file.Size, file.WantedPiece, file.CameWrong, ct)).ConfigureAwait(false))
            {
                break;
            }

            used += length;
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

        return await LostAsync(sha256, ct).ConfigureAwait(false);
    }

    private async Task<bool> SendPieceAsync(string sha256, long size, int piece, bool cameWrong, CancellationToken ct)
    {
        try
        {
            if ((!cameWrong || await IsStillGoodAsync(sha256, ct).ConfigureAwait(false)) && blobs.TryOpen(sha256) is { } file)
            {
                await using (file.ConfigureAwait(false))
                {
                    if (file.Length == size)
                    {
                        file.Position = piece * PieceBytes;
                        var stream = new CopyStream(new BoundedStream(file, LengthOf(size, piece)), _rate);
                        await using (stream.ConfigureAwait(false))
                        {
                            await transport.SendAsync(NameOf(sha256, size, piece), stream, ct).ConfigureAwait(false);
                            return true;
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            FilesLog.CopyFailed(logger, sha256, "read", ex.Message);
        }

        return await LostAsync(sha256, ct).ConfigureAwait(false);
    }

    // Reading all of a large file for each of its pieces would take longer than sending it.
    private async Task<bool> IsStillGoodAsync(string sha256, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        if (_foundGood.TryGetValue(sha256, out var at) && now - at < _readAgainAfter)
        {
            return true;
        }

        _foundGood.Remove(sha256);
        if (!await IsGoodAsync(sha256, ct).ConfigureAwait(false))
        {
            return false;
        }

        foreach (var old in _foundGood.Where(g => now - g.Value >= _readAgainAfter).Select(g => g.Key).ToList())
        {
            _foundGood.Remove(old);
        }

        _foundGood[sha256] = now;
        return true;
    }

    /// <summary>This node does not have it after all: it asks for it like any other.</summary>
    private async Task<bool> LostAsync(string sha256, CancellationToken ct)
    {
        FilesLog.CopyLost(logger, sha256);
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.WantBlobAsync(Node, sha256, time.GetUtcNow(), ct).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> ClearAsync(FilesUnderway underway, CancellationToken ct)
    {
        if (underway.Hashes.Count == 0)
        {
            return false;
        }

        var nodes = transport.Nodes.Select(n => n.Value).ToList();
        var hashes = HashesOf(underway);
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var wanted = await db.Blobs.Where(b => b.WantedAt != null && nodes.Contains(b.Node) && hashes.Contains(b.Sha256))
            .Join(Good(db), b => b.Sha256, f => f.Sha256, (b, f) => new { f.Sha256, f.Size, b.WantedPiece }).Distinct().ToListAsync(ct).ConfigureAwait(false);
        var done = underway.Hashes.Except(wanted.Select(w => NameOf(w.Sha256, w.Size, w.WantedPiece)), StringComparer.Ordinal).ToList();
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
            var back = _silentSince is not null;
            (_silentSince, Pause) = (null, Interval);
            if (status.CopyProblem == FileStoreStatus.CopiesUnreachable)
            {
                status.CopyProblem = null;
            }

            if (back)
            {
                // The others may still wait, and what this node asks for since then they have not heard of.
                await NotifyAsync(ct).ConfigureAwait(false);
            }
        }
        else
        {
            var again = _silentSince is null ? FirstRetry : 2 * Pause;
            Pause = again < Interval ? again : Interval;
            if (time.GetUtcNow() - (_silentSince ??= time.GetUtcNow()) >= SilenceAllowed)
            {
                status.CopyProblem ??= FileStoreStatus.CopiesUnreachable;
            }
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

    private Awaited Await(string sha256)
    {
        lock (_awaited)
        {
            if (!_awaited.TryGetValue(sha256, out var awaited))
            {
                _awaited[sha256] = awaited = new Awaited();
            }

            awaited.Readers++;
            return awaited;
        }
    }

    // The last one who waits takes it out: content can be asked for and never come.
    private void Leave(string sha256, Awaited awaited)
    {
        lock (_awaited)
        {
            if (--awaited.Readers == 0 && _awaited.GetValueOrDefault(sha256) == awaited)
            {
                _awaited.Remove(sha256);
            }
        }
    }

    /// <summary>How many contents somebody waits for.</summary>
    internal int AwaitedCount
    {
        get
        {
            lock (_awaited)
            {
                return _awaited.Count;
            }
        }
    }

    private sealed class Awaited
    {
        public TaskCompletionSource Arrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Readers { get; set; }
    }

    /// <summary>What this node asks for in one step.</summary>
    private sealed class Ask(int count, long bytes)
    {
        public int Count { get; set; } = count;

        public long Bytes { get; set; } = bytes;

        public bool New { get; set; }

        /// <summary>Something was left for later.</summary>
        public bool Stopped { get; set; }

        public bool DiskFull { get; set; }
    }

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
