using System.Runtime.CompilerServices;
using System.Globalization;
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
    : Feed(session, NameOf(stream), services.Time, logger)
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

    /// <summary>The open alarms of this log that the central has from this session.</summary>
    private readonly HashSet<Guid> _shown = [];
    private HashSet<Guid> _differed = [];
    private (long Second, int Sent, int Skipped, Guid Last) _rate;

    public static string NameOf(LogStream stream) => stream == LogStream.Log ? "log" : "sys";

    protected override async Task SendAsync(CancellationToken ct)
    {
        if (current() is null || await services.Reader.GetEndAsync(stream, ct).ConfigureAwait(false) is not { } end)
        {
            return;
        }

        var (from, gap) = await BeginAsync(end, ct).ConfigureAwait(false);
        var incarnation = Incarnation(end);
        var window = Window(incarnation);
        _rate = default;

        await SendAlarmsAsync(window, from - 1, gap, ct).ConfigureAwait(false);
        _at = (incarnation, from - 1);
        int? generation = null;
        var (told, untold, compared) = (services.Time.GetTimestamp(), false, services.Time.GetTimestamp());
        await foreach (var batch in WithPausesAsync(services.Consumers.FollowAsync(stream, _kinds[stream], from, MaxRecords, _poll, ct), ct).ConfigureAwait(false))
        {
            if (batch is not null && (generation ??= batch.Generation) != batch.Generation)
            {
                return;
            }

            // The rights and the filter as they are now, for each batch.
            if (current() is not { } outgoing)
            {
                return;
            }

            var place = batch?.Position ?? _at.Value.Position;
            var items = batch is null ? [] : ItemsOf(batch, outgoing);
            untold |= batch is not null;
            if (untold && (items.Count > 0 || batch is null || services.Time.GetElapsedTime(told) >= _idle))
            {
                (told, untold) = (services.Time.GetTimestamp(), false);
                await window.SendAsync(items, place, ct).ConfigureAwait(false);
                if (services.Time.GetElapsedTime(told) >= _long)
                {
                    _at = (incarnation, place);
                    return;
                }
            }

            _at = (incarnation, place);
            if (services.Time.GetElapsedTime(compared) >= _compare)
            {
                compared = services.Time.GetTimestamp();
                await CompareAsync(window, place, outgoing, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The batches, and <see langword="null"/> whenever none came for a while: the follower itself says nothing when nothing is written.</summary>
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
                    more = await next.WaitAsync(_idle, services.Time, ct).ConfigureAwait(false);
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
    private async Task SendAlarmsAsync(FeedWindow window, long place, GapDocument? gap, CancellationToken ct)
    {
        await Task.Delay(_settle, services.Time, ct).ConfigureAwait(false);
        if (current() is not { } outgoing)
        {
            return;
        }

        var now = services.Time.GetUtcNow();
        List<Item> items = gap is null ? [] : [outgoing.Make(ItemKinds.Gap, Guid.CreateVersion7(now), now, gap)];
        items.Add(outgoing.Make(ItemKinds.SetBegin, Guid.CreateVersion7(now), now, new SetDocument(ItemKinds.Alarm)));
        var open = Open(outgoing);
        items.AddRange(open.Values);
        _shown.Clear();
        _shown.UnionWith(open.Keys);
        _differed = [];
        items.Add(outgoing.Make(ItemKinds.SetEnd, Guid.CreateVersion7(now), now, new SetDocument(ItemKinds.Alarm)));
        await window.SendAsync(items.Select(i => (i, place)), place, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The memory can be behind the log when a set is made, and a record can be unreadable: what differs at two looks is no matter of a moment, and is put right.
    /// </summary>
    private async Task CompareAsync(FeedWindow window, long place, Outgoing outgoing, CancellationToken ct)
    {
        var open = Open(outgoing);
        HashSet<Guid> differ = [.. open.Keys.Except(_shown), .. _shown.Except(open.Keys)];
        var (sure, now) = (differ.Where(_differed.Contains).ToList(), services.Time.GetUtcNow());
        _differed = differ;
        if (sure.Count == 0)
        {
            return;
        }

        List<Item> items = [.. sure.Where(open.ContainsKey).Select(id => open[id])];
        if (sure.Where(_shown.Contains).ToList() is { Count: > 0 } gone)
        {
            items.Add(outgoing.Make(ItemKinds.Removed, Guid.CreateVersion7(now), now, new RemovedDocument(ItemKinds.Alarm, gone)));
        }

        _shown.SymmetricExceptWith(sure);
        await window.SendAsync(items.Select(i => (i, place)), place, ct).ConfigureAwait(false);
    }

    /// <summary>The open alarms of this log that the link sees.</summary>
    private Dictionary<Guid, Item> Open(Outgoing outgoing)
    {
        Dictionary<Guid, Item> open = [];
        foreach (var alarm in services.Data.Alarms.GetActive(AlarmFilter.All, EverythingScope.Instance).Where(a => a.Source.Device is null == (stream == LogStream.Sys)))
        {
            if (outgoing.Of(alarm) is { } item)
            {
                open[alarm.Id.Value] = item;
            }
        }

        return open;
    }

    private List<(Item, long)> ItemsOf(LogFollowerBatch batch, Outgoing outgoing)
    {
        List<(Item, long)> items = [];
        foreach (var record in batch.Records)
        {
            Item? item;
            try
            {
                item = Follow(record, outgoing, outgoing.Of(record));
            }
#pragma warning disable CA1031 // One record that cannot be read must not stop all that come after it.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                FederationLog.RecordNotSent(Logger, ex, record.Envelope.Id, Session.Entry.Link.Id.Value);
                continue;
            }

            if (item is null || (item.Kind == ItemKinds.Event && !Admit(record, outgoing, items)))
            {
                continue;
            }

            items.Add((item, record.Sequence));
        }

        TellSkipped(outgoing, items, batch.Position);
        return items;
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
            _shown.Add(body.Id);
            return item;
        }

        return _shown.Remove(body.Id) && item is null
            ? outgoing.Make(ItemKinds.Removed, record.Envelope.Id, record.Envelope.Ts, new RemovedDocument(ItemKinds.Alarm, [body.Id]))
            : item;
    }

    /// <summary>The limit counts the events of each second of this site's time, so that a long cut costs nothing: what was not too much when it happened is not too much later.</summary>
    private bool Admit(LogRecord record, Outgoing outgoing, List<(Item, long)> items)
    {
        var second = record.Envelope.Ts.ToUnixTimeSeconds();
        if (second != _rate.Second)
        {
            TellSkipped(outgoing, items, record.Sequence - 1);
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

    private void TellSkipped(Outgoing outgoing, List<(Item, long)> items, long after)
    {
        if (_rate.Skipped > 0)
        {
            var second = DateTimeOffset.FromUnixTimeSeconds(_rate.Second);
            items.Add((outgoing.Make(ItemKinds.Skipped, _rate.Last, second, new SkippedDocument(second, _rate.Skipped)), after));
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
