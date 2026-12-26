using System.Threading.Channels;
using JournalEvent = Watchpoint.Events.Contracts.JournalEvent;
using Watchpoint.Events.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Time;
using Watchpoint.Model.Contracts;

namespace Watchpoint.Events.Internal.Live;

/// <summary>The filter of a live subscription: the fields of <see cref="EventQuery"/> without a time range, plus <see cref="IncludeHealth"/> (spec EVT §8).</summary>
/// <param name="Categories">The categories, or all.</param>
/// <param name="Kinds">The kinds: exact, or a prefix with a trailing <c>.*</c>.</param>
/// <param name="MinSeverity">The lowest severity.</param>
/// <param name="LocationsSubtree">The locations whose subtrees are matched.</param>
/// <param name="Servers">The servers.</param>
/// <param name="Entities">The devices or servers.</param>
/// <param name="IncludeHealth">Whether health events are included.</param>
/// <param name="IncludeAlarmActivity">Whether alarm records are included.</param>
/// <param name="IncludeCommandActivity">Whether command records are included.</param>
internal sealed record EventFilter(
    IReadOnlyList<EventCategory>? Categories = null,
    IReadOnlyList<string>? Kinds = null,
    Severity? MinSeverity = null,
    IReadOnlyList<LocationId>? LocationsSubtree = null,
    IReadOnlyList<ServerId>? Servers = null,
    IReadOnlyList<Guid>? Entities = null,
    bool IncludeHealth = true,
    bool IncludeAlarmActivity = false,
    bool IncludeCommandActivity = false)
{
    /// <summary>Returns whether an event matches the filter.</summary>
    /// <param name="e">The event.</param>
    /// <returns><see langword="true"/> when it matches.</returns>
    public bool Matches(JournalEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if ((e.Category == EventCategory.Health && !IncludeHealth)
            || (e.Category == EventCategory.Alarm && !IncludeAlarmActivity)
            || (e.Category == EventCategory.Command && !IncludeCommandActivity))
        {
            return false;
        }

        if (Categories is { Count: > 0 } && !Categories.Contains(e.Category))
        {
            return false;
        }

        if (MinSeverity is { } min && e.Severity < min)
        {
            return false;
        }

        if (Kinds is { Count: > 0 } && !Kinds.Any(k => KindMatches(k, e.Kind)))
        {
            return false;
        }

        if (Entities is { Count: > 0 } && (e.Source is null || !Entities.Contains(e.Source.EntityId)))
        {
            return false;
        }

        if (Servers is { Count: > 0 } && (e.Source?.ServerId is not { } sv || !Servers.Contains(sv)))
        {
            return false;
        }

        if (LocationsSubtree is { Count: > 0 })
        {
            var path = e.Source is { } s ? (s.LocationPath.Count > 0 ? s.LocationPath : s.LocationId is { } l ? [l] : []) : [];
            return path.Any(LocationsSubtree.Contains);
        }

        return true;
    }

    private static bool KindMatches(string pattern, string kind) =>
        pattern.EndsWith(".*", StringComparison.Ordinal)
            ? kind.StartsWith(pattern[..^1], StringComparison.Ordinal)
            : string.Equals(pattern, kind, StringComparison.Ordinal);
}

/// <summary>A live subscription: the snapshot first, then the deltas (spec EVT §8). Not coalescable.</summary>
internal sealed class EventsSubscription : IDisposable
{
    private readonly EventsTopic _topic;

    internal EventsSubscription(EventsTopic topic, EventFilter filter, Func<JournalEvent, bool> visible, Channel<JournalEvent> channel)
    {
        _topic = topic;
        Filter = filter;
        Visible = visible;
        Channel = channel;
    }

    /// <summary>Gets the filter.</summary>
    public EventFilter Filter { get; }

    /// <summary>Gets the predicate of the caller's scope and permissions.</summary>
    public Func<JournalEvent, bool> Visible { get; }

    /// <summary>Gets the channel the deltas are written to.</summary>
    public Channel<JournalEvent> Channel { get; }

    public void Dispose() => _topic.Remove(this);
}

/// <summary>The live topic <c>events</c>: matches published events against subscriptions and builds the snapshot.</summary>
internal sealed class EventsTopic(IEventJournal journal, TimeProvider time, EventsMetrics? metrics = null, IHistoryWindow? window = null, UnstoredEvents? unstored = null)
{
    /// <summary>How long a snapshot waits for the events of before this node followed the log.</summary>
    internal static readonly TimeSpan EarlierWithin = TimeSpan.FromSeconds(5);

    private readonly RecentEvents _recent = new(time);
    private Task _reading = Task.CompletedTask;
    private bool _earlierRead;
    private readonly List<EventsSubscription> _subscriptions = [];
    private readonly object _gate = new();

    private static DateTimeOffset Later(DateTimeOffset from, DateTimeOffset? oldest) => oldest is { } limit && limit > from ? limit : from;

    /// <summary>Subscribes to events.</summary>
    /// <param name="filter">The filter.</param>
    /// <param name="visible">Whether the caller may see an event (scope and system event permission).</param>
    /// <returns>The subscription; dispose it to unsubscribe.</returns>
    public EventsSubscription Subscribe(EventFilter filter, Func<JournalEvent, bool>? visible = null)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var subscription = new EventsSubscription(this, filter, visible ?? (_ => true), Channel.CreateUnbounded<JournalEvent>());
        lock (_gate)
        {
            _subscriptions.Add(subscription);
        }

        metrics?.SubscriptionOpened();
        return subscription;
    }

    /// <summary>Delivers an event to every matching subscription.</summary>
    /// <param name="e">The event.</param>
    /// <returns>The number of subscriptions it was delivered to.</returns>
    public int Publish(JournalEvent e)
    {
        EventsSubscription[] targets;
        lock (_gate)
        {
            // Together: one who subscribes now either gets it as a delta or finds it among the recent ones.
            _recent.Add(e);
            targets = [.. _subscriptions];
        }

        var delivered = 0;
        foreach (var s in targets)
        {
            if (s.Filter.Matches(e) && s.Visible(e) && s.Channel.Writer.TryWrite(e))
            {
                delivered++;
            }
        }

        return delivered;
    }

    /// <summary>
    /// Returns the snapshot: the last 200 matching events, most recent first, from the history and from what the history has not written yet. Without the history it is
    /// what this node remembers. Some of these events may come as deltas too: they were published after the client had subscribed.
    /// </summary>
    /// <param name="subscription">The subscription.</param>
    /// <param name="query">A query carrying the caller's scope and permissions; its range is replaced.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The events, or an error.</returns>
    public async Task<Result<IReadOnlyList<JournalEvent>>> SnapshotAsync(EventsSubscription subscription, Contracts.EventQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        ArgumentNullException.ThrowIfNull(query);
        var f = subscription.Filter;
        var now = time.GetUtcNow();
        var q = query with
        {
            // The backfill is cut like a query: what lies behind the history window is not sent.
            From = Later(now.AddSeconds(1) - TimeSpan.FromDays(EventJournalLimits.MaxQueryDays), window?.OldestShown),
            To = now.AddSeconds(1),
            Categories = f.Categories ?? [.. Enum.GetValues<EventCategory>().Where(c => c != EventCategory.Health || f.IncludeHealth)],
            Kinds = f.Kinds,
            MinSeverity = f.MinSeverity,
            LocationsSubtree = f.LocationsSubtree,
            Servers = f.Servers,
            Entities = f.Entities,
            IncludeAlarmActivity = f.IncludeAlarmActivity,
            IncludeCommandActivity = f.IncludeCommandActivity,
            Descending = true,
        };
        await ReadEarlierAsync(ct).ConfigureAwait(false);

        // First the history, then the recent ones: one that is written in between is in both, never in neither.
        var page = await journal.QueryAsync(q, new PageRequest(EventJournalLimits.LiveSnapshotSize), ct).ConfigureAwait(false);
        var recent = _recent.All().Where(e => e.ReceivedTime >= q.From && f.Matches(e) && subscription.Visible(e)).ToList();
        if (!page.TryGetValue(out var events, out var error))
        {
            if (recent.Count == 0)
            {
                return error;
            }

            return Result.Success<IReadOnlyList<JournalEvent>>(Newest(recent));
        }

        // Where both have one, the history's: something in it may have been erased since.
        return Result.Success<IReadOnlyList<JournalEvent>>(Newest(events.Items.Where(f.Matches).Concat(recent).DistinctBy(e => e.Id)));
    }

    private static List<JournalEvent> Newest(IEnumerable<JournalEvent> events) =>
        [.. events.OrderByDescending(e => e.ReceivedTime).ThenByDescending(e => e.Id).Take(EventJournalLimits.LiveSnapshotSize)];

    /// <summary>What was recorded before this node followed the log is read once, for all the clients that ask meanwhile; again at the next snapshot when the log did not answer.</summary>
    private async Task ReadEarlierAsync(CancellationToken ct)
    {
        if (unstored is null)
        {
            return;
        }

        Task reading;
        lock (_gate)
        {
            if (_earlierRead)
            {
                return;
            }

            if (_reading.IsCompleted)
            {
                _reading = Task.Run(() => FillAsync(unstored), CancellationToken.None);
            }

            reading = _reading;
        }

        try
        {
            await reading.WaitAsync(EarlierWithin, time, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // The client gets what there is; a later one the rest.
        }
    }

    private async Task FillAsync(UnstoredEvents unstored)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30), time);
        try
        {
            if (await unstored.ReadAsync(limit.Token).ConfigureAwait(false) is { } events)
            {
                lock (_gate)
                {
                    foreach (var e in events)
                    {
                        _recent.Add(e);
                    }

                    _earlierRead = true;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Too slow: the next snapshot tries again.
        }
    }

    /// <summary>
    /// Replays the partition records after <paramref name="afterSequence"/> that match the subscription, for a client that reconnects
    /// within the log retention (spec EVT §8). Records of the system stream carry no resumable sequence and are not replayed.
    /// </summary>
    /// <param name="subscription">The subscription.</param>
    /// <param name="reader">The event log reader.</param>
    /// <param name="projector">The record projector.</param>
    /// <param name="afterSequence">The last log sequence the client received.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The missed events in log order, or <c>events.live.resume_expired</c>.</returns>
    public static async Task<Result<IReadOnlyList<JournalEvent>>> ResumeAsync(
        EventsSubscription subscription, Watchpoint.Pipeline.Contracts.IEventLogReader reader, RecordProjector projector, long afterSequence, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(projector);
        var first = await reader.GetFirstAvailableSequenceAsync(ct).ConfigureAwait(false);
        if (afterSequence + 1 < first)
        {
            return EventErrors.ResumeExpired(first);
        }

        var last = await reader.GetLastSequenceAsync(ct).ConfigureAwait(false);
        HashSet<int> partitions = [.. Enumerable.Range(0, Watchpoint.Pipeline.Contracts.Partitioning.PartitionCount)];
        List<JournalEvent> missed = [];
        await foreach (var record in reader.ReadPartitionsAsync(partitions, afterSequence + 1, ct).ConfigureAwait(false))
        {
            if (record.Sequence > last)
            {
                break;
            }

            if (RecordProjector.IsJournalKind(record.Envelope.Kind) && projector.Project(record) is { } e && subscription.Filter.Matches(e) && subscription.Visible(e))
            {
                missed.Add(e);
            }
        }

        return Result.Success<IReadOnlyList<JournalEvent>>(missed);
    }

    internal void Remove(EventsSubscription subscription)
    {
        lock (_gate)
        {
            if (_subscriptions.Remove(subscription))
            {
                subscription.Channel.Writer.TryComplete();
                metrics?.SubscriptionClosed();
            }
        }
    }
}
