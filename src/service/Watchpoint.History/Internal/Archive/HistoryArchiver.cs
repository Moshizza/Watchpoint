using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Watchpoint.History.Contracts;
using Watchpoint.History.Internal.Privacy;
using Watchpoint.History.Internal.Retention;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.History.Internal.Archive;

/// <summary>
/// Writes history rows past their limit to files and drops them (spec HIS §11), one node at a time, the oldest first. Nothing is dropped
/// before its file is read back. A pass that was cut at any step is repeated: rows that a file holds already are not written again.
/// </summary>
internal sealed class HistoryArchiver
{
    private readonly IHistoryStore _store;
    private readonly HistorySettings _settings;
    private readonly TimeProvider _time;
    private readonly HistoryPassLog _passes;
    private readonly ILogger<HistoryArchiver> _logger;
    private readonly ArchiveFolder _folder;
    private readonly DateTimeOffset _started;
    private DateTimeOffset? _measured;

    public HistoryArchiver(IHistoryStore store, HistorySettings settings, TimeProvider time, HistoryPassLog passes, ILogger<HistoryArchiver> logger)
        : this(store, settings, time, passes, logger, new ParquetArchiveFormat())
    {
    }

    internal HistoryArchiver(
        IHistoryStore store, HistorySettings settings, TimeProvider time, HistoryPassLog passes, ILogger<HistoryArchiver> logger, IArchiveFormat format)
    {
        _store = store;
        _settings = settings;
        _time = time;
        _passes = passes;
        _logger = logger;
        _started = time.GetUtcNow();
        _folder = new ArchiveFolder(settings.ArchivePath ?? string.Empty, format);
    }

    /// <summary>Archives every <see cref="HistorySettings.ArchiveInterval"/> until <paramref name="ct"/> is cancelled.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        var retry = _settings.RetryDelayMin;
        try
        {
            while (true)
            {
                if (await TickAsync(ct).ConfigureAwait(false))
                {
                    retry = _settings.RetryDelayMin;
                    await Task.Delay(_settings.ArchiveInterval, _time, ct).ConfigureAwait(false);
                }
                else
                {
                    await Task.Delay(retry, _time, ct).ConfigureAwait(false);
                    retry = retry + retry < _settings.RetryDelayMax ? retry + retry : _settings.RetryDelayMax;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopping.
        }
    }

    /// <summary>Runs one pass.</summary>
    /// <returns><see langword="false"/> when it failed and must be retried.</returns>
    public async Task<bool> TickAsync(CancellationToken ct)
    {
        try
        {
            var (late, days) = await ArchiveAsync(ct).ConfigureAwait(false);
            _passes.Succeeded(HistoryJobKind.Archive, late, days);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // The folder or the database may be unavailable, or the disk full: the rows stay, and the pass is retried with back-off.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            var reason = (ex as ArchiveException)?.Reason ?? ex.GetType().Name;
            HistoryLog.ArchiveFailed(_logger, reason);
            _passes.Failed(HistoryJobKind.Archive, ex, reason);
            return false;
        }
    }

    /// <returns>What is left: the days that wait for the privacy purge.</returns>
    private async Task<(TimeSpan Late, int Days)> ArchiveAsync(CancellationToken ct)
    {
        if (_measured is null || _time.GetUtcNow() - _measured >= _settings.ArchiveInterval)
        {
            // On every node: a pass that fails is repeated by the minute, but the size is read once an interval.
            _passes.Size((await _store.GetTableSizesAsync(ct).ConfigureAwait(false)).Values.Sum());
            _measured = _time.GetUtcNow();
        }

        var session = await _store.Archive.TryBeginArchiveAsync(_settings.NodeId, ct).ConfigureAwait(false);
        if (session is null)
        {
            // Another node archives, and reports it.
            return (TimeSpan.Zero, 0);
        }

        await using (session.ConfigureAwait(false))
        {
            var retention = HistoryRetentionSettings.Resolve(await _store.GetRetentionOverridesAsync(ct).ConfigureAwait(false), _logger).ToTableRetention();
            var plan = await session.PlanAsync(retention, _time.GetUtcNow(), ct).ConfigureAwait(false);
            var open = plan.Parts.ToList();
            var progress = plan.LastProgress ?? _started;
            Report();

            // Before the folder is looked at: personal data does not wait for a share that is away.
            var waiting = await session.PrepareWaitingAsync(Pseudonyms(), ct).ConfigureAwait(false);
            await CheckFolderAsync(session, ct).ConfigureAwait(false);
            foreach (var (table, day) in waiting)
            {
                await ExportAsync(session, table, day, null, ct).ConfigureAwait(false);
            }

            foreach (var part in plan.Parts)
            {
                var started = _time.GetTimestamp();
                if (!await session.SealAsync(part, ct).ConfigureAwait(false))
                {
                    // The privacy purge comes first.
                    continue;
                }

                foreach (var (day, rows) in await session.CountAsync(part, ct).ConfigureAwait(false))
                {
                    await ExportAsync(session, part.Table, day, rows, ct).ConfigureAwait(false);
                }

                if (!await session.DropAsync(part, ct).ConfigureAwait(false))
                {
                    throw new ArchiveException("rows_changed");
                }

                HistoryLog.RetentionDropped(_logger, 1, part.Table, retention[part.Table]);
                open.Remove(part);
                progress = _time.GetUtcNow();
                Report();
                var took = _time.GetElapsedTime(started);
                await Task.Delay(took < _settings.PrivacyRestMax ? took : _settings.PrivacyRestMax, _time, ct).ConfigureAwait(false);
            }

            return Waiting(open, retention, progress);

            void Report()
            {
                var (late, days) = Waiting(open, retention, progress);
                _passes.Behind(HistoryJobKind.Archive, late, days);
            }
        }
    }

    /// <summary>A key of its own that nobody keeps: the one of the month may be destroyed already.</summary>
    private static Func<IReadOnlyList<string>, CancellationToken, ValueTask<IReadOnlyDictionary<string, string>>> Pseudonyms()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        return (references, _) => ValueTask.FromResult(PseudonymKeys.Replace(key, references));
    }

    private async Task CheckFolderAsync(IHistoryArchiveSession session, CancellationToken ct)
    {
        var known = await session.GetTargetAsync(ct).ConfigureAwait(false);
        var found = await _folder.GetIdAsync(ct).ConfigureAwait(false);
        if (known is null)
        {
            // The first archive of this database, or an archive that outlived its database.
            if (found is null)
            {
                found = Guid.NewGuid();
                await _folder.SetIdAsync(found.Value, ct).ConfigureAwait(false);
            }

            await session.SetTargetAsync(found.Value, ct).ConfigureAwait(false);
        }
        else if (found != known)
        {
            throw new ArchiveException(found is null ? "marker_missing" : "other_archive");
        }
    }

    /// <summary>How long the oldest part has been due without any progress, and how many days wait.</summary>
    private (TimeSpan Late, int Days) Waiting(List<HistoryArchivePart> open, IReadOnlyDictionary<string, TimeSpan> retention, DateTimeOffset progress)
    {
        var late = TimeSpan.Zero;
        if (open.Count > 0)
        {
            var due = open.Min(p => new DateTimeOffset(p.To.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero) + retention[p.Table]);
            late = _time.GetUtcNow() - (due > progress ? due : progress);
        }

        return (late, open.Sum(p => p.Days));
    }

    /// <summary>Writes the rows of a day that no file holds yet, and notes it.</summary>
    /// <param name="session">The pass.</param>
    /// <param name="table">The table.</param>
    /// <param name="day">The day.</param>
    /// <param name="expected">The rows of the day in the history; null for its waiting rows.</param>
    /// <param name="ct">Cancellation.</param>
    private async Task ExportAsync(IHistoryArchiveSession session, string table, DateOnly day, long? expected, CancellationToken ct)
    {
        var noted = await session.GetDayAsync(table, day, ct).ConfigureAwait(false);
        if (expected is not null && noted.Rows == expected && noted.Files.All(_folder.Holds))
        {
            // Written by a pass that was cut before the drop.
            return;
        }

        var source = _store.Archive.Tables.Single(t => string.Equals(t.Table, table, StringComparison.Ordinal));
        var known = await _folder.KnownAsync(source, day, ct).ConfigureAwait(false);
        var files = new List<HistoryArchiveFile>();
        foreach (var (number, _) in _folder.Files(table, day).Where(f => !noted.Files.Any(n => n.Number == f.Number)).OrderBy(f => f.Number))
        {
            // Of a pass that was cut before its note, or of before the database was restored: without a hash nobody could prove later that it is whole.
            files.Add(await _folder.DescribeAsync(source, day, number, ct).ConfigureAwait(false));
        }

        var read = new Counter();
        var rows = UnknownAsync(session.ReadAsync(table, day, expected is null, _settings.ArchiveBatchSize, ct), source, known, read, ct).GetAsyncEnumerator(ct);
        HistoryArchiveFile? file = null;
        await using (rows.ConfigureAwait(false))
        {
            if (await rows.MoveNextAsync().ConfigureAwait(false))
            {
                var number = 1 + Math.Max(
                    _folder.Files(table, day).Select(f => f.Number).DefaultIfEmpty().Max(),
                    noted.Files.Select(f => f.Number).DefaultIfEmpty().Max());
                file = await _folder.WriteAsync(source, day, number, RestAsync(rows), ct).ConfigureAwait(false);
                files.Add(file);
            }
        }

        if (expected is null)
        {
            await session.RecordWaitingAsync(table, day, files, ct).ConfigureAwait(false);
        }
        else if (read.Rows == expected)
        {
            await session.RecordAsync(table, day, files, read.Rows, ct).ConfigureAwait(false);
        }
        else
        {
            throw new ArchiveException("rows_changed");
        }

        if (file is not null)
        {
            HistoryLog.Archived(_logger, file.Rows, table, day);
        }
    }

    private static async IAsyncEnumerable<HistoryArchiveRows> RestAsync(IAsyncEnumerator<HistoryArchiveRows> rows)
    {
        do
        {
            yield return rows.Current;
        }
        while (await rows.MoveNextAsync().ConfigureAwait(false));
    }

    private static async IAsyncEnumerable<HistoryArchiveRows> UnknownAsync(
        IAsyncEnumerable<HistoryArchiveRows> rows, HistoryArchiveTable table, Dictionary<Guid, (long Generation, long Version)> known, Counter read, [EnumeratorCancellation] CancellationToken ct)
    {
        var names = table.Columns.Select(c => c.Name).ToList();
        var key = names.IndexOf(table.Key);
        var version = table.Version is null ? -1 : names.IndexOf(table.Version);
        var generation = table.Generation is null ? -1 : names.IndexOf(table.Generation);
        await foreach (var batch in rows.WithCancellation(ct).ConfigureAwait(false))
        {
            read.Rows += batch.Count;
            if (known.Count == 0)
            {
                yield return batch;
                continue;
            }

            var ids = (Guid?[])batch.Columns[key];
            var versions = version < 0 ? null : (long?[])batch.Columns[version];
            var generations = generation < 0 ? null : (long?[])batch.Columns[generation];

            // Another version, not only a newer one: the numbers start again when the event log was replaced.
            int[] kept = [.. Enumerable.Range(0, batch.Count).Where(i => !known.TryGetValue(ids[i]!.Value, out var written) || (generations?[i] ?? 0, versions?[i] ?? 0) != written)];
            if (kept.Length > 0)
            {
                yield return new HistoryArchiveRows(kept.Length, [.. batch.Columns.Select(c => Pick(c, kept))]);
            }
        }
    }

    private static Array Pick(Array column, int[] rows) => column switch
    {
        DateTime?[] v => Array.ConvertAll(rows, i => v[i]),
        Guid?[] v => Array.ConvertAll(rows, i => v[i]),
        long?[] v => Array.ConvertAll(rows, i => v[i]),
        double?[] v => Array.ConvertAll(rows, i => v[i]),
        bool?[] v => Array.ConvertAll(rows, i => v[i]),
        string?[] v => Array.ConvertAll(rows, i => v[i]),
        _ => throw new NotSupportedException(column.GetType().Name),
    };

    private sealed class Counter
    {
        public long Rows { get; set; }
    }
}
