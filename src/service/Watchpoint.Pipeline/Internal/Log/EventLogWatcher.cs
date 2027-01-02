using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Pipeline.Internal.Log;

/// <summary>
/// Watches which streams the event log has (spec PIP §5.6). A stream is another one when its creation time differs, when it ends before
/// a record seen, or when it holds another record at that sequence (a restore of the server's files keeps the creation time). Only
/// answers of the stream's leader count: a log that does not answer decides nothing. A stream that stays missing is created again.
/// </summary>
internal sealed class EventLogWatcher(
    ILogBroker broker,
    IEventLogIdentityStore store,
    IEventLogSetup setup,
    PipelineOptions options,
    TimeProvider time,
    ILogger<EventLogWatcher> logger,
    ILogReplacedReport? report = null,
    IEventLogMoves? moves = null,
    LogWriteProbe? probe = null) : IEventLogIdentity, IAsyncDisposable
{
    /// <summary>How often the streams are looked at.</summary>
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The times of two log servers differ a little after a change of leader: what is this much older than the newest record known before
    /// is handed out again, and recognised by its id. Too much is a line shown twice; too little is a lost alarm.
    /// </summary>
    internal static readonly TimeSpan Margin = TimeSpan.FromSeconds(5);

    /// <summary>How long the node that recreates a missing stream keeps the others from doing it.</summary>
    private static readonly TimeSpan _claim = TimeSpan.FromMinutes(1);

    private readonly LogNaming _naming = new(options);
    private readonly ConcurrentDictionary<LogStream, Watched> _streams = new();
    private readonly CancellationTokenSource _stop = new();
    private Task _loop = Task.CompletedTask;
    private long _lastLog = long.MinValue;
    private int _disposed;

    public IReadOnlyList<LogReplacement> Unacknowledged =>
        [.. _streams.Values.Select(s => s.Unacknowledged).OfType<LogReplacement>().OrderBy(r => r.Stream, StringComparer.Ordinal)];

    public int Generation(LogStream stream) => Of(stream).Generation;

    public DateTimeOffset? ReplacedAt(LogStream stream) => Of(stream).ReplacedAt is var ticks && ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);

    public long ResumeFrom(LogStream stream) => Of(stream).ResumeFrom;

    public long? Stream(LogStream stream) => Of(stream) is var watched && watched.Created != 0 ? watched.Created + watched.Generation : null;

    public async ValueTask<int> CheckAsync(LogStream stream, LogAnchor? seen, CancellationToken ct)
    {
        var watched = Of(stream);
        await watched.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await LookAsync(watched, _naming.StreamName(stream), seen, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // The log or the database did not answer, or anything else: nothing is decided, the next look decides.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            watched.MissingSince = null;
            BrokerRetry.LogThrottled(logger, time, ref _lastLog, ex.Message);
        }
        finally
        {
            watched.Gate.Release();
        }

        return watched.Generation;
    }

    public async Task<bool> AcknowledgeAsync(string stream, int generation, string by, CancellationToken ct)
    {
        var done = await store.AcknowledgeAsync(stream, generation, by, time.GetUtcNow(), ct).ConfigureAwait(false);
        foreach (var watched in _streams.Values)
        {
            if (done && watched.Unacknowledged is { } r && r.Stream == stream && r.Generation == generation)
            {
                watched.Unacknowledged = null;
            }
        }

        return done;
    }

    /// <summary>Looks once at every stream, then again every <see cref="Interval"/>.</summary>
    public async Task StartWatchingAsync(CancellationToken ct)
    {
        await CheckAllAsync(ct).ConfigureAwait(false);
        _loop = Task.WhenAll(Task.Run(RunAsync, CancellationToken.None), probe is null ? Task.CompletedTask : Task.Run(() => probe.RunAsync(_stop.Token), CancellationToken.None));
    }

    public async Task StopWatchingAsync()
    {
        if (!_stop.IsCancellationRequested)
        {
            await _stop.CancelAsync().ConfigureAwait(false);
        }

        await _loop.ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            await StopWatchingAsync().ConfigureAwait(false);
            _stop.Dispose();
        }
    }

    internal async Task CheckAllAsync(CancellationToken ct)
    {
        foreach (var stream in (LogStream[])[LogStream.Log, LogStream.Cfg, LogStream.Sys, LogStream.Aut])
        {
            await CheckAsync(stream, null, ct).ConfigureAwait(false);
        }
    }

    private async Task RunAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(Interval, time, _stop.Token).ConfigureAwait(false);
                await CheckAllAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private Watched Of(LogStream stream) => _streams.GetOrAdd(stream, _ => new Watched());

    private async Task LookAsync(Watched watched, string name, LogAnchor? seen, CancellationToken ct)
    {
        // The row first: a record another node saw is then in the state read after it.
        var row = await store.ReadAsync(name, ct).ConfigureAwait(false);
        if (row is not null)
        {
            Adopt(watched, row);
        }

        BrokerStreamState state;
        try
        {
            state = await broker.GetStateAsync(name, ct).ConfigureAwait(false);
        }
        catch (BrokerStreamNotFoundException) when (row is not null)
        {
            await MissingAsync(watched, name, ct).ConfigureAwait(false);
            return;
        }

        watched.MissingSince = null;
        probe?.Saw(name, state.LastSequence);
        if (row is null)
        {
            var first = await NewestAsync(name, state, ct).ConfigureAwait(false);
            await store.TryWriteAsync(new EventLogIdentity(name, 0, state.Created.UtcTicks, state.LastSequence, first?.MessageId, first?.Time, null), null, ct)
                .ConfigureAwait(false);
            return;
        }

        var (replaced, moved) = await CompareAsync(name, state, row, seen, ct).ConfigureAwait(false);
        if (replaced)
        {
            // A former leader of a cluster has less for a moment, and is no other log: this answer must be the one of the majority.
            state = await broker.GetConfirmedStateAsync(name, false, ct).ConfigureAwait(false);
            (replaced, moved) = await CompareAsync(name, state, row, seen, ct).ConfigureAwait(false);
        }

        if (!replaced && !moved && state.LastSequence <= row.Sequence)
        {
            return;
        }

        var newest = await NewestAsync(name, state, ct).ConfigureAwait(false);
        var next = row with
        {
            Created = state.Created.UtcTicks,

            // Positions keep the time they were stored with.
            KnownAs = replaced ? null : moved ? row.KnownAs ?? row.Created : row.KnownAs,
            Sequence = state.LastSequence,
            RecordId = newest?.MessageId,
            RecordTime = newest?.Time,
        };
        long leftOut = 0;
        if (replaced)
        {
            var resume = await FirstNewerAsync(name, state, row.RecordTime, ct).ConfigureAwait(false);
            leftOut = resume - Math.Max(state.FirstSequence, 1);
            var had = row.Replaced is { AcknowledgedAt: null, NewestHad: { } earlier } && !(row.RecordTime < earlier) ? earlier : row.RecordTime;
            next = next with { Generation = row.Generation + 1, Replaced = new EventLogReplacement(time.GetUtcNow(), had, newest?.Time, ResumeFrom: resume) };
        }

        if (!await store.TryWriteAsync(next, row.Generation, ct).ConfigureAwait(false))
        {
            // Another node was first.
            if (await store.ReadAsync(name, ct).ConfigureAwait(false) is { } theirs)
            {
                Adopt(watched, theirs);
            }

            return;
        }

        Adopt(watched, next);
        if (replaced && leftOut > 0)
        {
            // Said once, by the node that wrote the replacement: followers do not show these again.
            var first = Math.Max(state.FirstSequence, 1);
            PipelineLog.LogReplacedLeftOut(logger, name, leftOut, first, first + leftOut - 1);
        }

        if (replaced && watched.Unacknowledged is { } replacement && report is not null)
        {
            try
            {
                await report.ReportAsync(replacement, ct).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // The health item and the log say it too.
            catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
            {
                PipelineLog.LogReplacementNotReported(logger, ex, name);
            }
        }
    }

    /// <summary>
    /// The first record stored after what was known, less <see cref="Margin"/>, by the log server's clock; the stream stores them in that
    /// order. One past the end when there is none; the first one when nothing was known.
    /// </summary>
    private async ValueTask<long> FirstNewerAsync(string name, BrokerStreamState state, DateTimeOffset? known, CancellationToken ct)
    {
        var low = Math.Max(state.FirstSequence, 1);
        if (known is not { } cut)
        {
            return low;
        }

        var high = state.LastSequence + 1;
        while (low < high)
        {
            var middle = low + ((high - low) / 2);
            // Sequences have holes: the next message that exists from here tells. None before the upper end: what is newer is before.
            var next = await broker.GetNextMessageAsync(name, middle, ct).ConfigureAwait(false);
            if (next is { } found && found.Sequence < high && found.Message.Time <= cut - Margin)
            {
                low = found.Sequence + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }

    private async ValueTask<(bool Replaced, bool Moved)> CompareAsync(
        string name, BrokerStreamState state, EventLogIdentity row, LogAnchor? seen, CancellationToken ct)
    {
        var now = state.Created.UtcTicks;
        var moved = row.Created != now && moves?.IsSameStream(name, row.Created, now) == true;
        return ((row.Created != now && !moved)
            || await LacksAsync(name, state, row.Sequence, row.RecordId, ct).ConfigureAwait(false)
            || (seen is { } anchor && await LacksAsync(name, state, anchor.Sequence, anchor.RecordId.ToString("D"), ct).ConfigureAwait(false)), moved);
    }

    /// <summary>Whether the stream lacks a record that was in it, other than by retention. A hole proves nothing by itself.</summary>
    private async ValueTask<bool> LacksAsync(string name, BrokerStreamState state, long sequence, string? recordId, CancellationToken ct)
    {
        if (sequence > state.LastSequence)
        {
            return true;
        }

        if (sequence < Math.Max(state.FirstSequence, 1) || state.Messages == 0 || recordId is null)
        {
            return false;
        }

        var message = await broker.GetMessageAsync(name, sequence, ct).ConfigureAwait(false);
        return message?.MessageId is { } found && !string.Equals(found, recordId, StringComparison.OrdinalIgnoreCase);
    }

    private ValueTask<BrokerStoredMessage?> NewestAsync(string name, BrokerStreamState state, CancellationToken ct) =>
        state.Messages > 0 ? broker.GetMessageAsync(name, state.LastSequence, ct) : ValueTask.FromResult<BrokerStoredMessage?>(null);

    private void Adopt(Watched watched, EventLogIdentity row)
    {
        if (row.Generation > watched.Generation && row.Replaced is { } r)
        {
            PipelineLog.LogReplaced(logger, row.Stream, row.Generation, r.NewestHad, r.NewestNow);
        }

        watched.Created = row.KnownAs ?? row.Created;
        watched.ReplacedAt = row.Replaced?.At.UtcTicks ?? 0;
        watched.ResumeFrom = row.Replaced?.ResumeFrom ?? 1;
        watched.Generation = row.Generation;
        watched.Unacknowledged = row.Replaced is { AcknowledgedAt: null } replaced
            ? new LogReplacement(row.Stream, row.Generation, replaced.At, replaced.NewestHad, replaced.NewestNow)
            : null;
    }

    private async Task MissingAsync(Watched watched, string name, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        watched.MissingSince ??= now;
        if (now - watched.MissingSince < options.RecreateMissingAfter || !await store.TryClaimRecreationAsync(name, now, now + _claim, ct).ConfigureAwait(false))
        {
            return;
        }

        PipelineLog.RecreatingStream(logger, name, now - watched.MissingSince.Value);
        await setup.EnsureStreamsAsync(ct).ConfigureAwait(false);
        watched.MissingSince = null;
    }

    private sealed class Watched
    {
        private volatile int _generation;
        private volatile LogReplacement? _unacknowledged;

        private long _replacedAt;
        private long _created;

        public long Created
        {
            get => Interlocked.Read(ref _created);
            set => Interlocked.Exchange(ref _created, value);
        }

        private long _resumeFrom = 1;

        public long ResumeFrom
        {
            get => Interlocked.Read(ref _resumeFrom);
            set => Interlocked.Exchange(ref _resumeFrom, value);
        }

        public long ReplacedAt
        {
            get => Interlocked.Read(ref _replacedAt);
            set => Interlocked.Exchange(ref _replacedAt, value);
        }

        public SemaphoreSlim Gate { get; } = new(1, 1);

        public DateTimeOffset? MissingSince { get; set; }

        public int Generation
        {
            get => _generation;
            set => _generation = value;
        }

        public LogReplacement? Unacknowledged
        {
            get => _unacknowledged;
            set => _unacknowledged = value;
        }
    }
}

/// <summary>The identity store of a process without a database (tests): what it saw is forgotten with it.</summary>
internal sealed class InMemoryEventLogIdentityStore : IEventLogIdentityStore
{
    private readonly ConcurrentDictionary<string, EventLogIdentity> _rows = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _claims = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    public Task<EventLogIdentity?> ReadAsync(string stream, CancellationToken ct) => Task.FromResult(_rows.GetValueOrDefault(stream));

    public Task<bool> TryWriteAsync(EventLogIdentity row, int? expectedGeneration, CancellationToken ct)
    {
        lock (_gate)
        {
            var old = _rows.GetValueOrDefault(row.Stream);
            if (old?.Generation != expectedGeneration || (old is not null && old.Generation == row.Generation && old.Sequence > row.Sequence))
            {
                return Task.FromResult(false);
            }

            _rows[row.Stream] = old is not null && old.Generation == row.Generation ? row with { Replaced = old.Replaced } : row;
            return Task.FromResult(true);
        }
    }

    public Task<bool> TryClaimRecreationAsync(string stream, DateTimeOffset now, DateTimeOffset until, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_claims.TryGetValue(stream, out var held) && held > now)
            {
                return Task.FromResult(false);
            }

            _claims[stream] = until;
            return Task.FromResult(true);
        }
    }

    public Task<bool> AcknowledgeAsync(string stream, int generation, string by, DateTimeOffset at, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_rows.TryGetValue(stream, out var row) || row.Generation != generation || row.Replaced is not { AcknowledgedAt: null } replaced)
            {
                return Task.FromResult(false);
            }

            _rows[stream] = row with { Replaced = replaced with { AcknowledgedAt = at, AcknowledgedBy = by } };
            return Task.FromResult(true);
        }
    }
}
