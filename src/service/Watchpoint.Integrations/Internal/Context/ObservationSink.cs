using System.Runtime.InteropServices;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Integrations.Internal.Context;

/// <summary>The counters of a connection, shared by its sink, command channel and status (thread-safe).</summary>
internal sealed class ConnectionCounterSource
{
    private readonly Lock _latencyLock = new();
    private readonly Queue<double> _latencies = new();

    /// <summary>Gets the lock a snapshot takes: a test holds it to stop a transition right after its status is visible (IRT-U-093).</summary>
    internal Lock SnapshotLock => _latencyLock;
    private long _accepted;
    private long _rejected;
    private long _unknown;
    private long _commandsSucceeded;
    private long _commandsFailed;
    private readonly Lock _backLock = new();
    private long _back;
    private long _backSinceLog;
    private long? _lastBackLog;

    /// <summary>The shortest time between two logs of source times that went back.</summary>
    public static readonly TimeSpan BackLogInterval = TimeSpan.FromHours(1);

    public long Accepted => Interlocked.Read(ref _accepted);

    public long Rejected => Interlocked.Read(ref _rejected);

    public long Unknown => Interlocked.Read(ref _unknown);

    public void AddAccepted(long count) => Interlocked.Add(ref _accepted, count);

    public void AddRejected(long count) => Interlocked.Add(ref _rejected, count);

    public void AddUnknown(long count = 1) => Interlocked.Add(ref _unknown, count);

    public void CountCommand(bool success, TimeSpan duration)
    {
        Interlocked.Increment(ref success ? ref _commandsSucceeded : ref _commandsFailed);
        lock (_latencyLock)
        {
            _latencies.Enqueue(duration.TotalMilliseconds);
            if (_latencies.Count > 100)
            {
                _latencies.Dequeue();
            }
        }
    }

    /// <summary>Counts a source time that went back.</summary>
    /// <returns>How many to log now: at most once in <see cref="BackLogInterval"/>, else 0.</returns>
    public long CountSourceTimeBack(TimeProvider time)
    {
        lock (_backLock)
        {
            _back++;
            _backSinceLog++;
            if (_lastBackLog is { } last && time.GetElapsedTime(last) < BackLogInterval)
            {
                return 0;
            }

            _lastBackLog = time.GetTimestamp();
            (var count, _backSinceLog) = (_backSinceLog, 0);
            return count;
        }
    }

    public ConnectionCounters Snapshot()
    {
        double p95;
        lock (_latencyLock)
        {
            var sorted = _latencies.Order().ToArray();
            p95 = sorted.Length == 0 ? 0 : sorted[Math.Clamp((int)Math.Ceiling(sorted.Length * 0.95) - 1, 0, sorted.Length - 1)];
        }

        return new ConnectionCounters(Accepted, Rejected, Unknown, Interlocked.Read(ref _commandsSucceeded), Interlocked.Read(ref _commandsFailed), p95, Interlocked.Read(ref _back));
    }
}

/// <summary>
/// The connector's observation sink (spec IRT §8, INT §7.1): <c>Report*</c> never blocks; a background flusher sends one
/// batch at a time to <see cref="IObservationIngest"/> every 50 ms or 500 items, so the ingest's back-pressure stalls the
/// flusher, not the connector. Beyond <c>SinkBuffer</c> the reports spill into an overflow as large again; beyond that,
/// property reports are coalesced latest-per-(target, path) in place and events and health are kept. A report whose
/// target is not in the device map is held, not counted unknown at once, and replayed in order by the rebuild that
/// contains the target (IRT §7.4): before the connection's first rebuild because ConnectorBase's post-connect
/// refresh/catch-up (INT §9) races it, afterwards because a connector reports a device it has just discovered before the
/// reconcile that imports it (C-MQTT §6.1). After the first rebuild the hold is bounded by
/// <see cref="ConnectionsOptions.UnknownDeviceHold"/>, <see cref="MaxHeld"/> and <see cref="MaxHeldPerTarget"/>.
/// </summary>
internal sealed class ObservationSink : IObservationSink, IReplayedEventSink, IHeldReportSink, IAsyncDisposable
{
    public const int BatchSize = 500;
    public static readonly TimeSpan FlushInterval = TimeSpan.FromMilliseconds(50);

    /// <summary>The reports held after the first rebuild (at most the buffer's capacity): one first report for each device of
    /// a large discovery (C-MQTT's default <c>maxDevices</c>).</summary>
    public const int MaxHeld = 10_000;

    /// <summary>The reports held for one target after the first rebuild: a chatty device cannot fill the hold alone.</summary>
    public const int MaxHeldPerTarget = 100;

    private static readonly TimeSpan _retryDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _minHoldCheck = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan _unknownLogInterval = TimeSpan.FromMinutes(1);

    private readonly ConnectionId _connection;
    private readonly IObservationIngest _ingest;
    private readonly DeviceMap _map;
    private readonly ConnectionCounterSource _counters;
    private readonly Action<InventorySnapshot> _onInventory;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly InstanceEnd? _end;
    private readonly int _capacity;
    private readonly TimeSpan _holdTime;
    private readonly Lock _lock = new();
    private readonly LinkedList<Entry> _queue = new();

    // Reports whose target is not in the map (guarded by _lock): in report order, and by target (also in report order).
    private readonly LinkedList<HeldReport> _held = new();
    private readonly Dictionary<Target, Queue<HeldReport>> _heldPerTarget = [];
    private long _heldTotal;
    private bool _lost;

    // The id the report made now on this thread must have (ReportAs), kept while it is held.
    [ThreadStatic]
    private static Guid? _reportId;

    // The held report being replayed: if it does not resolve it is held anew, and who waits for it goes on waiting.
    private HeldReport? _replaying;

    // Targets whose hold ended without an import: their next reports are unknown at once, until a rebuild contains them.
    private readonly HashSet<Target> _knownUnknown = [];
    private readonly ITimer _holdTimer;
    private bool _holdTimerArmed;
    private int _heldCount;
    private bool _mapRebuilt;
    private readonly Dictionary<(Guid Target, string Path), Entry> _coalescible = [];

    // The source time of the last value of each property that has one (guarded by _lock), as UTC ticks.
    private readonly Dictionary<(Guid Target, string Path), long> _sourceTimes = [];
    private readonly List<(long Seq, TaskCompletionSource Done)> _waiters = [];
    private readonly Dictionary<string, Connectivity> _serverConnectivity = new(StringComparer.Ordinal);
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _flusher;
    private List<Entry> _inFlight = [];
    private long _seq;
    private bool _flushNow;
    private bool _closed;
    private bool _flooding;
    private long _reportedAccepted;
    private long _reportedRejected;
    private long _reportedUnknown;
    private long _unknownSinceLog;
    private long _lastUnknownLog;
    private long _lastReport;

    public ObservationSink(ConnectionId connection, IObservationIngest ingest, DeviceMap map, ConnectionCounterSource counters,
        Action<InventorySnapshot> onInventory, int bufferSize, TimeSpan holdTime, TimeProvider time, ILogger logger, InstanceEnd? end = null)
    {
        _connection = connection;
        _ingest = ingest;
        _map = map;
        _counters = counters;
        _onInventory = onInventory;
        _end = end;
        _time = time;
        _logger = logger;
        _holdTime = holdTime;
        _capacity = Math.Max(1, bufferSize) * 2;
        _lastUnknownLog = time.GetTimestamp();
        _holdTimer = time.CreateTimer(_ => OnHoldTimer(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _map.Rebuilt += OnMapRebuilt;
        _mapRebuilt = _map.Ready;
        _flusher = Task.Run(() => RunAsync(_stop.Token), CancellationToken.None);
    }

    /// <summary>Gets the observations waiting in the buffer (gauge <c>watchpoint.integrations.sink.buffer</c>).</summary>
    public int Buffered
    {
        get
        {
            lock (_lock)
            {
                return _queue.Count + _inFlight.Count + _held.Count;
            }
        }
    }

    /// <summary>Gets the targets remembered as unknown (tests).</summary>
    internal int RememberedUnknown
    {
        get
        {
            lock (_lock)
            {
                return _knownUnknown.Count;
            }
        }
    }

    /// <summary>Gets the timestamp (<see cref="TimeProvider.GetTimestamp"/>) of the last report, 0 before the first (silence watchdog).</summary>
    public long LastReport => Interlocked.Read(ref _lastReport);

    /// <summary>Gets or sets a value indicating whether the ingest reports this connection as flooding: root server health then carries the fault <c>flooding</c>.</summary>
    public bool Flooding
    {
        get => Volatile.Read(ref _flooding);
        set => Volatile.Write(ref _flooding, value);
    }

    /// <summary>The last connectivity the connector reported for a server.</summary>
    public Connectivity? LastServerConnectivity(string serverNativeId)
    {
        lock (_lock)
        {
            return _serverConnectivity.TryGetValue(serverNativeId, out var c) ? c : null;
        }
    }

    public void ReportProperty(DeviceKey device, string propertyPath, WpValue value, Quality quality = Quality.Good,
        DateTimeOffset? sourceTime = null, string? unit = null, Guid? causedByCommand = null)
    {
        // A replay keeps the time of the report: up to the whole hold may lie between.
        var at = sourceTime ?? _time.GetUtcNow();
        if (!TryDevice(device, () => ReportProperty(device, propertyPath, value, quality, at, unit, causedByCommand), out var id)
            || !TryPath(propertyPath, out var path))
        {
            return;
        }

        Enqueue(new Observation
        {
            Id = NewId(),
            Kind = ObservationKind.Property,
            Device = id,
            Property = path,
            Value = value,
            Quality = quality,
            SourceTime = sourceTime,
            ReportedUnit = unit,
            Connection = _connection,
            CorrelatedCommand = causedByCommand is { } command && command != Guid.Empty ? CommandId.From(command) : null,
        }, (id.Value, path.Value));
    }

    public void ReportEvent(DeviceKey device, string eventPath, IReadOnlyDictionary<string, WpValue>? payload = null, DateTimeOffset? sourceTime = null) =>
        Event(device, eventPath, payload, sourceTime, replayed: false);

    /// <inheritdoc/>
    public void ReportReplayedEvent(DeviceKey device, string eventPath, IReadOnlyDictionary<string, WpValue>? payload, DateTimeOffset sourceTime) =>
        Event(device, eventPath, payload, sourceTime, replayed: true);

    private void Event(DeviceKey device, string eventPath, IReadOnlyDictionary<string, WpValue>? payload, DateTimeOffset? sourceTime, bool replayed)
    {
        var at = sourceTime ?? _time.GetUtcNow();
        if (!TryDevice(device, () => Event(device, eventPath, payload, at, replayed), out var id))
        {
            return;
        }

        if (!EventPath.Parse(eventPath).TryGetValue(out var path, out _))
        {
            Refuse("event", eventPath);
            return;
        }

        Enqueue(new Observation
        {
            Id = NewId(),
            Kind = ObservationKind.Event,
            Device = id,
            Event = path,
            Payload = payload,
            SourceTime = sourceTime,
            Connection = _connection,
            Replayed = replayed,
        }, null);
    }

    public void ReportDeviceHealth(DeviceKey device, Connectivity connectivity, IReadOnlyList<string>? faults = null, string? reason = null) =>
        DeviceHealth(device, connectivity, faults, reason, null);

    private void DeviceHealth(DeviceKey device, Connectivity connectivity, IReadOnlyList<string>? faults, string? reason, DateTimeOffset? heldAt)
    {
        var at = heldAt ?? _time.GetUtcNow();
        if (TryDevice(device, () => DeviceHealth(device, connectivity, faults, reason, at), out var id))
        {
            Enqueue(Health(connectivity, faults ?? [], reason) with { Device = id, SourceTime = heldAt }, null);
        }
    }

    public void ReportServerHealth(string serverNativeId, Connectivity connectivity, IReadOnlyList<string>? faults = null, string? reason = null)
    {
        ArgumentNullException.ThrowIfNull(serverNativeId);
        lock (_lock)
        {
            _serverConnectivity[serverNativeId] = connectivity;
        }

        ServerHealth(serverNativeId, connectivity, faults, reason, null);
    }

    // Apart from ReportServerHealth: a replayed report must not overwrite the last connectivity with its older one.
    private void ServerHealth(string serverNativeId, Connectivity connectivity, IReadOnlyList<string>? faults, string? reason, DateTimeOffset? heldAt)
    {
        var at = heldAt ?? _time.GetUtcNow();
        if (!TryServer(serverNativeId, () => ServerHealth(serverNativeId, connectivity, faults, reason, at), out var server))
        {
            return;
        }

        var all = faults ?? [];
        if (server.IsRoot && Flooding && !all.Contains(FloodingFault, StringComparer.Ordinal))
        {
            all = [.. all, FloodingFault];
        }

        Enqueue(Health(connectivity, all, reason) with { Server = server.Id, SourceTime = heldAt }, null);
    }

    public void ReportServerProperty(string serverNativeId, string propertyPath, WpValue value, Quality quality = Quality.Good, DateTimeOffset? sourceTime = null)
    {
        var at = sourceTime ?? _time.GetUtcNow();
        if (!TryServer(serverNativeId, () => ReportServerProperty(serverNativeId, propertyPath, value, quality, at), out var server)
            || !TryPath(propertyPath, out var path))
        {
            return;
        }

        Enqueue(new Observation
        {
            Id = NewId(),
            Kind = ObservationKind.Property,
            Server = server.Id,
            Property = path,
            Value = value,
            Quality = quality,
            SourceTime = sourceTime,
            Connection = _connection,
        }, (server.Id.Value, path.Value));
    }

    public void ReportInventoryChanged(InventorySnapshot partialOrComplete)
    {
        ArgumentNullException.ThrowIfNull(partialOrComplete);
        if (_end?.Refuses() != true && !Volatile.Read(ref _closed))
        {
            _onInventory(partialOrComplete);
        }
    }

    public const string FloodingFault = "flooding";

    private Observation Health(Connectivity connectivity, IReadOnlyList<string> faults, string? reason) => new()
    {
        Id = NewId(),
        Kind = ObservationKind.Health,
        Health = new HealthReport(connectivity, faults, reason),
        Connection = _connection,
    };

    public async ValueTask<SinkFlushResult> FlushAsync(CancellationToken ct)
    {
        await WaitFlushedAsync(ct).ConfigureAwait(false);
        lock (_lock)
        {
            return TakeReport();
        }
    }

    /// <summary>Waits until everything enqueued before the call is ingested.</summary>
    private async Task WaitFlushedAsync(CancellationToken ct)
    {
        TaskCompletionSource done;
        lock (_lock)
        {
            var target = _seq;
            if ((_closed && _queue.Count == 0 && _inFlight.Count == 0) || FlushedSeq() >= target)
            {
                return;
            }

            done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((target, done));
            _flushNow = true;
        }

        _wake.Writer.TryWrite(true);
        await done.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask<SinkFlushResult> FlushAsync(IReadOnlyCollection<DeviceKey> devices, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(devices);
        await SettleHeldAsync([.. devices.Select(d => new Target(d.ServerNativeId, d.NativeId))], ct).ConfigureAwait(false);
        var result = await FlushAsync(ct).ConfigureAwait(false);
        ThrowIfLost();
        return result;
    }

    /// <inheritdoc/>
    public long HeldTotal => Interlocked.Read(ref _heldTotal);

    /// <inheritdoc/>
    public async Task SettleAsync(string serverNativeId, string? deviceNativeId, CancellationToken ct)
    {
        await SettleHeldAsync([new Target(serverNativeId, deviceNativeId)], ct).ConfigureAwait(false);
        await WaitFlushedAsync(ct).ConfigureAwait(false);
        ThrowIfLost();
    }

    /// <summary>Waits until no report of <paramref name="targets"/> held now is held any more; cancelled when the sink closes first.</summary>
    private async Task SettleHeldAsync(HashSet<Target> targets, CancellationToken ct)
    {
        List<Task> held = [];
        lock (_lock)
        {
            if (_closed)
            {
                // What was reported after the close is dropped without a trace: nothing may be acknowledged any more.
                throw new OperationCanceledException("The sink is closed.");
            }

            foreach (var target in targets)
            {
                if (_heldPerTarget.TryGetValue(target, out var reports))
                {
                    held.AddRange(reports.Select(r => (r.Gone ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task));
                }
            }
        }

        if (held.Count > 0)
        {
            await Task.WhenAll(held).WaitAsync(ct).ConfigureAwait(false);
        }
    }

    private void ThrowIfLost()
    {
        if (Volatile.Read(ref _lost))
        {
            throw new OperationCanceledException("The sink closed with reports undelivered.");
        }
    }

    /// <summary>
    /// Closes the sink (INT L6: nothing the connector reports afterwards is kept), sends what is buffered within
    /// <paramref name="drainTimeout"/> and drops the rest (log 1843).
    /// </summary>
    public async Task CloseAsync(TimeSpan drainTimeout)
    {
        lock (_lock)
        {
            if (_closed)
            {
                return;
            }

            _closed = true;
            _flushNow = true;
        }

        _wake.Writer.TryWrite(true);
        TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
        {
            if (_queue.Count == 0 && _inFlight.Count == 0)
            {
                drained.TrySetResult();
            }
            else
            {
                _waiters.Add((_seq, drained));
            }
        }

        try
        {
            await drained.Task.WaitAsync(drainTimeout, _time).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Dropped below.
        }

        await DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        lock (_lock)
        {
            _closed = true;
        }

        _map.Rebuilt -= OnMapRebuilt;
        await _holdTimer.DisposeAsync().ConfigureAwait(false);
        if (!_stop.IsCancellationRequested)
        {
            await _stop.CancelAsync().ConfigureAwait(false);
        }

        try
        {
            await _flusher.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Stopped.
        }

        int dropped;
        var unknown = 0;
        List<TaskCompletionSource> waiters;
        lock (_lock)
        {
            dropped = _queue.Count + _inFlight.Count;
            if (_mapRebuilt)
            {
                // Not in a rebuilt map: unknown, as when their hold ends.
                unknown = _held.Count;
            }
            else
            {
                dropped += _held.Count;
            }

            _queue.Clear();
            _inFlight = [];
            _coalescible.Clear();
            _lost = dropped > 0;
            waiters = [.. _waiters.Select(w => w.Done), .. _held.Select(h => h.Gone).OfType<TaskCompletionSource>()];
            _held.Clear();
            _heldPerTarget.Clear();
            _heldCount = 0;
            _knownUnknown.Clear();
            _waiters.Clear();
        }

        if (unknown > 0)
        {
            _counters.AddUnknown(unknown);
            IntegrationLog.HeldReportsDropped(_logger, _connection.Value, unknown);
        }

        if (dropped > 0)
        {
            _counters.AddRejected(dropped);
            IntegrationLog.SinkDropped(_logger, _connection.Value, dropped);
        }

        waiters.ForEach(w => w.TrySetCanceled());
        _stop.Dispose();
    }

    /// <inheritdoc/>
    public void ReportAs(Guid id, Action report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var outer = _reportId;
        _reportId = id;
        try
        {
            report();
        }
        finally
        {
            _reportId = outer;
        }
    }

    private Guid NewId() => _reportId ?? Guid.CreateVersion7(_time.GetUtcNow());

    private bool TryDevice(DeviceKey device, Action retry, out DeviceId id)
    {
        var target = new Target(device.ServerNativeId, device.NativeId);
        if (_end?.Refuses() == true)
        {
            id = default;
            return false;
        }

        if (_map.Snapshot.Ids.TryGetValue(device, out id))
        {
            ReplayHeldBefore(target);
            return true;
        }

        lock (_lock)
        {
            // Again under the lock: a rebuild that ended meanwhile has already replayed what was held.
            if (_map.Snapshot.Ids.TryGetValue(device, out id))
            {
                ReplayHeldBefore(target);
                return true;
            }

            if (Hold(target, retry))
            {
                return false;
            }
        }

        Unknown();
        return false;
    }

    private bool TryServer(string nativeId, Action retry, out MappedServer server)
    {
        var target = new Target(nativeId, null);
        if (_end?.Refuses() == true)
        {
            server = null!;
            return false;
        }

        if (_map.Snapshot.Servers.TryGetValue(nativeId, out server!))
        {
            ReplayHeldBefore(target);
            return true;
        }

        lock (_lock)
        {
            if (_map.Snapshot.Servers.TryGetValue(nativeId, out server!))
            {
                ReplayHeldBefore(target);
                return true;
            }

            if (Hold(target, retry))
            {
                return false;
            }
        }

        Unknown();
        return false;
    }

    private static bool InMap(DeviceMapSnapshot map, Target target) =>
        target.Device is { } device ? map.Ids.ContainsKey(new DeviceKey(target.Server, device)) : map.Servers.ContainsKey(target.Server);

    /// <summary>
    /// Keeps <paramref name="retry"/> (a replay of the original <c>Report*</c> call) until a rebuild contains its target;
    /// <see langword="false"/> when the report is unknown now. Before the first rebuild since connect: bounded by the sink's
    /// own capacity, oldest dropped first. Afterwards: bounded in time and count, and a full hold refuses the new report
    /// rather than losing the first one of another device. Called with the lock held.
    /// </summary>
    private bool Hold(Target target, Action retry)
    {
        if (_closed)
        {
            return false;
        }

        if (!_mapRebuilt)
        {
            if (_held.Count >= _capacity)
            {
                var dropped = RemoveHeld(_held.First!);
                _counters.AddRejected(1);
                dropped.Gone?.TrySetResult();
            }
        }
        else if (_held.Count >= Math.Min(MaxHeld, _capacity) || (_heldPerTarget.TryGetValue(target, out var ofTarget) && ofTarget.Count >= MaxHeldPerTarget) || _knownUnknown.Contains(target))
        {
            return false;
        }

        _lastReport = _time.GetTimestamp();
        var held = new HeldReport(target, retry, _lastReport, _reportId);
        if (_replaying is { } replayed)
        {
            held.Gone = replayed.Gone;
            replayed.HeldAnew = true;
        }

        _held.AddLast(held);
        if (!_heldPerTarget.TryGetValue(target, out var reports))
        {
            _heldPerTarget[target] = reports = new Queue<HeldReport>();
        }

        reports.Enqueue(held);
        Interlocked.Increment(ref _heldTotal);
        Volatile.Write(ref _heldCount, _held.Count);
        if (_mapRebuilt && !_holdTimerArmed)
        {
            _holdTimerArmed = true;
            _holdTimer.Change(_holdTime, Timeout.InfiniteTimeSpan);
        }

        return true;
    }

    /// <summary>Takes a held report out, always the oldest of its target. The caller completes its <see cref="HeldReport.Gone"/>.</summary>
    private HeldReport RemoveHeld(LinkedListNode<HeldReport> node)
    {
        var report = node.Value;
        _held.Remove(node);
        Volatile.Write(ref _heldCount, _held.Count);
        var reports = _heldPerTarget[report.Target];
        reports.Dequeue();
        if (reports.Count == 0)
        {
            _heldPerTarget.Remove(report.Target);
        }

        return report;
    }

    /// <summary>
    /// Replays what is held before a newer report of <paramref name="target"/> goes on: it can resolve between the map's
    /// swap and <see cref="OnMapRebuilt"/>, and must not overtake the older ones.
    /// </summary>
    private void ReplayHeldBefore(Target target)
    {
        if (Volatile.Read(ref _heldCount) == 0)
        {
            return;
        }

        lock (_lock)
        {
            if (!_closed && _heldPerTarget.ContainsKey(target))
            {
                ReplayHeld(all: false);
            }
        }
    }

    /// <summary>
    /// Replays the held reports whose target the rebuilt map contains; the others wait for a later rebuild until their hold
    /// ends. The first rebuild since connect replays everything: what still does not resolve is held anew, within the limits.
    /// </summary>
    private void OnMapRebuilt()
    {
        lock (_lock)
        {
            if (_closed)
            {
                return;
            }

            var first = !_mapRebuilt;
            _mapRebuilt = true;
            var map = _map.Snapshot;
            _knownUnknown.RemoveWhere(t => InMap(map, t));
            ForgetSourceTimes(map);
            ReplayHeld(all: first);
        }
    }

    /// <summary>Forgets the source times of the devices and servers that are no longer in the map.</summary>
    private void ForgetSourceTimes(DeviceMapSnapshot map)
    {
        if (_sourceTimes.Count == 0)
        {
            return;
        }

        HashSet<Guid> known = [.. map.Ids.Values.Select(d => d.Value), .. map.Servers.Values.Select(s => s.Id.Value)];
        foreach (var key in _sourceTimes.Keys.Where(k => !known.Contains(k.Target)).ToList())
        {
            _sourceTimes.Remove(key);
        }
    }

    /// <summary>Takes the held reports that resolve (or all), then replays them in order; the lock is held throughout, so no newer report gets between.</summary>
    private void ReplayHeld(bool all)
    {
        var map = _map.Snapshot;
        List<HeldReport> replay = [];
        for (var node = _held.First; node is not null;)
        {
            var next = node.Next;
            if (all || InMap(map, node.Value.Target))
            {
                replay.Add(RemoveHeld(node));
            }

            node = next;
        }

        var (outer, outerId) = (_replaying, _reportId);
        foreach (var report in replay)
        {
            _replaying = report;
            _reportId = report.Id;
            try
            {
                report.Retry();
            }
            catch (Exception ex)
            {
                IntegrationLog.RuntimeOperationFailed(_logger, ex, _connection.Value, "held observation");
            }

            if (!report.HeldAnew)
            {
                report.Gone?.TrySetResult();
            }
        }

        (_replaying, _reportId) = (outer, outerId);
    }

    /// <summary>Counts the reports whose hold ended as unknown and arms the timer for the next one.</summary>
    private void OnHoldTimer()
    {
        List<HeldReport> expired = [];
        lock (_lock)
        {
            _holdTimerArmed = false;
            if (_closed)
            {
                return;
            }

            while (_held.First is { } node)
            {
                var left = _holdTime - _time.GetElapsedTime(node.Value.HeldAt);
                if (left > TimeSpan.Zero)
                {
                    // Never below the timer's resolution, else it could fire again at once.
                    _holdTimerArmed = true;
                    _holdTimer.Change(left < _minHoldCheck ? _minHoldCheck : left, Timeout.InfiniteTimeSpan);
                    break;
                }

                if (_knownUnknown.Count >= MaxHeld)
                {
                    // Bounded: forgetting them only means that their next reports are held once more.
                    _knownUnknown.Clear();
                }

                _knownUnknown.Add(node.Value.Target);
                expired.Add(RemoveHeld(node));
            }
        }

        foreach (var report in expired)
        {
            Unknown();
            report.Gone?.TrySetResult();
        }
    }

    private bool TryPath(string text, out PropertyPath path)
    {
        if (PropertyPath.Parse(text).TryGetValue(out path, out _))
        {
            return true;
        }

        Refuse("property", text);
        return false;
    }

    private void Refuse(string kind, string path)
    {
        _counters.AddRejected(1);
        IntegrationLog.ObservationRejected(_logger, _connection.Value, "common.value.invalid_format", kind + " " + path);
    }

    private void Unknown()
    {
        if (Volatile.Read(ref _closed))
        {
            return;
        }

        _counters.AddUnknown();
        var count = Interlocked.Increment(ref _unknownSinceLog);
        var last = Interlocked.Read(ref _lastUnknownLog);
        if (_time.GetElapsedTime(last) >= _unknownLogInterval && Interlocked.CompareExchange(ref _lastUnknownLog, _time.GetTimestamp(), last) == last)
        {
            Interlocked.Add(ref _unknownSinceLog, -count);
            IntegrationLog.UnknownDevices(_logger, _connection.Value, count);
        }
    }

    private void Enqueue(Observation observation, (Guid, string)? coalesceKey)
    {
        bool wake;
        CheckSourceTime(observation);
        lock (_lock)
        {
            if (_closed)
            {
                return;
            }

            var seq = ++_seq;
            _lastReport = _time.GetTimestamp();
            if (_queue.Count + _inFlight.Count >= _capacity && coalesceKey is { } key)
            {
                if (_coalescible.TryGetValue(key, out var existing))
                {
                    // Keeps the place of the value it replaces (a property that changes all the time is not starved).
                    existing.Observation = observation;
                    return;
                }

                var entry = new Entry(observation, seq, _time.GetTimestamp(), key);
                _coalescible[key] = entry;
                _queue.AddLast(entry);
            }
            else
            {
                _queue.AddLast(new Entry(observation, seq, _time.GetTimestamp(), null));
            }

            wake = _queue.Count == 1 || _queue.Count >= BatchSize;
        }

        if (wake)
        {
            _wake.Writer.TryWrite(true);
        }
    }

    /// <summary>
    /// Counts a value whose source time is before that of the value reported before it. It is kept all the same (IRT §8.2): when the
    /// clock of a source is set back, refusing it would lose a real change. The count shows a connector that breaks INT §6.1.
    /// </summary>
    private void CheckSourceTime(Observation observation)
    {
        if (observation is not { Kind: ObservationKind.Property, SourceTime: { } sourceTime, Property: { } property }
            || (observation.Device?.Value ?? observation.Server?.Value) is not { } target)
        {
            return;
        }

        long previous;
        lock (_lock)
        {
            if (_closed)
            {
                return;
            }

            ref var last = ref CollectionsMarshal.GetValueRefOrAddDefault(_sourceTimes, (target, property.Value), out var known);
            (previous, last) = (last, sourceTime.UtcTicks);
            if (!known || previous <= sourceTime.UtcTicks)
            {
                return;
            }
        }

        if (_counters.CountSourceTimeBack(_time) is > 0 and var count)
        {
            IntegrationLog.SourceTimeWentBack(_logger, _connection.Value, count, property.Value, new DateTimeOffset(previous, TimeSpan.Zero), sourceTime.ToUniversalTime());
        }
    }

    private long FlushedSeq() =>
        (_inFlight.Count > 0 ? _inFlight[0].Seq : _queue.First is { } first ? first.Value.Seq : _seq + 1) - 1;

    private SinkFlushResult TakeReport()
    {
        var accepted = _counters.Accepted;
        var rejected = _counters.Rejected;
        var unknown = _counters.Unknown;
        var result = new SinkFlushResult((int)(accepted - _reportedAccepted), (int)(rejected - _reportedRejected), (int)(unknown - _reportedUnknown));
        (_reportedAccepted, _reportedRejected, _reportedUnknown) = (accepted, rejected, unknown);
        return result;
    }

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _wake.Reader.ReadAsync(ct).ConfigureAwait(false);
                while (!ct.IsCancellationRequested && await WaitForBatchAsync(ct).ConfigureAwait(false) is { Count: > 0 } batch)
                {
                    await SendAsync(batch, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // Never leaves the flusher dead with reports waiting: log, pause, go on.
                IntegrationLog.RuntimeOperationFailed(_logger, ex, _connection.Value, "sink flush");
                await Task.Delay(_retryDelay, _time, ct).ConfigureAwait(false);
                _wake.Writer.TryWrite(true);
            }
        }
    }

    /// <summary>Waits until 500 items are buffered, a flush is asked for, or the oldest item has waited 50 ms; takes a batch.</summary>
    private async Task<List<Observation>?> WaitForBatchAsync(CancellationToken ct)
    {
        while (true)
        {
            TimeSpan wait;
            lock (_lock)
            {
                if (_queue.Count == 0)
                {
                    _flushNow = false;
                    return null;
                }

                var waited = _time.GetElapsedTime(_queue.First!.Value.EnqueuedAt);
                if (_queue.Count >= BatchSize || _flushNow || waited >= FlushInterval)
                {
                    return TakeBatch();
                }

                wait = FlushInterval - waited;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var delay = Task.Delay(wait, _time, timeout.Token);
            var woken = _wake.Reader.WaitToReadAsync(timeout.Token).AsTask();
            await Task.WhenAny(delay, woken).ConfigureAwait(false);
            await timeout.CancelAsync().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            _wake.Reader.TryRead(out _);
        }
    }

    private List<Observation> TakeBatch()
    {
        var batch = new List<Observation>(Math.Min(BatchSize, _queue.Count));
        var taken = new List<Entry>(batch.Capacity);
        while (batch.Count < BatchSize && _queue.First is { } node)
        {
            _queue.RemoveFirst();
            var entry = node.Value;
            if (entry.CoalesceKey is { } key && _coalescible.TryGetValue(key, out var indexed) && ReferenceEquals(indexed, entry))
            {
                _coalescible.Remove(key);
            }

            taken.Add(entry);
            batch.Add(entry.Observation);
        }

        if (_queue.Count == 0)
        {
            _flushNow = false;
        }

        _inFlight = taken;
        return batch;
    }

    private async Task SendAsync(List<Observation> batch, CancellationToken ct)
    {
        while (true)
        {
            try
            {
                var result = await _ingest.IngestAsync(batch, ct).ConfigureAwait(false);
                _counters.AddAccepted(result.Accepted + result.Unchanged + result.Coalesced);
                _counters.AddRejected(result.Rejected.Count);
                foreach (var rejected in result.Rejected.Take(10))
                {
                    IntegrationLog.ObservationRejected(_logger, _connection.Value, rejected.Error.Code.Value, rejected.ObservationId.ToString("D"));
                }

                break;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // The ingest throws only on cancellation (PIP §6); anything else is retried with the same ids (deduplicated).
                IntegrationLog.SinkIngestFailed(_logger, ex, _connection.Value, batch.Count);
                await Task.Delay(_retryDelay, _time, ct).ConfigureAwait(false);
            }
        }

        List<TaskCompletionSource> done = [];
        lock (_lock)
        {
            _inFlight = [];
            var flushed = FlushedSeq();
            for (var i = _waiters.Count - 1; i >= 0; i--)
            {
                if (_waiters[i].Seq <= flushed)
                {
                    done.Add(_waiters[i].Done);
                    _waiters.RemoveAt(i);
                }
            }
        }

        done.ForEach(d => d.TrySetResult());
    }

    /// <summary>What a report is about: a device of a server, or the server itself (<see cref="Device"/> null).</summary>
    private readonly record struct Target(string Server, string? Device);

    private sealed class HeldReport(Target target, Action retry, long heldAt, Guid? id)
    {
        public Target Target { get; } = target;

        public Action Retry { get; } = retry;

        public long HeldAt { get; } = heldAt;

        /// <summary>The id given by <see cref="ReportAs"/>, if any.</summary>
        public Guid? Id { get; } = id;

        /// <summary>Completes when the report is no longer held (created by who waits for it).</summary>
        public TaskCompletionSource? Gone { get; set; }

        /// <summary>Whether its replay did not resolve: another held report took its place (and <see cref="Gone"/>).</summary>
        public bool HeldAnew { get; set; }
    }

    private sealed class Entry(Observation observation, long seq, long enqueuedAt, (Guid, string)? coalesceKey)
    {
        public Observation Observation { get; set; } = observation;

        public long Seq { get; } = seq;

        public long EnqueuedAt { get; } = enqueuedAt;

        public (Guid, string)? CoalesceKey { get; } = coalesceKey;
    }
}
