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
{
    /// <summary>A new link begins so many records before the end of the log.</summary>
    public const int Backlog = 10_000;

    private const int MaxRecords = 500;
    private static readonly TimeSpan _poll = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan _again = TimeSpan.FromSeconds(5);

    /// <summary>What is in the log counts in memory after this at the latest.</summary>
    private static readonly TimeSpan _settle = TimeSpan.FromSeconds(2);

    /// <summary>So often the place is told when nothing of the log is for the other site.</summary>
    private static readonly TimeSpan _idle = TimeSpan.FromSeconds(10);

    /// <summary>After waiting so long for the central, this site looks whether the log still has the next record.</summary>
    private static readonly TimeSpan _long = TimeSpan.FromMinutes(1);

    private readonly string _log = NameOf(stream);
    private (string Incarnation, long Position)? _at = session.Peer.Positions.FirstOrDefault(p => p.Log == NameOf(stream)) is { } told ? (told.Incarnation, (long)Math.Min(told.Position_, long.MaxValue)) : null;
    private volatile FeedWindow? _window;
    private CancellationTokenSource _look = new();
    private (long Second, int Sent, int Skipped, Guid Last) _rate;

    public static string NameOf(LogStream stream) => stream == LogStream.Log ? "log" : "sys";

    public void Stored(Position position)
    {
        if (position.Log == _log)
        {
            _window?.Stored(position);
        }
    }

    /// <summary>What may leave has changed: the open alarms are sent anew, and the log is followed from the same place on.</summary>
    public void SendAlarmsAgain() => Volatile.Read(ref _look).Cancel();

    public async Task RunAsync(CancellationToken ct)
    {
        while (true)
        {
            // No handle of it is made, and who asks for another look may still hold an old one: nobody disposes it.
            var look = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Volatile.Write(ref _look, look);
            try
            {
                await FollowAsync(look.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && look.IsCancellationRequested)
            {
                _rate = default;
                continue;
            }
#pragma warning disable CA1031 // Whatever the log says: the link stands, and this site tries again.
            catch (Exception ex) when (!ct.IsCancellationRequested)
#pragma warning restore CA1031
            {
                FederationLog.FeedFailed(logger, ex, session.Entry.Link.Id.Value, _log);
            }

            await Task.Delay(_again, services.Time, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Follows the log until something asks for a new look at where it stands.</summary>
    private async Task FollowAsync(CancellationToken ct)
    {
        if (current() is null || await services.Reader.GetEndAsync(stream, ct).ConfigureAwait(false) is not { } end)
        {
            return;
        }

        var (from, gap) = await BeginAsync(end, ct).ConfigureAwait(false);
        var incarnation = Incarnation(end);
        if (_window is not { } window || window.Incarnation != incarnation)
        {
            _window = window = new FeedWindow(session, _log, incarnation);
        }

        await SendAlarmsAsync(window, from - 1, gap, ct).ConfigureAwait(false);
        _at = (incarnation, from - 1);
        int? generation = null;
        var told = services.Time.GetTimestamp();
        await foreach (var batch in services.Consumers.FollowAsync(stream, _kinds[stream], from, MaxRecords, _poll, ct).ConfigureAwait(false))
        {
            if ((generation ??= batch.Generation) != batch.Generation)
            {
                return;
            }

            // The rights and the filter as they are now, for each batch.
            if (current() is not { } outgoing)
            {
                return;
            }

            var items = ItemsOf(batch, outgoing);
            if (items.Count > 0 || services.Time.GetElapsedTime(told) >= _idle)
            {
                told = services.Time.GetTimestamp();
                await window.SendAsync(items, batch.Position, ct).ConfigureAwait(false);
                if (services.Time.GetElapsedTime(told) >= _long)
                {
                    _at = (incarnation, batch.Position);
                    return;
                }
            }

            _at = (incarnation, batch.Position);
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
            (from, gap) = (Math.Max(1, end.ResumeFrom), new GapDocument(_log, true, 0));
        }
        else
        {
            var first = await services.Reader.FindSequenceAsync(stream, null, DateTimeOffset.UnixEpoch, ct).ConfigureAwait(false) ?? end.LastSequence + 1;
            if (first <= at.Position + 1)
            {
                return (at.Position + 1, null);
            }

            (from, gap) = (first, new GapDocument(_log, false, first - at.Position - 1));
        }

        FederationLog.Gap(logger, session.Entry.Link.Id.Value, _log, gap.Records, gap.Replaced);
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
        items.AddRange(services.Data.Alarms.GetActive(new AlarmFilter(), EverythingScope.Instance).Where(a => a.Source.Device is null == (stream == LogStream.Sys)).Select(outgoing.Of).OfType<Item>());
        items.Add(outgoing.Make(ItemKinds.SetEnd, Guid.CreateVersion7(now), now, new SetDocument(ItemKinds.Alarm)));
        await window.SendAsync(items.Select(i => (i, place)), place, ct).ConfigureAwait(false);
    }

    private List<(Item, long)> ItemsOf(LogFollowerBatch batch, Outgoing outgoing)
    {
        List<(Item, long)> items = [];
        foreach (var record in batch.Records)
        {
            Item? item;
            try
            {
                item = outgoing.Of(record);
            }
#pragma warning disable CA1031 // One record that cannot be read must not stop all that come after it.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                FederationLog.RecordNotSent(logger, ex, record.Envelope.Id, session.Entry.Link.Id.Value);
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
