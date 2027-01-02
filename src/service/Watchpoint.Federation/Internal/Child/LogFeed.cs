using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Api.Contracts;
using Watchpoint.Federation.Internal.Session;
using Watchpoint.Federation.Protocol;
using Watchpoint.History.Contracts;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Federation.Internal.Child;

/// <summary>
/// Sends the alarms and events of one log of this site (spec FED §5) from the place on that the central has stored. Nothing about it is kept here: the central says in its greeting where it
/// is, so a central that was restored gets again what it lost, as long as this site still has it.
/// </summary>
internal sealed class LogFeed(LinkSession session, LogStream stream, ChildServices services, Func<Outgoing?> current, ILogger logger)
    : Feed(session, NameOf(stream), current, services.Time, logger)
{
    /// <summary>A new link begins so many records before the end of the log.</summary>
    public const int Backlog = 10_000;

    private const int MaxRecords = 500;
    private static readonly TimeSpan _poll = TimeSpan.FromMilliseconds(500);

    /// <summary>What is in the log counts in memory after this at the latest.</summary>
    private static readonly TimeSpan _settle = TimeSpan.FromSeconds(2);

    /// <summary>So often the place is told when nothing of the log is for the other site.</summary>
    private static readonly TimeSpan _idle = TimeSpan.FromSeconds(10);

    /// <summary>So often what the central has open is compared with what is open here.</summary>
    private static readonly TimeSpan _compare = TimeSpan.FromMinutes(1);

    /// <summary>After waiting so long for the central, this site looks whether the log still has the next record.</summary>
    private static readonly TimeSpan _long = TimeSpan.FromMinutes(1);

    private (string Incarnation, long Position)? _at = session.Peer.Positions.FirstOrDefault(p => p.Log == NameOf(stream)) is { } told ? (told.Incarnation, (long)Math.Min(told.Position_, long.MaxValue)) : null;

    /// <summary>The open alarms of this log that the central has from this session, and whether with personal data.</summary>
    private readonly Dictionary<Guid, bool> _shown = [];
    private HashSet<Guid> _differed = [];
    private TaskCompletionSource _sightChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private (long Second, int Sent, int Skipped, Guid Last) _rate;
    private long _end;

    public static string NameOf(LogStream stream) => stream == LogStream.Log ? "log" : "sys";

    public override void SightChanged() => Volatile.Read(ref _sightChanged).TrySetResult();

    protected override long End => Math.Max(_end, _at?.Position ?? 0);

    protected override async Task SendAsync(CancellationToken ct)
    {
        if (!Allowed || await services.Reader.GetEndAsync(stream, ct).ConfigureAwait(false) is not { } end)
        {
            return;
        }

        var (from, gap) = await BeginAsync(end, ct).ConfigureAwait(false);
        var incarnation = Incarnation(end);
        (_rate, _end) = (default, end.LastSequence);

        await Task.Delay(_settle, services.Time, ct).ConfigureAwait(false);
        if (await SendAsync(incarnation, Alarms(from - 1, gap), () => from - 1, always: false, ct).ConfigureAwait(false) is null)
        {
            return;
        }

        _at = (incarnation, from - 1);
        int? generation = null;
        var (told, untold, compared, looked) = (services.Time.GetTimestamp(), false, services.Time.GetTimestamp(), services.Time.GetTimestamp());
        await foreach (var batch in WithPausesAsync(services.Consumers.FollowAsync(stream, _kinds[stream], from, MaxRecords, _poll, ct), ct).ConfigureAwait(false))
        {
            if (batch is not null && (generation ??= batch.Generation) != batch.Generation)
            {
                return;
            }

            var (place, started) = (batch?.Position ?? _at.Value.Position, services.Time.GetTimestamp());
            untold |= batch is not null;
            if (services.Time.GetElapsedTime(looked) >= _idle)
            {
                // The central says with it how far behind it is.
                _end = (await services.Reader.GetEndAsync(stream, ct).ConfigureAwait(false))?.LastSequence ?? _end;
                looked = services.Time.GetTimestamp();
            }

            var tell = untold && services.Time.GetElapsedTime(told) >= _idle;
            switch (await SendAsync(incarnation, batch is null ? [] : Records(batch), () => place, tell, ct).ConfigureAwait(false))
            {
                case null:
                    return;
                case true:
                    (told, untold) = (services.Time.GetTimestamp(), false);
                    break;
                default:
                    break;
            }

            _at = (incarnation, place);
            var changed = Volatile.Read(ref _sightChanged).Task.IsCompleted;
            if (changed)
            {
                Volatile.Write(ref _sightChanged, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            }

            var due = services.Time.GetElapsedTime(compared) >= _compare;
            if ((changed || due) && await SendAsync(incarnation, Differences(changed, due, place), () => place, always: false, ct).ConfigureAwait(false) is null)
            {
                return;
            }

            compared = due ? services.Time.GetTimestamp() : compared;
            if (services.Time.GetElapsedTime(started) >= _long)
            {
                return;
            }
        }
    }

    /// <summary>The batches, and <see langword="null"/> whenever none came for a while or the sight changed: the follower itself says nothing when nothing is written.</summary>
    private async IAsyncEnumerable<LogFollowerBatch?> WithPausesAsync(IAsyncEnumerable<LogFollowerBatch> batches, [EnumeratorCancellation] CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var all = batches.GetAsyncEnumerator(stop.Token);
        Task<bool>? next = null;
        try
        {
            while (true)
            {
                next ??= all.MoveNextAsync().AsTask();
                bool? more = null;
                try
                {
                    if (await Task.WhenAny(next, Volatile.Read(ref _sightChanged).Task).WaitAsync(_idle, services.Time, ct).ConfigureAwait(false) == next)
                    {
                        more = await next.ConfigureAwait(false);
                    }
                }
                catch (TimeoutException) when (!next.IsCompleted)
                {
                    // Nothing was written for a while.
                }

                if (more == false)
                {
                    yield break;
                }

                next = more is null ? next : null;
                yield return more is null ? null : all.Current;
            }
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            if (next is not null)
            {
                await ((Task)next).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }

            await all.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Where to go on, and what is missing before it for ever.</summary>
    private async Task<(long From, GapDocument? Gap)> BeginAsync(LogStreamEnd end, CancellationToken ct)
    {
        if (_at is not { } at)
        {
            return (Math.Max(1, end.LastSequence + 1 - Backlog), null);
        }

        GapDocument gap;
        long from;
        if (at.Incarnation != Incarnation(end))
        {
            (from, gap) = (Math.Max(1, end.ResumeFrom), new GapDocument(Name, true, 0));
        }
        else if (at.Position > end.LastSequence)
        {
            // The power failed here: what was sent was not on the disk yet, and the log gives the same numbers to what comes now.
            (from, gap) = (end.LastSequence + 1, new GapDocument(Name, true, at.Position - end.LastSequence));
        }
        else
        {
            var first = await services.Reader.FindSequenceAsync(stream, null, DateTimeOffset.UnixEpoch, ct).ConfigureAwait(false) ?? end.LastSequence + 1;
            if (first <= at.Position + 1)
            {
                return (at.Position + 1, null);
            }

            (from, gap) = (first, new GapDocument(Name, false, first - at.Position - 1));
        }

        FederationLog.Gap(Logger, Session.Entry.Link.Id.Value, Name, gap.Records, gap.Replaced);
        return (from, gap);
    }

    /// <summary>
    /// The open alarms of this log as one set, at a place of the log: the central closes what is not in it. They can be newer than the place; what follows brings each of them to
    /// where it is now.
    /// </summary>
    private IEnumerable<Piece> Alarms(long place, GapDocument? gap)
    {
        yield return new Piece((outgoing, items) =>
        {
            _shown.Clear();
            _differed = [];
            if (gap is not null)
            {
                items.Add(Make(outgoing, ItemKinds.Gap, gap));
            }

            items.Add(Make(outgoing, ItemKinds.SetBegin, new SetDocument(ItemKinds.Alarm)));
        }, () => place);
        foreach (var alarm in Open())
        {
            yield return new Piece((outgoing, items) => Show(alarm, outgoing, items), () => place);
        }

        yield return new Piece((outgoing, items) => items.Add(Make(outgoing, ItemKinds.SetEnd, new SetDocument(ItemKinds.Alarm))), () => place);
    }

    /// <summary>
    /// What the central has open and what is open here, as the link sees it now. What came into sight or left it is put right at once. What is open on one side only is so for a moment when
    /// the memory is behind the log or before it, and is put right when it is still so at the next look that was <paramref name="due"/>: a record can have been unreadable.
    /// </summary>
    private IEnumerable<Piece> Differences(bool changed, bool due, long place)
    {
        List<Guid> gone = [];
        HashSet<Guid> differ = [];
        var open = Open().ToDictionary(a => a.Id.Value);
        foreach (var alarm in open.Values)
        {
            yield return new Piece((outgoing, items) =>
            {
                var sees = outgoing.Lets(alarm);
                if (_shown.TryGetValue(alarm.Id.Value, out var personal))
                {
                    if (!sees)
                    {
                        gone.Add(alarm.Id.Value);
                    }
                    else if (personal != outgoing.SeesPersonal(alarm.Source.Device?.Value, alarm.RaisedAt))
                    {
                        Show(alarm, outgoing, items);
                    }
                }
                else if (sees && (changed || _differed.Contains(alarm.Id.Value)))
                {
                    Show(alarm, outgoing, items);
                }
                else if (sees)
                {
                    differ.Add(alarm.Id.Value);
                }
            }, () => place);
        }

        if (due)
        {
            var closed = _shown.Keys.Where(id => !open.ContainsKey(id)).ToList();
            gone.AddRange(closed.Where(_differed.Contains));
            differ.UnionWith(closed);
            _differed = differ;
        }

        foreach (var ids in Cut(gone))
        {
            yield return new Piece((outgoing, items) =>
            {
                Array.ForEach(ids, id => _shown.Remove(id));
                items.Add(Make(outgoing, ItemKinds.Removed, new RemovedDocument(ItemKinds.Alarm, ids)));
            }, () => place);
        }
    }

    /// <summary>The open alarms of this log.</summary>
    private IEnumerable<Alarm> Open() => services.Data.Alarms.GetActive(AlarmFilter.All, EverythingScope.Instance).Where(a => a.Source.Device is null == (stream == LogStream.Sys));

    private void Show(Alarm alarm, Outgoing outgoing, List<Item> items)
    {
        if (outgoing.Of(alarm) is { } item)
        {
            items.Add(item);
            _shown[alarm.Id.Value] = outgoing.SeesPersonal(alarm.Source.Device?.Value, alarm.RaisedAt);
        }
    }

    private Item Make<T>(Outgoing outgoing, string kind, T document)
    {
        var now = services.Time.GetUtcNow();
        return outgoing.Make(kind, Guid.CreateVersion7(now), now, document);
    }

    private IEnumerable<Piece> Records(LogFollowerBatch batch)
    {
        foreach (var record in batch.Records)
        {
            yield return new Piece((outgoing, items) => Add(record, outgoing, items), () => record.Sequence);
        }

        yield return new Piece(TellSkipped, () => batch.Position);
    }

    private void Add(LogRecord record, Outgoing outgoing, List<Item> items)
    {
        try
        {
            if (Follow(record, outgoing, outgoing.Of(record)) is { } item && (item.Kind != ItemKinds.Event || Admit(record, outgoing, items)))
            {
                items.Add(item);
            }
        }
#pragma warning disable CA1031 // One record that cannot be read must not stop all that come after it.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            FederationLog.RecordNotSent(Logger, ex, record.Envelope.Id, Session.Entry.Link.Id.Value);
        }
    }

    /// <summary>An alarm that the central has open and that the link no longer sees is taken away there: no later change of it will come (spec FED §5).</summary>
    private Item? Follow(LogRecord record, Outgoing outgoing, Item? item)
    {
        if (!HistoryRecordKinds.AlarmKinds.Contains(record.Envelope.Kind))
        {
            return item;
        }

        var body = record.BodyAs<AlarmTransitionBody>(services.Data.Records);
        if (item is not null && body.ClosedAt is null)
        {
            _shown[body.Id] = outgoing.SeesPersonal(body.SourceId, body.RaisedAt);
            return item;
        }

        return _shown.Remove(body.Id) && item is null
            ? outgoing.Make(ItemKinds.Removed, record.Envelope.Id, record.Envelope.Ts, new RemovedDocument(ItemKinds.Alarm, [body.Id]))
            : item;
    }

    /// <summary>The limit counts the events of each second of this site's time, so that a long cut costs nothing: what was not too much when it happened is not too much later.</summary>
    private bool Admit(LogRecord record, Outgoing outgoing, List<Item> items)
    {
        var second = record.Envelope.Ts.ToUnixTimeSeconds();
        if (second != _rate.Second)
        {
            TellSkipped(outgoing, items);
            _rate = (second, 0, 0, default);
        }

        if (_rate.Sent < outgoing.Filter.EventsPerSecond)
        {
            _rate.Sent++;
            return true;
        }

        (_rate.Skipped, _rate.Last) = (_rate.Skipped + 1, record.Envelope.Id);
        return false;
    }

    private void TellSkipped(Outgoing outgoing, List<Item> items)
    {
        if (_rate.Skipped > 0)
        {
            var second = DateTimeOffset.FromUnixTimeSeconds(_rate.Second);
            items.Add(outgoing.Make(ItemKinds.Skipped, _rate.Last, second, new SkippedDocument(second, _rate.Skipped)));
            _rate.Skipped = 0;
        }
    }

    private static string Incarnation(LogStreamEnd end) => end.Stream.ToString(CultureInfo.InvariantCulture);

    private static readonly Dictionary<LogStream, IReadOnlyList<string>> _kinds = new()
    {
        [LogStream.Log] = [RecordKinds.Event, HistoryRecordKinds.AlarmFilter],
        [LogStream.Sys] = [HistoryRecordKinds.SysEvent, HistoryRecordKinds.OperatorNote, HistoryRecordKinds.AlarmFilter],
    };
}
