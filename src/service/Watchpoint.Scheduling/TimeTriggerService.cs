using System.Collections.Concurrent;
using Cronos;
using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Time;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Scheduling;

/// <summary>
/// Interface for persisting trigger fire state (spec SCH §5, §6 <c>wp_scheduling.trigger_state</c>).
/// </summary>
public interface ITriggerStateStore
{
    /// <summary>Gets the last fired time for a trigger.</summary>
    ValueTask<DateTimeOffset?> GetLastFiredAsync(string owner, string key, CancellationToken ct = default);

    /// <summary>Sets the last fired time for a trigger (called only after callback completion).</summary>
    ValueTask SetLastFiredAsync(string owner, string key, DateTimeOffset firedAt, CancellationToken ct = default);
}

/// <summary>In-memory fallback trigger state store.</summary>
public sealed class InMemoryTriggerStateStore : ITriggerStateStore
{
    private readonly ConcurrentDictionary<(string, string), DateTimeOffset> _state = new();

    /// <inheritdoc/>
    public ValueTask<DateTimeOffset?> GetLastFiredAsync(string owner, string key, CancellationToken ct = default)
    {
        if (_state.TryGetValue((owner, key), out var val))
        {
            return ValueTask.FromResult<DateTimeOffset?>(val);
        }

        return ValueTask.FromResult<DateTimeOffset?>(null);
    }

    /// <inheritdoc/>
    public ValueTask SetLastFiredAsync(string owner, string key, DateTimeOffset firedAt, CancellationToken ct = default)
    {
        _state[(owner, key)] = firedAt;
        return ValueTask.CompletedTask;
    }
}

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
/// Dispatcher for executing trigger callbacks (defaults to synchronous / background queue).
/// </summary>
public interface ITriggerDispatcher
{
    /// <summary>Dispatches a trigger callback.</summary>
    ValueTask DispatchAsync(Func<CancellationToken, ValueTask> work, CancellationToken ct);
}

/// <summary>Default trigger dispatcher.</summary>
public sealed class DefaultTriggerDispatcher : ITriggerDispatcher
{
    /// <inheritdoc/>
    public async ValueTask DispatchAsync(Func<CancellationToken, ValueTask> work, CancellationToken ct)
    {
        await work(ct).ConfigureAwait(false);
    }
}

/// <summary>
/// Implementation of ITimeTriggerService (spec SCH §5).
/// Uses min-heap driven by TimeProvider, persists trigger_state, handles catch-up, clock jumps. In a cluster it is active on the node that
/// holds the lease <c>scheduler</c> only (<see cref="Internal.SchedulerRunner"/>); on the others registrations wait.
/// </summary>
public sealed class TimeTriggerService : ITimeTriggerService, IDisposable
{
    /// <summary>How late an occurrence of a <see cref="MissedPolicy.Skip"/> trigger may still fire: longer than a restart or a takeover takes.</summary>
    public static readonly TimeSpan SkipGrace = TimeSpan.FromMinutes(2);

    /// <summary>The time between two tries of a <see cref="MissedPolicy.FireOnce"/> callback that failed.</summary>
    public static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(1);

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
    private readonly HashSet<string> _polarLoggedDates = [];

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
        _defaultDispatcher = defaultDispatcher ?? new DefaultTriggerDispatcher();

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

        if (spec is TriggerSpec.Cron cron)
        {
            ValidateCron(cron);
        }
        else if (spec is TriggerSpec.Every every)
        {
            if (every.Interval < TimeSpan.FromSeconds(1))
            {
                throw new ArgumentException("Every trigger interval must be >= PT1S", nameof(spec));
            }
        }

        var entry = new TriggerEntry(owner, key, spec, missed, callback, dispatcher);

        bool active;
        lock (_gate)
        {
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
            _active = true;
            _activation++;
            _lost = lost;
            _lastObservedTime = _clock.GetUtcNow();
            foreach (var entry in _registrations.Values)
            {
                // Another node may have fired since: only the store knows.
                entry.Loaded = false;
                entry.IsDone = false;
                entry.FiredUpTo = DateTimeOffset.MinValue;
            }

            RebuildHeapLocked();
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
        List<(TriggerEntry Entry, DateTimeOffset FireTime)> due = [];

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
                _lastObservedTime = now;
                foreach (var entry in _registrations.Values.Where(e => e.Spec is not TriggerSpec.At && e.FiredUpTo > now))
                {
                    entry.FiredUpTo = now;
                }

                RebuildHeapLocked();
            }

            _lastObservedTime = now;

            while (_heap.Count > 0 && _heap.TryPeek(out var nextEntry, out var fireTime) && fireTime <= now)
            {
                _heap.Dequeue();

                if (nextEntry.IsCancelled || nextEntry.IsDone)
                {
                    continue;
                }

                if (nextEntry.Spec is TriggerSpec.At)
                {
                    nextEntry.IsDone = true;
                }

                if (fireTime > nextEntry.FiredUpTo)
                {
                    nextEntry.FiredUpTo = fireTime;
                    due.Add((nextEntry, fireTime));
                }

                if (!nextEntry.IsDone && !nextEntry.IsCancelled)
                {
                    ComputeNext(nextEntry, now);
                }
            }

            RescheduleTimerLocked();
        }

        foreach (var (entry, fireTime) in due)
        {
            ExecuteCallback(entry, fireTime, now, catchUp: false);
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

            var stored = await _stateStore.GetLastFiredAsync(entry.Owner, entry.Key).ConfigureAwait(false);
            DateTimeOffset now;
            DateTimeOffset? missed;
            lock (_gate)
            {
                now = _clock.GetUtcNow();
                if (!_active || _activation != activation || entry.IsCancelled || entry.Loaded)
                {
                    return;
                }

                entry.Loaded = true;

                // A time ahead of the clock was written while the clock was wrong.
                var handled = stored is { } time && time > now ? now : stored;
                missed = MissedLocked(entry, handled, now);
                if (missed is not null)
                {
                    entry.FiredUpTo = now;
                }
            }

            if (missed is { } occurrence)
            {
                SchedulingLog.CatchUpFired(_logger, entry.Owner, entry.Key, occurrence);
                ExecuteCallback(entry, occurrence, now, catchUp: true);
            }
            else if (stored is null && entry.Spec is not TriggerSpec.At)
            {
                // New: what comes from now on counts, also when the node is down before the first occurrence.
                await StoreAsync(entry, now).ConfigureAwait(false);
            }
        }
#pragma warning disable CA1031 // Read again by the next refresh; what is due meanwhile fires.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            SchedulingLog.TriggerStateFailed(_logger, ex, entry.Owner, entry.Key);
        }
    }

    private DateTimeOffset? MissedLocked(TriggerEntry entry, DateTimeOffset? handled, DateTimeOffset now)
    {
        var from = handled is { } h && h > entry.FiredUpTo ? h : entry.FiredUpTo;
        if (entry.Spec is TriggerSpec.At at)
        {
            if (at.Utc > now && from < at.Utc)
            {
                return null;
            }

            entry.IsDone = true;
            entry.NextFireTime = null;
            return from < at.Utc && (entry.Missed == MissedPolicy.FireOnce || now - at.Utc <= SkipGrace) ? at.Utc : null;
        }

        if (handled is null)
        {
            return null;
        }

        if (entry.Missed == MissedPolicy.Skip && from < now - SkipGrace)
        {
            from = now - SkipGrace;
        }

        return GetNextOccurrence(entry.Spec, from) is { } occurrence && occurrence <= now ? occurrence : null;
    }

    private void OnCalendarChanged(object? sender, CalendarChangedEventArgs e)
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            bool changed = false;
            foreach (var entry in _registrations.Values)
            {
                if (entry.Spec is TriggerSpec.CalendarEdge edge &&
                    string.Equals(edge.CalendarKey, e.CalendarKey, StringComparison.Ordinal))
                {
                    ComputeNext(entry, now);
                    changed = true;
                }
            }

            if (changed)
            {
                RebuildHeapLocked();
                RescheduleTimerLocked();
            }
        }
    }

    private void OnTimerElapsed(object? state)
    {
        ProcessDue(_clock.GetUtcNow());
    }

    private void ExecuteCallback(TriggerEntry entry, DateTimeOffset scheduledAt, DateTimeOffset firedAt, bool catchUp)
    {
        var payload = new TriggerFired(entry.Owner, entry.Key, scheduledAt, firedAt, catchUp);
        var lateness = Math.Max(0, (firedAt - scheduledAt).TotalMilliseconds);
        SchedulingMetrics.TriggerLateness.Record(lateness);
        CancellationToken lost;
        lock (_gate)
        {
            lost = _lost;
        }

        _ = entry.Dispatcher.DispatchAsync(_ => RunAsync(entry, payload, lost), CancellationToken.None).AsTask();
    }

    /// <summary>
    /// Runs the callback and stores that the occurrence is handled, only then: a node that stops or loses the lease before leaves it to
    /// the next one, which fires it again with the same <see cref="TriggerFired.ScheduledAt"/>.
    /// </summary>
    private async ValueTask RunAsync(TriggerEntry entry, TriggerFired fired, CancellationToken lost)
    {
        while (true)
        {
            try
            {
                await entry.Callback(fired, lost).ConfigureAwait(false);
                break;
            }
            catch (OperationCanceledException) when (lost.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // Whatever the owner's callback throws: logged, and tried again when it must not be missed.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                SchedulingLog.TriggerCallbackFailed(_logger, ex, entry.Owner, entry.Key, fired.ScheduledAt);
                if (entry.Missed == MissedPolicy.Skip)
                {
                    break;
                }
            }

            try
            {
                await Task.Delay(RetryDelay, _clock, lost).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (entry.IsCancelled || _disposed)
            {
                return;
            }
        }

        SchedulingMetrics.TriggersFired.Add(1, new KeyValuePair<string, object?>("owner", entry.Owner));
        try
        {
            await StoreAsync(entry, fired.FiredAt).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The occurrence was handled; at worst it is fired once more after a restart.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            SchedulingLog.TriggerStateFailed(_logger, ex, entry.Owner, entry.Key);
        }
    }

    private async ValueTask StoreAsync(TriggerEntry entry, DateTimeOffset handled)
    {
        lock (_gate)
        {
            // A callback that took long, or was tried again, ends after a later occurrence.
            if (entry.StoredUpTo > handled && entry.StoredUpTo <= _clock.GetUtcNow())
            {
                return;
            }

            entry.StoredUpTo = handled;
        }

        await _stateStore.SetLastFiredAsync(entry.Owner, entry.Key, handled).ConfigureAwait(false);
    }

    private void ComputeNext(TriggerEntry entry, DateTimeOffset after)
    {
        if (entry.IsCancelled || entry.IsDone)
        {
            entry.NextFireTime = null;
            return;
        }

        entry.NextFireTime = GetNextOccurrence(entry.Spec, after);
        if (entry.NextFireTime.HasValue)
        {
            _heap.Enqueue(entry, entry.NextFireTime.Value);
        }
    }

    private DateTimeOffset? GetNextOccurrence(TriggerSpec spec, DateTimeOffset after)
    {
        switch (spec)
        {
            case TriggerSpec.At at:
                return at.Utc >= after ? at.Utc : null;

            case TriggerSpec.Cron cron:
                var tz = GetTimeZone(cron.TimeZone);
                var cronExpression = CronExpression.Parse(cron.Expression, CronFormat.Standard);
                return cronExpression.GetNextOccurrence(after, tz);

            case TriggerSpec.CalendarEdge edge:
                return GetNextCalendarEdge(edge, after);

            case TriggerSpec.Every every:
                if (!every.Anchor.HasValue)
                {
                    return after.Add(every.Interval);
                }

                var anchor = every.Anchor.Value;
                if (after < anchor)
                {
                    return anchor;
                }

                var elapsed = after - anchor;
                var count = (long)Math.Floor(elapsed.Ticks / (double)every.Interval.Ticks) + 1;
                return anchor.AddTicks(count * every.Interval.Ticks);

            case TriggerSpec.Sun sun:
                return GetNextSunEvent(sun, after);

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

    private DateTimeOffset? GetNextSunEvent(TriggerSpec.Sun sun, DateTimeOffset after)
    {
        var geo = _geoProvider.GetGeoPoint(sun.Location);
        if (!geo.HasValue)
        {
            return null;
        }

        var startDate = DateOnly.FromDateTime(after.UtcDateTime);
        for (int i = 0; i <= 365; i++)
        {
            var date = startDate.AddDays(i);
            var (sunrise, sunset) = SolarCalculator.Calculate(geo.Value.Latitude, geo.Value.Longitude, date);

            if (!sunrise.HasValue && !sunset.HasValue)
            {
                var logKey = $"{geo.Value.Latitude}:{geo.Value.Longitude}:{date}";
                if (_polarLoggedDates.Add(logKey))
                {
                    SchedulingLog.PolarDayNight(_logger, geo.Value.Latitude, geo.Value.Longitude, date);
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

    private static void ValidateCron(TriggerSpec.Cron cron)
    {
        var parts = cron.Expression.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 5)
        {
            throw new ArgumentException(
                $"Cron expression '{cron.Expression}' is invalid: must have exactly 5 fields, got {parts.Length}",
                nameof(cron));
        }

        try
        {
            CronExpression.Parse(cron.Expression, CronFormat.Standard);
        }
        catch (CronFormatException ex)
        {
            throw new ArgumentException($"Cron expression '{cron.Expression}' is invalid: {ex.Message}", nameof(cron), ex);
        }

        if (!string.IsNullOrEmpty(cron.TimeZone))
        {
            var tzRes = SiteTimeZone.FromIana(cron.TimeZone);
            if (!tzRes.IsSuccess)
            {
                throw new ArgumentException($"Invalid cron time zone '{cron.TimeZone}'", nameof(cron));
            }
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

    private void RebuildHeapLocked()
    {
        _heap.Clear();
        var now = _clock.GetUtcNow();
        foreach (var entry in _registrations.Values)
        {
            ComputeNext(entry, now);
        }
    }

    private void RescheduleTimerLocked()
    {
        if (_disposed)
        {
            return;
        }

        while (_heap.Count > 0 && _heap.TryPeek(out var nextEntry, out _) && (nextEntry.IsCancelled || nextEntry.IsDone))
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
        }
    }

    private sealed class TriggerEntry(
        string owner,
        string key,
        TriggerSpec spec,
        MissedPolicy missed,
        Func<TriggerFired, CancellationToken, ValueTask> callback,
        ITriggerDispatcher dispatcher)
    {
        public string Owner { get; } = owner;
        public string Key { get; } = key;
        public TriggerSpec Spec { get; } = spec;
        public MissedPolicy Missed { get; } = missed;
        public Func<TriggerFired, CancellationToken, ValueTask> Callback { get; } = callback;
        public ITriggerDispatcher Dispatcher { get; } = dispatcher;

        public DateTimeOffset? NextFireTime { get; set; }
        public bool IsCancelled { get; set; }
        public bool IsDone { get; set; }

        /// <summary>Whether the stored state was read since this node fires the triggers.</summary>
        public bool Loaded { get; set; }

        /// <summary>Occurrences up to this time were fired by this node: neither the timer nor the catch-up fires them again.</summary>
        public DateTimeOffset FiredUpTo { get; set; } = DateTimeOffset.MinValue;

        public DateTimeOffset StoredUpTo { get; set; } = DateTimeOffset.MinValue;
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
