using System.Collections.Concurrent;
using System.Globalization;
using Cronos;
using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Time;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Scheduling;

/// <summary>Provider of site and location geo coordinates (spec SCH §5).</summary>
public interface ILocationGeoProvider
{
    /// <summary>Gets the geo coordinates for a location or site (null location = site).</summary>
    GeoPoint? GetGeoPoint(LocationId? location);
}

/// <summary>Default geo provider.</summary>
public sealed class DefaultLocationGeoProvider(GeoPoint? siteGeo = null) : ILocationGeoProvider
{
    private readonly ConcurrentDictionary<LocationId, GeoPoint> _locations = new();

    /// <summary>Gets or sets the site geo point.</summary>
    public GeoPoint? SiteGeo { get; set; } = siteGeo;

    /// <summary>Sets a location geo point.</summary>
    public void SetLocation(LocationId id, GeoPoint point) => _locations[id] = point;

    /// <inheritdoc/>
    public GeoPoint? GetGeoPoint(LocationId? location)
    {
        if (location.HasValue)
        {
            return _locations.TryGetValue(location.Value, out var pt) ? pt : SiteGeo;
        }

        return SiteGeo;
    }
}

/// <summary>
/// Implementation of ITimeTriggerService (spec SCH §5).
/// Uses min-heap driven by TimeProvider, persists trigger_state, handles catch-up, clock jumps. In a cluster it is active on the node that
/// holds the lease <c>scheduler</c> only (<see cref="Internal.SchedulerRunner"/>); on the others registrations wait. The callbacks run
/// through a <see cref="ITriggerDispatcher"/>, those of one trigger one after the other.
/// </summary>
public sealed class TimeTriggerService : ITimeTriggerService, IDisposable
{
    /// <summary>How late an occurrence of a <see cref="MissedPolicy.Skip"/> trigger may still fire: longer than a restart or a takeover takes.</summary>
    public static readonly TimeSpan SkipGrace = TimeSpan.FromMinutes(2);

    /// <summary>The time between two tries of a <see cref="MissedPolicy.FireOnce"/> callback that failed.</summary>
    public static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(1);

    /// <summary>How long a callback may take; then its token is cancelled, and it counts as failed.</summary>
    public static readonly TimeSpan CallbackLimit = TimeSpan.FromMinutes(10);

    // So many wait for the callback before them; it is a fault when there are more. Of a FireOnce trigger none may get lost while the database is away for hours.
    private const int MostWaiting = 100;

    // So many missed occurrences are counted; of a longer time only the last day is gone through. So many of a FireOnce trigger wait at most.
    private const int CountedInFull = 10_000;

    // Timers take at most about 49 days: a longer wait goes in steps.
    private static readonly TimeSpan _longestWait = TimeSpan.FromDays(1);

    private readonly TimeProvider _clock;
    private readonly ICalendarService _calendarService;
    private readonly ITriggerStateStore _stateStore;
    private readonly ILocationGeoProvider _geoProvider;
    private readonly ITriggerDispatcher _defaultDispatcher;
    private readonly ILogger<TimeTriggerService> _logger;

    private readonly Lock _gate = new();
    private readonly PriorityQueue<TriggerEntry, DateTimeOffset> _heap = new();
    private readonly Dictionary<(string, string), TriggerEntry> _registrations = new();
    private readonly Dictionary<(string, string), Lane> _lanes = new();
    private readonly HashSet<Task> _running = [];
    private readonly CancellationTokenSource _closed = new();
    private readonly CancellationTokenSource _cut = new();

    private ITimer? _timer;
    private DateTimeOffset _lastObservedTime;
    private bool _disposed;
    private bool _active;
    private int _activation;
    private CancellationToken _lost;

    /// <summary>Creates a TimeTriggerService; with <paramref name="active"/> false nothing fires before <see cref="ActivateAsync"/>.</summary>
    public TimeTriggerService(
        TimeProvider clock,
        ICalendarService calendarService,
        ITriggerStateStore stateStore,
        ILocationGeoProvider geoProvider,
        ILogger<TimeTriggerService> logger,
        ITriggerDispatcher? defaultDispatcher = null,
        bool active = true)
    {
        _active = active;
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _calendarService = calendarService ?? throw new ArgumentNullException(nameof(calendarService));
        _stateStore = stateStore ?? throw new ArgumentNullException(nameof(stateStore));
        _geoProvider = geoProvider ?? throw new ArgumentNullException(nameof(geoProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _defaultDispatcher = defaultDispatcher ?? new PoolTriggerDispatcher();

        _lastObservedTime = _clock.GetUtcNow();
        _calendarService.Changed += OnCalendarChanged;
    }

    /// <inheritdoc/>
    public IDisposable Register(
        string owner,
        string key,
        TriggerSpec spec,
        MissedPolicy missed,
        Func<TriggerFired, CancellationToken, ValueTask> callback)
    {
        return RegisterCore(owner, key, spec, missed, _defaultDispatcher, callback);
    }

    /// <summary>Registers with a custom dispatcher (e.g. partition dispatcher).</summary>
    public IDisposable RegisterWithDispatcher(
        string owner,
        string key,
        TriggerSpec spec,
        MissedPolicy missed,
        ITriggerDispatcher dispatcher,
        Func<TriggerFired, CancellationToken, ValueTask> callback)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        return RegisterCore(owner, key, spec, missed, dispatcher, callback);
    }

    private UnregisterDisposable RegisterCore(
        string owner,
        string key,
        TriggerSpec spec,
        MissedPolicy missed,
        ITriggerDispatcher dispatcher,
        Func<TriggerFired, CancellationToken, ValueTask> callback)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(callback);

        if (spec is TriggerSpec.Every every && every.Interval < TimeSpan.FromSeconds(1))
        {
            throw new ArgumentException("Every trigger interval must be >= PT1S", nameof(spec));
        }

        var (expression, zone) = spec is TriggerSpec.Cron cron ? (ReadCron(cron), GetTimeZone(cron.TimeZone)) : (null, TimeZoneInfo.Utc);
        TriggerEntry entry;
        bool active;
        lock (_gate)
        {
            // The same trigger registered again: what fired for the one before it stays fired, also while its callback still runs.
            if (!_lanes.TryGetValue((owner, key), out var lane) || lane.Spec != spec)
            {
                // Another definition: what fired for the old one does not fire again, but its times say nothing about those between them.
                var before = lane;
                _lanes[(owner, key)] = lane = new Lane((owner, key), spec) { Definition = DefinitionOf(spec) };
                lane.Fired = lane.Handled = before?.Handled.Ends() ?? FiredTimes.None;
                if (before?.Running is { } running)
                {
                    lane.Fired = lane.Fired.With([new FiredRange(running, running)], _clock.GetUtcNow());
                }
            }

            entry = new TriggerEntry(owner, key, spec, missed, callback, dispatcher, lane, _clock.GetUtcNow()) { Cron = expression, Zone = zone };
            if (_registrations.TryGetValue((owner, key), out var replaced))
            {
                replaced.IsCancelled = true;
            }

            _registrations[(owner, key)] = entry;
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                SchedulingLog.TriggerRegistered(_logger, owner, key, spec.GetType().Name);
            }

            ComputeNext(entry, _clock.GetUtcNow());
            RescheduleTimerLocked();
            active = _active;
        }

        if (active)
        {
            _ = LoadAsync(entry);
        }

        return new UnregisterDisposable(this, entry);
    }

    /// <inheritdoc/>
    public DateTimeOffset? NextFire(string owner, string key)
    {
        lock (_gate)
        {
            return _registrations.TryGetValue((owner, key), out var entry) ? entry.NextFireTime : null;
        }
    }

    /// <summary>
    /// This node fires the triggers from now on (spec SCH §5): what was missed since the stored state is caught up, by policy.
    /// </summary>
    /// <param name="lost">Cancelled when another node may fire them: running callbacks get it.</param>
    /// <returns>A task that ends when the stored state of every registration is read.</returns>
    public Task ActivateAsync(CancellationToken lost)
    {
        lock (_gate)
        {
            if (_closed.IsCancellationRequested)
            {
                return Task.CompletedTask;
            }

            _active = true;
            _activation++;
            _lost = lost;
            var now = _clock.GetUtcNow();
            _lastObservedTime = now;
            foreach (var entry in _registrations.Values)
            {
                // Another node may have fired since: only the store knows.
                entry.Loaded = false;
                entry.IsDone = false;
                entry.Lane.Fired = entry.Lane.Handled;
                entry.Lane.Open.Clear();
                entry.Lane.Retrying.Clear();
            }

            RebuildHeapLocked(now);
            RescheduleTimerLocked();
        }

        return RefreshAsync();
    }

    /// <summary>Nothing fires any more on this node; the registrations stay.</summary>
    public void Deactivate()
    {
        lock (_gate)
        {
            _active = false;
            _activation++;
            _heap.Clear();
            RescheduleTimerLocked();
        }
    }

    /// <summary>The node stops: nothing fires any more, and what waits for its turn stays open for the next node or the next start.</summary>
    internal void Close()
    {
        Deactivate();
        _closed.Cancel();
    }

    /// <summary>Tells the callbacks that still run to end.</summary>
    internal void Cut() => _cut.Cancel();

    /// <summary>Waits until no callback runs any more and what they did is stored.</summary>
    /// <param name="ct">Ends the wait.</param>
    /// <returns>Whether nothing runs any more.</returns>
    internal async Task<bool> IdleAsync(CancellationToken ct)
    {
        Task all;
        lock (_gate)
        {
            all = Task.WhenAll(_running);
        }

        await all.WaitAsync(ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        return all.IsCompleted;
    }

    /// <summary>Reads the stored state of the registrations that do not have it yet (the store did not answer).</summary>
    /// <returns>A task.</returns>
    public Task RefreshAsync()
    {
        List<TriggerEntry> entries;
        lock (_gate)
        {
            entries = _active ? [.. _registrations.Values.Where(e => !e.Loaded)] : [];
        }

        return Task.WhenAll(entries.Select(LoadAsync));
    }

    /// <summary>
    /// Processes all triggers due at or before the given instant (testable directly without timer).
    /// </summary>
    public DateTimeOffset? ProcessDue(DateTimeOffset now)
    {
        List<Item> due = [];

        lock (_gate)
        {
            if (_disposed || !_active)
            {
                return null;
            }

            var delta = (_lastObservedTime - now).TotalMilliseconds;
            if (delta > 60_000)
            {
                SchedulingLog.ClockJumpDetected(_logger, delta);

                // It was set back at some time since the last look, at most a minute ago: what was planned since then is due.
                RebuildHeapLocked(now - SkipGrace);
            }

            _lastObservedTime = now;

            while (_heap.TryPeek(out var entry, out var fireTime) && fireTime <= now)
            {
                _heap.Dequeue();

                // Without its state it is not known whether another node fired it: LoadAsync comes back to it.
                if (entry.IsCancelled || entry.IsDone || !entry.Loaded || entry.NextFireTime != fireTime)
                {
                    continue;
                }

                // The machine may have stood still over several of them.
                var occurrence = entry is { Missed: MissedPolicy.FireLast, Spec: not TriggerSpec.At }
                    ? LastUpTo(entry, new Occurrence(fireTime), now) : new Occurrence(fireTime);
                due.Add(new Item(entry, FiredOf(entry, occurrence, now, catchUp: false), OpenFrom(entry, occurrence, now), _lost));
                MarkFired(entry, occurrence.At);
                ComputeNext(entry, now);
            }

            RescheduleTimerLocked();
        }

        foreach (var item in due)
        {
            Fire(item);
        }

        lock (_gate)
        {
            return _heap.TryPeek(out _, out var next) ? next : null;
        }
    }

    /// <summary>
    /// Reads up to when a trigger was handled and fires what was missed since then: once for <see cref="MissedPolicy.FireOnce"/>, and for
    /// <see cref="MissedPolicy.Skip"/> only what is younger than <see cref="SkipGrace"/>.
    /// </summary>
    private async Task LoadAsync(TriggerEntry entry)
    {
        try
        {
            int activation;
            lock (_gate)
            {
                activation = _activation;
            }

            var stored = await _stateStore.GetAsync(entry.Owner, entry.Key, CancellationToken.None).ConfigureAwait(false);
            DateTimeOffset now;
            List<Item> missed;
            lock (_gate)
            {
                now = _clock.GetUtcNow();
                if (!_active || _activation != activation || entry.IsCancelled || entry.Loaded)
                {
                    return;
                }

                entry.Loaded = true;
                var handled = stored?.HandledUpTo ?? entry.RegisteredAt;
                entry.Lane.Handled = entry.Lane.Handled.With(stored?.FiredFor(entry.Lane.Definition).Ranges ?? [], handled < now ? handled : now);
                entry.Lane.Fired = entry.Lane.Fired.With(entry.Lane.Handled.Ranges, handled < now ? handled : now);
                missed = MissedLocked(entry, stored, handled, now);

                // Only now: with each one that is marked, old ranges can become one, over others that are open.
                foreach (var item in missed)
                {
                    MarkFired(entry, item.Fired.ScheduledAt);
                }

                ComputeNext(entry, now);
                RescheduleTimerLocked();
            }

            foreach (var item in missed)
            {
                SchedulingLog.CatchUpFired(_logger, entry.Owner, entry.Key, item.Fired.ScheduledAt);
                Fire(item);
            }

            if (missed.Count == 0 && stored is null && entry.Spec is not TriggerSpec.At)
            {
                // New: what comes from now on counts, also when the node is down before the first occurrence.
                await StoreAsync(entry, now, null).ConfigureAwait(false);
            }
        }
#pragma warning disable CA1031 // Read again by the next refresh; what is due meanwhile fires then.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            SchedulingLog.TriggerStateFailed(_logger, ex, entry.Owner, entry.Key);
        }
    }

    /// <summary>What did not fire up to now, or fired and did not succeed.</summary>
    private List<Item> MissedLocked(TriggerEntry entry, TriggerState? stored, DateTimeOffset handled, DateTimeOffset now)
    {
        List<Item> missed = [];
        if (entry.Spec is TriggerSpec.At at)
        {
            entry.IsDone = entry.Lane.Fired.Around(at.Utc) is not null;
            if (!entry.IsDone && at.Utc <= now)
            {
                entry.IsDone = true;
                if (entry.Missed != MissedPolicy.Skip || now - at.Utc <= SkipGrace)
                {
                    Add(new Occurrence(at.Utc), catchUp: true);
                }
            }

            return missed;
        }

        // A time ahead of the clock was written while the clock was wrong.
        var from = handled > now ? now : handled;
        if (entry.Missed == MissedPolicy.Skip && from < now - SkipGrace)
        {
            from = now - SkipGrace;
        }

        // Later ones succeeded: these had failed and were still open. Each counts for itself, as it did before.
        if (entry.Missed == MissedPolicy.FireOnce && stored?.Definition == entry.Lane.Definition
            && stored.Fired.LastOrDefault(f => f.From <= now) is { } last)
        {
            while (missed.Count < CountedInFull && NextUnfired(entry, from) is { } open && open < last.To && open <= now)
            {
                Add(new Occurrence(open), catchUp: false);
                from = open;
            }

            from = last.To > now ? now : last.To > from ? last.To : from;
        }

        if (NextUnfired(entry, from) is { } occurrence && occurrence <= now)
        {
            Add(entry.Missed == MissedPolicy.FireLast ? LastUpTo(entry, new Occurrence(occurrence), now) : new Occurrence(occurrence), catchUp: true);
        }

        return missed;

        void Add(Occurrence planned, bool catchUp) =>
            missed.Add(new Item(entry, FiredOf(entry, planned, now, catchUp), catchUp ? OpenFrom(entry, planned, now) : planned.At, _lost));
    }

    private static TriggerFired FiredOf(TriggerEntry entry, Occurrence occurrence, DateTimeOffset now, bool catchUp) =>
        new(entry.Owner, entry.Key, occurrence.At, now, catchUp, occurrence.LeftOut, occurrence.Since);

    /// <summary>
    /// From when on an occurrence is open until its callback succeeds. One call of a <see cref="MissedPolicy.FireOnce"/> trigger stands for all up to now:
    /// if it is lost after later ones succeeded, the last of them is asked for, not each.
    /// </summary>
    private DateTimeOffset OpenFrom(TriggerEntry entry, Occurrence occurrence, DateTimeOffset now) =>
        entry.Missed == MissedPolicy.FireOnce ? LastUpTo(entry, occurrence, now).At : occurrence.Since ?? occurrence.At;

    /// <summary>The last occurrence up to a time, and how many there are before it.</summary>
    private Occurrence LastUpTo(TriggerEntry entry, Occurrence first, DateTimeOffset now)
    {
        var last = first;
        for (var after = first.At; NextUnfired(entry, after) is { } next && next <= now && next > after;)
        {
            last = new Occurrence(next, last.LeftOut + 1, first.At);
            after = last.LeftOut == CountedInFull && next < now - _longestWait ? now - _longestWait : next;
        }

        return last;
    }

    private void MarkFired(TriggerEntry entry, DateTimeOffset planned)
    {
        entry.IsDone = entry.Spec is TriggerSpec.At;
        entry.Lane.Fired = entry.Lane.Fired.With(planned, after => After(entry, after), _clock.GetUtcNow());
    }

    private void OnCalendarChanged(object? sender, CalendarChangedEventArgs e)
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            foreach (var entry in _registrations.Values)
            {
                if (entry.Spec is TriggerSpec.CalendarEdge edge &&
                    string.Equals(edge.CalendarKey, e.CalendarKey, StringComparison.Ordinal))
                {
                    if (DefinitionOf(edge) is var definition && definition != entry.Lane.Definition)
                    {
                        entry.Lane.Definition = definition;
                        entry.Lane.Fired = entry.Lane.Fired.Ends();
                        entry.Lane.Handled = entry.Lane.Handled.Ends();
                    }

                    // What is due already is fired in a moment.
                    if (!(entry.NextFireTime <= now))
                    {
                        ComputeNext(entry, now);
                    }
                }
            }

            RescheduleTimerLocked();
        }
    }

    private void OnTimerElapsed(object? state)
    {
        ProcessDue(_clock.GetUtcNow());
    }

    /// <summary>Puts an occurrence into the lane of its trigger, which runs them one after the other.</summary>
    private void Fire(Item item)
    {
        var (entry, fired) = (item.Entry, item.Fired);
        SchedulingMetrics.TriggerLateness.Record(Math.Max(0, (fired.FiredAt - fired.ScheduledAt).TotalMilliseconds));
        lock (_gate)
        {
            var lane = entry.Lane;
            if (entry.Missed == MissedPolicy.FireLast)
            {
                // The last one counts: it takes over those that failed, and what is too much.
                foreach (var failed in lane.Retrying)
                {
                    MergeLocked(failed, item);
                }

                lane.Retrying.Clear();
                if (lane.Waiting.Count >= MostWaiting)
                {
                    MergeLocked(lane.Waiting.Last!.Value, item);
                    lane.Waiting.RemoveLast();
                }
            }
            else if (lane.Waiting.Count >= (entry.Missed == MissedPolicy.FireOnce ? CountedInFull : MostWaiting))
            {
                SchedulingLog.TriggerLeftOut(_logger, entry.Owner, entry.Key, fired.ScheduledAt);
                return;
            }

            lane.Open.Add(item);
            if (!EnqueueLocked(lane, item))
            {
                return;
            }
        }

        _ = RunLaneAsync(entry.Lane);
    }

    /// <summary>Puts an occurrence behind those that wait.</summary>
    /// <returns>Whether the lane has to be started.</returns>
    private static bool EnqueueLocked(Lane lane, Item item)
    {
        lane.Waiting.AddLast(item);
        if (lane.Runs)
        {
            return false;
        }

        lane.Runs = true;
        return true;
    }

    /// <summary>An occurrence of a <see cref="MissedPolicy.FireLast"/> trigger goes into a later one, which says so.</summary>
    private static void MergeLocked(Item earlier, Item later)
    {
        var since = earlier.Fired.LeftOutSince ?? earlier.Fired.ScheduledAt;
        later.Fired = later.Fired with
        {
            LeftOut = later.Fired.LeftOut + earlier.Fired.LeftOut + 1,
            LeftOutSince = later.Fired.LeftOutSince < since ? later.Fired.LeftOutSince : since,
        };
        later.OpenFrom = later.OpenFrom < earlier.OpenFrom ? later.OpenFrom : earlier.OpenFrom;
        earlier.Entry.Lane.Open.Remove(earlier);
    }

    private async Task RunLaneAsync(Lane lane)
    {
        while (true)
        {
            Item item;
            var over = new TaskCompletionSource();
            lock (_gate)
            {
                if (lane.Waiting.First is not { } first)
                {
                    lane.Runs = false;
                    ForgetLocked(lane);
                    return;
                }

                item = first.Value;
                lane.Waiting.RemoveFirst();
                if (item.Failed && GiveToNextLocked(lane, item))
                {
                    continue;
                }

                lane.Running = item.Fired.ScheduledAt;
                _running.Add(over.Task);
            }

            await RunAsync(item).ConfigureAwait(false);
            lock (_gate)
            {
                lane.Running = null;
                _running.Remove(over.Task);
            }

            over.TrySetResult();
        }
    }

    /// <summary>Whether a later one waits that takes over one that failed.</summary>
    private static bool GiveToNextLocked(Lane lane, Item failed)
    {
        if (failed.Entry.Missed != MissedPolicy.FireLast || lane.Waiting.First is not { } next)
        {
            return false;
        }

        MergeLocked(failed, next.Value);
        return true;
    }

    /// <summary>One that failed is tried again a minute later, behind those that wait then: it never keeps them from running.</summary>
    private async Task RetryAsync(Lane lane, Item item)
    {
        try
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(item.Lost, _closed.Token);
            await Task.Delay(RetryDelay, _clock, stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // It stays open: the next node or the next start fires it.
            lock (_gate)
            {
                lane.Retrying.Remove(item);
                ForgetLocked(lane);
            }

            return;
        }

        lock (_gate)
        {
            if (!lane.Retrying.Remove(item) || !EnqueueLocked(lane, item))
            {
                return;
            }
        }

        await RunLaneAsync(lane).ConfigureAwait(false);
    }

    /// <summary>A lane nobody is registered for is needed as long as a callback runs in it, or is tried again.</summary>
    private void ForgetLocked(Lane lane)
    {
        if (!lane.Runs && lane.Retrying.Count == 0 && !_registrations.ContainsKey(lane.Key) && _lanes.TryGetValue(lane.Key, out var kept) && ReferenceEquals(kept, lane))
        {
            _lanes.Remove(lane.Key);
        }
    }

    /// <summary>
    /// Runs the callback and stores that the occurrence is handled, only then: a node that stops or loses the lease before leaves it to
    /// the next one, which fires it again with the same <see cref="TriggerFired.ScheduledAt"/>.
    /// </summary>
    private async Task RunAsync(Item item)
    {
        var (entry, fired, lost) = (item.Entry, item.Fired, item.Lost);
        if (entry.Missed == MissedPolicy.Skip && _clock.GetUtcNow() - fired.FiredAt > SkipGrace)
        {
            SchedulingLog.TriggerLeftOut(_logger, entry.Owner, entry.Key, fired.ScheduledAt);
            lock (_gate)
            {
                entry.Lane.Open.Remove(item);
            }

            return;
        }

        CallEnd end;
        while (true)
        {
            lock (_gate)
            {
                // Registered again meanwhile: the new callback counts. Taken back, or the node stops: nothing begins.
                if (entry.IsCancelled && _registrations.TryGetValue((entry.Owner, entry.Key), out var current) && ReferenceEquals(current.Lane, entry.Lane))
                {
                    item.Entry = entry = current;
                }

                if (_disposed || _closed.IsCancellationRequested || lost.IsCancellationRequested)
                {
                    return;
                }

                if (entry.IsCancelled)
                {
                    entry.Lane.Open.Remove(item);
                    return;
                }
            }

            end = await CallAsync(entry, fired, lost).ConfigureAwait(false);
            if (end == CallEnd.Cut)
            {
                return;
            }

            if (end == CallEnd.Failed && entry.Missed != MissedPolicy.Skip)
            {
                lock (_gate)
                {
                    item.Failed = true;
                    if (GiveToNextLocked(entry.Lane, item))
                    {
                        return;
                    }

                    entry.Lane.Retrying.Add(item);
                }

                _ = RetryAsync(entry.Lane, item);
                return;
            }

            // Refused: nothing was tried, and what waits behind it would be refused too. So it keeps its place and comes later.
            if (end != CallEnd.Refused || (entry.Missed == MissedPolicy.Skip && _clock.GetUtcNow() - fired.ScheduledAt >= SkipGrace))
            {
                break;
            }

            try
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(lost, _closed.Token);
                await Task.Delay(RetryDelay, _clock, stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }

        if (end != CallEnd.Refused)
        {
            SchedulingMetrics.TriggersFired.Add(1, new KeyValuePair<string, object?>("owner", entry.Owner));
        }

        lock (_gate)
        {
            entry.Lane.Open.Remove(item);
        }

        try
        {
            await StoreAsync(entry, fired.FiredAt, fired.ScheduledAt).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The occurrence was handled; at worst it is fired once more after a restart.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            SchedulingLog.TriggerStateFailed(_logger, ex, entry.Owner, entry.Key);
        }
    }

    /// <summary>Calls the owner once, on a thread of the dispatcher, and waits for it no longer than <see cref="CallbackLimit"/>.</summary>
    private async Task<CallEnd> CallAsync(TriggerEntry entry, TriggerFired fired, CancellationToken lost)
    {
        using var limit = new CancellationTokenSource(Timeout.InfiniteTimeSpan, _clock);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(lost, limit.Token, _cut.Token);
        var token = either.Token;
        var ended = new TaskCompletionSource();
        var begun = false;
        await using var stopped = _closed.Token.Register(() =>
        {
            lock (_gate)
            {
                if (begun)
                {
                    return;
                }
            }

            ended.TrySetCanceled(CancellationToken.None);
        }).ConfigureAwait(false);
        try
        {
            if (!entry.Dispatcher.TryDispatch(entry.Owner, WorkAsync))
            {
                return CallEnd.Refused;
            }

            await ended.Task.WaitAsync(token).ConfigureAwait(false);
            return CallEnd.Done;
        }
        catch (OperationCanceledException) when (lost.IsCancellationRequested || _cut.IsCancellationRequested || !begun)
        {
            return CallEnd.Cut;
        }
#pragma warning disable CA1031 // Whatever the owner's callback throws: logged, and tried again when it must not be missed.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            var why = ex is OperationCanceledException && limit.IsCancellationRequested ? new TimeoutException($"It did not end within {CallbackLimit}.", ex) : ex;
            SchedulingLog.TriggerCallbackFailed(_logger, why, entry.Owner, entry.Key, fired.ScheduledAt);
            return CallEnd.Failed;
        }

        async Task WorkAsync()
        {
            lock (_gate)
            {
                if (_closed.IsCancellationRequested || token.IsCancellationRequested)
                {
                    ended.TrySetCanceled(CancellationToken.None);
                    return;
                }

                begun = true;
                _running.Add(ended.Task);
                limit.CancelAfter(CallbackLimit);
            }

            try
            {
                await entry.Callback(fired, token).ConfigureAwait(false);
                ended.TrySetResult();
            }
#pragma warning disable CA1031 // The lane judges it.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                ended.TrySetException(ex);
            }
            finally
            {
                lock (_gate)
                {
                    _running.Remove(ended.Task);
                }
            }
        }
    }

    private async ValueTask StoreAsync(TriggerEntry entry, DateTimeOffset upTo, DateTimeOffset? planned)
    {
        TriggerState state;
        lock (_gate)
        {
            // Not past what is still open: whoever comes next fires that again. To the millisecond, as the database keeps it.
            if (entry.Lane.Open.Count > 0 && entry.Lane.Open.Min(o => o.OpenFrom).AddMilliseconds(-1) is var open && open < upTo)
            {
                upTo = open;
            }

            if (planned is { } time)
            {
                entry.Lane.Handled = entry.Lane.Handled.With(time, after => After(entry, after), upTo);
            }

            state = new TriggerState(upTo, entry.Lane.Handled.Ranges, entry.Lane.Definition);
        }

        await _stateStore.SetAsync(entry.Owner, entry.Key, state, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>What the times of a trigger are planned by. It is stored with those that fired.</summary>
    private string DefinitionOf(TriggerSpec spec) => spec switch
    {
        TriggerSpec.At at => string.Create(CultureInfo.InvariantCulture, $"at {at.Utc.UtcTicks}"),
        TriggerSpec.Cron cron => $"cron {cron.Expression} {cron.TimeZone}",
        TriggerSpec.CalendarEdge edge => $"calendar {edge.Edge} {edge.CalendarKey} {_calendarService.RevisionOf(edge.CalendarKey)}",
        TriggerSpec.Every every => string.Create(CultureInfo.InvariantCulture, $"every {every.Interval.Ticks} {every.Anchor.UtcTicks}"),
        TriggerSpec.Sun sun => string.Create(CultureInfo.InvariantCulture,
            $"sun {sun.Event} {sun.Offset.Ticks} {sun.Location?.Value:N} {sun.Point?.Latitude:R} {sun.Point?.Longitude:R}"),
        _ => throw new ArgumentOutOfRangeException(nameof(spec), spec.GetType().Name, null),
    };

    private void ComputeNext(TriggerEntry entry, DateTimeOffset after)
    {
        entry.NextFireTime = entry.IsCancelled || entry.IsDone ? null : NextUnfired(entry, after);
        if (entry.NextFireTime is { } next)
        {
            _heap.Enqueue(entry, next);
        }
    }

    /// <summary>The next occurrence that did not fire yet; a one-shot counts from its own time on.</summary>
    private DateTimeOffset? NextUnfired(TriggerEntry entry, DateTimeOffset after)
    {
        if (entry.Spec is TriggerSpec.At at)
        {
            return at.Utc >= after && entry.Lane.Fired.Around(at.Utc) is null ? at.Utc : null;
        }

        while (After(entry, after) is { } next)
        {
            if (entry.Lane.Fired.Around(next) is not { } range)
            {
                return next;
            }

            // The clock went back: the times that come again are over at the end of the range.
            after = range.To > next ? range.To : next;
        }

        return null;
    }

    /// <summary>The planned time after another one.</summary>
    private DateTimeOffset? After(TriggerEntry entry, DateTimeOffset after)
    {
        switch (entry.Spec)
        {
            case TriggerSpec.Cron:
                return entry.Cron!.GetNextOccurrence(after, entry.Zone);

            case TriggerSpec.CalendarEdge edge:
                return GetNextCalendarEdge(edge, after);

            case TriggerSpec.Every every:
                return after < every.Anchor ? every.Anchor : every.Anchor + ((((after - every.Anchor).Ticks / every.Interval.Ticks) + 1) * every.Interval);

            case TriggerSpec.Sun sun:
                return GetNextSunEvent(entry, sun, after);

            default:
                return null;
        }
    }

    private DateTimeOffset? GetNextCalendarEdge(TriggerSpec.CalendarEdge edge, DateTimeOffset after)
    {
        var next = _calendarService.NextTransition(edge.CalendarKey, after);
        if (!next.HasValue)
        {
            return null;
        }

        if (edge.Edge == EdgeKind.Both)
        {
            return next;
        }

        var isStarting = _calendarService.IsActive(edge.CalendarKey, next.Value.AddMilliseconds(1));
        if (edge.Edge == EdgeKind.Start && isStarting)
        {
            return next;
        }

        if (edge.Edge == EdgeKind.End && !isStarting)
        {
            return next;
        }

        return GetNextCalendarEdge(edge, next.Value);
    }

    private DateTimeOffset? GetNextSunEvent(TriggerEntry entry, TriggerSpec.Sun sun, DateTimeOffset after)
    {
        var geo = sun.Point ?? _geoProvider.GetGeoPoint(sun.Location);
        if (!geo.HasValue)
        {
            return null;
        }

        // From the day before: with an offset, or far from Greenwich, its event can be still to come.
        var startDate = DateOnly.FromDateTime(after.UtcDateTime).AddDays(-1);
        for (int i = 0; i <= 366; i++)
        {
            var date = startDate.AddDays(i);
            var (sunrise, sunset) = SolarCalculator.Calculate(geo.Value.Latitude, geo.Value.Longitude, date);

            if (!sunrise.HasValue && !sunset.HasValue)
            {
                if (date > entry.PolarUpTo)
                {
                    // Once for all its days, not for each.
                    if (entry.PolarUpTo == DateOnly.MinValue || date > entry.PolarUpTo.AddDays(1))
                    {
                        SchedulingLog.PolarDayNight(_logger, geo.Value.Latitude, geo.Value.Longitude, date);
                    }

                    entry.PolarUpTo = date;
                }

                continue;
            }

            var eventTime = sun.Event == SunEvent.Sunrise ? sunrise : sunset;
            if (eventTime.HasValue)
            {
                var target = eventTime.Value.Add(sun.Offset);
                if (target > after)
                {
                    return target;
                }
            }
        }

        return null;
    }

    /// <summary>Whether a cron expression has five fields that can be read.</summary>
    /// <param name="expression">The expression.</param>
    /// <returns>Whether it has.</returns>
    public static bool IsCron(string expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        return expression.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length == 5 && CronExpression.TryParse(expression, CronFormat.Standard, out _);
    }

    /// <summary>Whether a trigger has an occurrence at all: not every cron expression that can be read has one, and not every place a sunrise.</summary>
    /// <param name="spec">The trigger; a calendar and a place without a point count as having one, for only the site knows them.</param>
    /// <returns>Whether it has.</returns>
    public static bool EverFires(TriggerSpec spec) => spec switch
    {
        TriggerSpec.Cron cron => CronExpression.Parse(cron.Expression, CronFormat.Standard).GetNextOccurrence(DateTimeOffset.UnixEpoch, TimeZoneInfo.Utc) is not null,
        TriggerSpec.Sun { Point: { } point } sun => Enumerable.Range(0, 366).Select(d => SolarCalculator.Calculate(point.Latitude, point.Longitude, new DateOnly(2024, 1, 1).AddDays(d)))
            .Any(d => (sun.Event == SunEvent.Sunrise ? d.Sunrise : d.Sunset) is not null),
        _ => true,
    };

    private static CronExpression ReadCron(TriggerSpec.Cron cron)
    {
        var parts = cron.Expression.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 5)
        {
            throw new ArgumentException(
                $"Cron expression '{cron.Expression}' is invalid: must have exactly 5 fields, got {parts.Length}",
                nameof(cron));
        }

        if (!string.IsNullOrEmpty(cron.TimeZone))
        {
            var tzRes = SiteTimeZone.FromIana(cron.TimeZone);
            if (!tzRes.IsSuccess)
            {
                throw new ArgumentException($"Invalid cron time zone '{cron.TimeZone}'", nameof(cron));
            }
        }

        try
        {
            return CronExpression.Parse(cron.Expression, CronFormat.Standard);
        }
        catch (CronFormatException ex)
        {
            throw new ArgumentException($"Cron expression '{cron.Expression}' is invalid: {ex.Message}", nameof(cron), ex);
        }
    }

    private static TimeZoneInfo GetTimeZone(string? timeZoneId)
    {
        if (string.IsNullOrEmpty(timeZoneId))
        {
            return TimeZoneInfo.Utc;
        }

        return TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
    }

    private void RebuildHeapLocked(DateTimeOffset after)
    {
        _heap.Clear();
        foreach (var entry in _registrations.Values)
        {
            ComputeNext(entry, after);
        }
    }

    private void RescheduleTimerLocked()
    {
        if (_disposed)
        {
            return;
        }

        while (_heap.TryPeek(out var nextEntry, out var time) && (nextEntry.IsCancelled || nextEntry.IsDone || nextEntry.NextFireTime != time))
        {
            _heap.Dequeue();
        }

        if (!_active || _heap.Count == 0 || !_heap.TryPeek(out _, out var nextFire))
        {
            _timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            return;
        }

        var now = _clock.GetUtcNow();
        var dueTime = nextFire <= now ? TimeSpan.Zero : nextFire - now;
        if (dueTime > _longestWait)
        {
            dueTime = _longestWait;
        }

        _timer ??= _clock.CreateTimer(OnTimerElapsed, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _timer.Change(dueTime, Timeout.InfiniteTimeSpan);
    }

    private void Unregister(TriggerEntry entry)
    {
        lock (_gate)
        {
            // Not a later registration with the same key.
            entry.IsCancelled = true;
            if (_registrations.TryGetValue((entry.Owner, entry.Key), out var current) && ReferenceEquals(current, entry))
            {
                _registrations.Remove((entry.Owner, entry.Key));
                ForgetLocked(entry.Lane);
                RescheduleTimerLocked();
            }
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _calendarService.Changed -= OnCalendarChanged;
            _timer?.Dispose();
            _timer = null;
            _heap.Clear();
            _registrations.Clear();
            _lanes.Clear();
        }
    }

    private readonly record struct Occurrence(DateTimeOffset At, int LeftOut = 0, DateTimeOffset? Since = null);

    private enum CallEnd
    {
        Done,
        Failed,
        Refused,

        /// <summary>The lease was lost, or the node stops.</summary>
        Cut,
    }

    /// <summary>An occurrence on its way to the callback, with the token of the time this node had the lease.</summary>
    private sealed class Item(TriggerEntry entry, TriggerFired fired, DateTimeOffset openFrom, CancellationToken lost)
    {
        public TriggerEntry Entry { get; set; } = entry;

        public TriggerFired Fired { get; set; } = fired;

        /// <summary>What is stored as handled does not go past this time while it is open.</summary>
        public DateTimeOffset OpenFrom { get; set; } = openFrom;

        public CancellationToken Lost { get; } = lost;

        public bool Failed { get; set; }
    }

    /// <summary>What fired of a trigger; its occurrences run one after the other. It outlives a registration that is replaced by the same.</summary>
    private sealed class Lane((string, string) key, TriggerSpec spec)
    {
        public (string, string) Key { get; } = key;

        public TriggerSpec Spec { get; } = spec;

        /// <summary>What waits for the callback before it, each with the token of the time this node had the lease.</summary>
        public LinkedList<Item> Waiting { get; } = new();

        /// <summary>What failed and waits for its next try.</summary>
        public List<Item> Retrying { get; } = [];

        /// <summary>What was fired and has not succeeded yet, wherever it is.</summary>
        public HashSet<Item> Open { get; } = [];

        public bool Runs { get; set; }

        /// <summary>The planned time whose callback runs.</summary>
        public DateTimeOffset? Running { get; set; }

        /// <summary>What <see cref="Fired"/> and <see cref="Handled"/> are planned by.</summary>
        public required string Definition { get; set; }

        /// <summary>The planned times this node fired, and those that are stored: none of them fires again.</summary>
        public FiredTimes Fired { get; set; } = FiredTimes.None;

        /// <summary>Those whose callback ended: they are stored.</summary>
        public FiredTimes Handled { get; set; } = FiredTimes.None;
    }

    private sealed class TriggerEntry(
        string owner,
        string key,
        TriggerSpec spec,
        MissedPolicy missed,
        Func<TriggerFired, CancellationToken, ValueTask> callback,
        ITriggerDispatcher dispatcher,
        Lane lane,
        DateTimeOffset registeredAt)
    {
        public string Owner { get; } = owner;
        public string Key { get; } = key;
        public TriggerSpec Spec { get; } = spec;
        public MissedPolicy Missed { get; } = missed;
        public Func<TriggerFired, CancellationToken, ValueTask> Callback { get; } = callback;
        public ITriggerDispatcher Dispatcher { get; } = dispatcher;

        public Lane Lane { get; } = lane;

        public DateTimeOffset RegisteredAt { get; } = registeredAt;

        /// <summary>The expression and the zone of a cron trigger, read once.</summary>
        public CronExpression? Cron { get; init; }

        public required TimeZoneInfo Zone { get; init; }

        public DateTimeOffset? NextFireTime { get; set; }
        public bool IsCancelled { get; set; }
        public bool IsDone { get; set; }

        /// <summary>Whether the stored state was read since this node fires the triggers.</summary>
        public bool Loaded { get; set; }

        /// <summary>Up to which date a day without a sunrise was logged.</summary>
        public DateOnly PolarUpTo { get; set; } = DateOnly.MinValue;
    }

    private sealed class UnregisterDisposable(TimeTriggerService service, TriggerEntry entry) : IDisposable
    {
        private TimeTriggerService? _service = service;

        public void Dispose()
        {
            Interlocked.Exchange(ref _service, null)?.Unregister(entry);
        }
    }
}
