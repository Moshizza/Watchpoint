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
    private readonly Lock _lostLock = new();
    private ConnectionLosses? _losses;
    private long _lostSinceLog;
    private long? _lastLostLog;

    /// <summary>The shortest time between two logs of source times that went back.</summary>
    public static readonly TimeSpan BackLogInterval = TimeSpan.FromHours(1);

    /// <summary>The shortest time between two logs of lost reports.</summary>
    public static readonly TimeSpan LostLogInterval = TimeSpan.FromHours(1);

    /// <summary>Gets the reports lost before the sink could take them, if any.</summary>
    public ConnectionLosses? Losses => Volatile.Read(ref _losses);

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

    /// <summary>Counts reports that were lost; they are rejected as well.</summary>
    /// <returns>How many to log now: at most once in <see cref="LostLogInterval"/>, else 0.</returns>
    public long CountLost(long count, TimeProvider time)
    {
        AddRejected(count);
        lock (_lostLock)
        {
            Volatile.Write(ref _losses, new ConnectionLosses((_losses?.Count ?? 0) + count, time.GetUtcNow()));
            _lostSinceLog += count;
            if (_lastLostLog is { } last && time.GetElapsedTime(last) < LostLogInterval)
            {
                return 0;
            }

            _lastLostLog = time.GetTimestamp();
            (var toLog, _lostSinceLog) = (_lostSinceLog, 0);
            return toLog;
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
/// flusher, not the connector. In a cluster it is one batch at a time for each partition: one that waits for its next owner
/// (PIP §8.1) holds up neither the others nor, after <see cref="HoldBackAfter"/>, a flush that does not ask for it. Beyond <c>SinkBuffer</c> the reports spill into an overflow as large again; beyond that,
/// property reports are coalesced latest-per-(target, path) in place and events and health are kept. The first state of a device
/// since the connection was made waits in a queue of its own, so that it holds up nothing else (<see cref="IsFirstState"/>). A report whose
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

    /// <summary>In a cluster: how long a flush waits for a partition that does not take its batch.</summary>
    public static readonly TimeSpan HoldBackAfter = TimeSpan.FromSeconds(1);

    /// <summary>The reports held after the first rebuild (at most the buffer's capacity): one first report for each device of
    /// a large discovery (C-MQTT's default <c>maxDevices</c>).</summary>
    public const int MaxHeld = 10_000;

    /// <summary>The reports held for one target after the first rebuild: a chatty device cannot fill the hold alone.</summary>
    public const int MaxHeldPerTarget = 100;

    /// <summary>In a cluster: how many first states of a partition are sent at once at least, while others wait too.</summary>
    public const int MinFirstStates = 50;

    /// <summary>How long after a command to a device was given to the connector its reports are not first states.</summary>
    public static readonly TimeSpan CommandWindow = TimeSpan.FromMinutes(1);

    /// <summary>From how many devices on those whose <see cref="CommandWindow"/> is over are looked for and forgotten.</summary>
    private const int MinCommandedToClean = 1_000;

    /// <summary>First states that take longer than this are logged.</summary>
    public static readonly TimeSpan LongFirstStates = TimeSpan.FromSeconds(10);

    /// <summary>A flush that waits for every partition.</summary>
    private const ulong AllLanes = ulong.MaxValue;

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

    // One lane per partition in a cluster, else one for all (guarded by _lock).
    private readonly Lane[] _lanes;
    private int _queued;
    private int _sending;

    // Of what is queued or being sent: the first states, and the rest.
    private int _firstStates;
    private int _fresh;

    // The place of the last report that is not a first state. A flush was asked for up to _flushTo, and for first states.
    private long _place;
    private long _flushTo;
    private bool _flushFirstStates;
    private int _nextLane;

    // What was reported of each device since the connection was made; the path of its health is empty.
    private readonly HashSet<(Guid Target, string Path)> _reported = [];
    private bool _connected;

    // The devices with reports on their way, and those a command was given for, with the time.
    private readonly Dictionary<Guid, Pending> _pending = [];
    private readonly Dictionary<Guid, long> _commanded = [];
    private int _cleanCommandedAt = MinCommandedToClean;
    private long _firstStatesSince;
    private long _firstStatesSent;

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
    private readonly List<Waiter> _waiters = [];
    private readonly Dictionary<string, Connectivity> _serverConnectivity = new(StringComparer.Ordinal);
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _flusher;
    private bool _closed;
    private bool _flooding;
    private long _reportedAccepted;
    private long _reportedRejected;
    private long _reportedUnknown;
    private long _unknownSinceLog;
    private long _lastUnknownLog;
    private long _lastReport;

    public ObservationSink(ConnectionId connection, IObservationIngest ingest, DeviceMap map, ConnectionCounterSource counters,
        Action<InventorySnapshot> onInventory, int bufferSize, TimeSpan holdTime, TimeProvider time, ILogger logger, InstanceEnd? end = null, bool clustered = false)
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
        _lanes = [.. Enumerable.Range(0, clustered ? Partitioning.PartitionCount : 1).Select(i => new Lane(i))];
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
                return _queued + _sending + _held.Count;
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

    /// <summary>Gets the properties and healths remembered as reported since the connection was made (tests).</summary>
    internal int RememberedReported
    {
        get
        {
            lock (_lock)
            {
                return _reported.Count;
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
        Event(device, eventPath, payload, sourceTime, null, replayed: false);

    public void ReportKeyedEvent(DeviceKey device, string eventPath, string key, DateTimeOffset sourceTime, IReadOnlyDictionary<string, WpValue>? payload = null) =>
        Event(device, eventPath, payload, sourceTime, key, replayed: false);

    /// <inheritdoc/>
    public void ReportReplayedEvent(DeviceKey device, string eventPath, IReadOnlyDictionary<string, WpValue>? payload, DateTimeOffset sourceTime, string? key) =>
        Event(device, eventPath, payload, sourceTime, key, replayed: true);

    private void Event(DeviceKey device, string eventPath, IReadOnlyDictionary<string, WpValue>? payload, DateTimeOffset? sourceTime, string? key, bool replayed)
    {
        var at = sourceTime ?? _time.GetUtcNow();
        if (!TryDevice(device, () => Event(device, eventPath, payload, at, key, replayed), out var id))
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
            Id = sourceTime is { } time && !string.IsNullOrEmpty(key) ? EventIds.Of(_connection, device, eventPath, key, time, payload) : NewId(),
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
        await WaitFlushedAsync([], ct).ConfigureAwait(false);
        lock (_lock)
        {
            return TakeReport();
        }
    }

    /// <summary>
    /// Waits until everything enqueued before the call is ingested, of the first states only those of <paramref name="targets"/> (of
    /// all devices when a target is not in the map any more). In a cluster, a partition that does not take its batch is not waited
    /// for, unless one of <paramref name="targets"/> is in it.
    /// </summary>
    private async Task WaitFlushedAsync(IReadOnlyCollection<Target> targets, CancellationToken ct)
    {
        List<Task> waits = [];
        lock (_lock)
        {
            var always = PartitionsOf(targets);
            var map = _map.Snapshot;
            var everything = false;
            foreach (var target in targets)
            {
                if (IdOf(map, target) is not { } id)
                {
                    everything = true;
                }
                else if (_pending.TryGetValue(id, out var pending) && pending.FirstStates.Count > 0)
                {
                    // They go in order: with the last one all are there.
                    waits.Add((pending.FirstStates[^1].Gone ??= NewSignal()).Task);
                }
            }

            _flushFirstStates |= waits.Count > 0 || (everything && _firstStates > 0);
            var waiter = new Waiter(_place, always, everything, NewSignal());
            if (!IsFlushed(waiter))
            {
                _waiters.Add(waiter);
                _flushTo = _place;
                waits.Add(waiter.Done.Task);
            }
        }

        if (waits.Count == 0)
        {
            return;
        }

        _wake.Writer.TryWrite(true);
        await Task.WhenAll(waits).WaitAsync(ct).ConfigureAwait(false);
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The id of a device or server, <see langword="null"/> when it is not in the map.</summary>
    private static Guid? IdOf(DeviceMapSnapshot map, Target target)
    {
        if (target.Device is { } device)
        {
            return map.Ids.TryGetValue(new DeviceKey(target.Server, device), out var id) ? id.Value : null;
        }

        return map.Servers.TryGetValue(target.Server, out var server) ? server.Id.Value : null;
    }

    public async ValueTask<SinkFlushResult> FlushAsync(IReadOnlyCollection<DeviceKey> devices, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(devices);
        HashSet<Target> targets = [.. devices.Select(d => new Target(d.ServerNativeId, d.NativeId))];
        await SettleHeldAsync(targets, ct).ConfigureAwait(false);
        await WaitFlushedAsync(targets, ct).ConfigureAwait(false);
        ThrowIfLost();
        lock (_lock)
        {
            return TakeReport();
        }
    }

    /// <inheritdoc/>
    public long HeldTotal => Interlocked.Read(ref _heldTotal);

    /// <inheritdoc/>
    public async Task SettleAsync(string serverNativeId, string? deviceNativeId, CancellationToken ct)
    {
        HashSet<Target> targets = [new Target(serverNativeId, deviceNativeId)];
        await SettleHeldAsync(targets, ct).ConfigureAwait(false);
        await WaitFlushedAsync(targets, ct).ConfigureAwait(false);
        ThrowIfLost();
    }

    /// <inheritdoc/>
    public bool IsOnItsWay(string serverNativeId, string? deviceNativeId)
    {
        var target = new Target(serverNativeId, deviceNativeId);
        var partitions = PartitionsOf([target]);
        lock (_lock)
        {
            return (IdOf(_map.Snapshot, target) is { } id && _pending.TryGetValue(id, out var pending) && pending.FirstStates.Count > 0)
                || (_lanes.Length > 1 && _lanes.Any(l => (partitions & l.Bit) != 0 && l.OldestPlace != long.MaxValue));
        }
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
            _flushTo = _place;
            _flushFirstStates = true;
        }

        _wake.Writer.TryWrite(true);
        TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
        {
            if (_queued == 0 && _sending == 0)
            {
                drained.TrySetResult();
            }
            else
            {
                _waiters.Add(new Waiter(_place, AllLanes, true, drained));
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
            dropped = _queued + _sending;
            if (_mapRebuilt)
            {
                // Not in a rebuilt map: unknown, as when their hold ends.
                unknown = _held.Count;
            }
            else
            {
                dropped += _held.Count;
            }

            var left = _lanes.SelectMany(l => l.Order.Concat(l.FirstStates.Queue).Concat(l.FirstStates.InFlight)).Select(e => e.Gone).OfType<TaskCompletionSource>();
            waiters = [.. _waiters.Select(w => w.Done), .. left, .. _held.Select(h => h.Gone).OfType<TaskCompletionSource>()];
            foreach (var lane in _lanes)
            {
                lane.Clear();
            }

            _queued = _sending = _fresh = _firstStates = 0;
            _coalescible.Clear();
            _lost = dropped > 0;
            _held.Clear();
            _heldPerTarget.Clear();
            _heldCount = 0;
            _knownUnknown.Clear();
            _waiters.Clear();
            _pending.Clear();
            _reported.Clear();
            _commanded.Clear();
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

    /// <inheritdoc/>
    public void CountLost(long count)
    {
        if (_counters.CountLost(count, _time) is > 0 and var lost)
        {
            IntegrationLog.ReportsLost(_logger, _connection.Value, lost);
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

        // The connector speaks, also when nobody imported what it speaks of; a replay is not the connector.
        var now = _time.GetTimestamp();
        if (_replaying is null)
        {
            _lastReport = now;
        }

        if (!_mapRebuilt)
        {
            if (_held.Count >= _capacity)
            {
                var dropped = RemoveHeld(_held.First!);
                CountLost(1);
                dropped.Gone?.TrySetResult();
            }
        }
        else if (_held.Count >= Math.Min(MaxHeld, _capacity) || (_heldPerTarget.TryGetValue(target, out var ofTarget) && ofTarget.Count >= MaxHeldPerTarget) || _knownUnknown.Contains(target))
        {
            return false;
        }

        var held = new HeldReport(target, retry, now, _reportId);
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
    /// ends. The first rebuild since connect that has the whole inventory replays everything: what still does not resolve is held anew, within the limits.
    /// </summary>
    private void OnMapRebuilt()
    {
        lock (_lock)
        {
            if (_closed)
            {
                return;
            }

            var first = !_mapRebuilt && _map.Ready;
            _mapRebuilt |= first;
            var map = _map.Snapshot;
            _knownUnknown.RemoveWhere(t => InMap(map, t));
            ForgetTargets(map);
            ReplayHeld(all: first);
        }
    }

    /// <summary>
    /// What <paramref name="next"/> contains gets into the map soon: its reports are held again, also those of a device that was known to be unknown because
    /// nobody had imported it.
    /// </summary>
    public void Expect(DeviceMapSnapshot next)
    {
        lock (_lock)
        {
            _knownUnknown.RemoveWhere(t => InMap(next, t));
        }
    }

    /// <summary>Forgets the source times and the first states of the devices and servers that are no longer in the map.</summary>
    private void ForgetTargets(DeviceMapSnapshot map)
    {
        if (_sourceTimes.Count == 0 && _reported.Count == 0)
        {
            return;
        }

        HashSet<Guid> known = [.. map.Ids.Values.Select(d => d.Value), .. map.Servers.Values.Select(s => s.Id.Value)];
        foreach (var key in _sourceTimes.Keys.Where(k => !known.Contains(k.Target)).ToList())
        {
            _sourceTimes.Remove(key);
        }

        _reported.RemoveWhere(r => !known.Contains(r.Target));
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

            _lastReport = _time.GetTimestamp();
            var target = observation.Device?.Value ?? observation.Server?.Value ?? Guid.Empty;
            var lane = LaneOf(observation);
            if (!_pending.TryGetValue(target, out var pending))
            {
                _pending[target] = pending = new Pending();
            }

            if (IsFirstState(observation, target, pending, out var same))
            {
                if (same is not null)
                {
                    same.Observation = observation;
                    return;
                }

                var first = new Entry(observation, target, _lastReport, null) { IsFirstState = true };
                first.Node = lane.FirstStates.Queue.AddLast(first);
                pending.FirstStates.Add(first);
                if (_firstStates++ == 0)
                {
                    (_firstStatesSince, _firstStatesSent) = (_lastReport, 0);
                }

                _queued++;
                wake = Wakes(lane.FirstStates);
            }
            else
            {
                wake = Promote(lane, pending);
                var full = _fresh >= _capacity;
                if (full && coalesceKey is { } waiting && _coalescible.TryGetValue(waiting, out var existing))
                {
                    // Keeps the place of the value it replaces (a property that changes all the time is not starved).
                    existing.Observation = observation;
                    return;
                }

                var entry = new Entry(observation, target, _lastReport, full ? coalesceKey : null);
                if (entry.CoalesceKey is { } key)
                {
                    _coalescible[key] = entry;
                }

                _queued++;
                wake |= AddFresh(lane, pending, entry);
            }
        }

        if (wake)
        {
            _wake.Writer.TryWrite(true);
        }
    }

    /// <summary>
    /// Whether a report is a first state (IRT §8.3): the first one of a property or of the health of a device since the connection was
    /// made, or the same again while that one waits. It then waits behind everything else, because at a start there is one for each
    /// property of each device. Whatever is not certain is none: an event, a change, a report about a server, what a command caused,
    /// and all reports of a device that has others on their way or was given a command. Called with the lock held.
    /// </summary>
    /// <param name="observation">The report.</param>
    /// <param name="target">Its device or server.</param>
    /// <param name="pending">What is on its way of the device.</param>
    /// <param name="same">The first state that waits with the same value: the report takes its place.</param>
    private bool IsFirstState(Observation observation, Guid target, Pending pending, out Entry? same)
    {
        same = null;
        if (!_connected || observation.Device is null || observation.Kind is not (ObservationKind.Property or ObservationKind.Health))
        {
            return false;
        }

        var path = observation.Property?.Value ?? string.Empty;
        var never = _reported.Add((target, path));
        if (pending.Fresh > 0 || observation.CorrelatedCommand is not null || IsCommanded(target))
        {
            return false;
        }

        if (pending.FirstStates.FindLast(e => (e.Observation.Property?.Value ?? string.Empty) == path) is not { } last)
        {
            return never;
        }

        if (!SameState(last.Observation, observation))
        {
            return false;
        }

        same = last.Node is null ? null : last;
        return true;
    }

    private static bool SameState(Observation a, Observation b) =>
        a.Kind == b.Kind && a.Value == b.Value && a.Quality == b.Quality && a.ReportedUnit == b.ReportedUnit && a.Health?.Connectivity == b.Health?.Connectivity
        && a.Health?.Reason == b.Health?.Reason && (a.Health?.Faults ?? []).SequenceEqual(b.Health?.Faults ?? [], StringComparer.Ordinal);

    /// <summary>Moves the waiting first states of a device to the other reports, before a newer one of the device. Called with the lock held.</summary>
    /// <returns>Whether the flusher has to look.</returns>
    private bool Promote(Lane lane, Pending pending)
    {
        if (pending.FirstStates.Count == 0 || pending.FirstStates[^1].Node is null)
        {
            return false;
        }

        // All out first: only those being sent are waited for.
        var waiting = pending.FirstStates.FindAll(e => e.Node is not null);
        pending.FirstStates.RemoveAll(e => e.Node is not null);
        FirstStatesGone(waiting.Count);
        var wake = false;
        foreach (var entry in waiting)
        {
            lane.FirstStates.Queue.Remove(entry.Node!);
            entry.Node = null;
            entry.IsFirstState = false;
            wake |= AddFresh(lane, pending, entry);
        }

        return wake;
    }

    /// <summary>First states were taken, or are none any more: with the last one a flush that asked for them is over. Called with the lock held.</summary>
    private void FirstStatesGone(int count)
    {
        _firstStates -= count;
        _flushFirstStates &= _firstStates > 0;
    }

    /// <summary>Queues a report that is not a first state, behind the first states of its device that are being sent. Called with the lock held.</summary>
    /// <returns>Whether the flusher has to look.</returns>
    private bool AddFresh(Lane lane, Pending pending, Entry entry)
    {
        entry.Place = ++_place;
        lane.Order.Enqueue(entry);
        pending.Fresh++;
        _fresh++;
        if (pending.FirstStates.Count > 0)
        {
            pending.Behind.Add(entry);
            return false;
        }

        lane.Fresh.Queue.AddLast(entry);
        return Wakes(lane.Fresh);
    }

    /// <summary>Whether the flusher has to look after a report was queued: not while a batch is under way, the next one goes when that is taken.</summary>
    private bool Wakes(Track track) => !track.IsBusy && (track.Queue.Count == 1 || _queued >= BatchSize);

    private bool IsCommanded(Guid device) => _commanded.TryGetValue(device, out var at) && _time.GetElapsedTime(at) < CommandWindow;

    /// <summary>Commands for devices were given to the connector, or have their answers: what the devices report now is not a first state.</summary>
    /// <param name="devices">The devices of the commands sent together.</param>
    public void OnCommand(params IReadOnlyCollection<DeviceKey> devices)
    {
        var ids = _map.Snapshot.Ids;
        var wake = false;
        lock (_lock)
        {
            if (_closed)
            {
                return;
            }

            foreach (var device in devices)
            {
                if (!ids.TryGetValue(device, out var id))
                {
                    continue;
                }

                _commanded[id.Value] = _time.GetTimestamp();
                wake |= _pending.TryGetValue(id.Value, out var pending) && Promote(LaneOf(id.Value), pending);
            }

            if (_commanded.Count >= _cleanCommandedAt)
            {
                // Only when they are twice as many as the last cleaning left: with many commands at once it would find nothing each time.
                foreach (var old in _commanded.Keys.Where(k => !IsCommanded(k)).ToList())
                {
                    _commanded.Remove(old);
                }

                _cleanCommandedAt = Math.Max(MinCommandedToClean, 2 * _commanded.Count);
            }
        }

        if (wake)
        {
            _wake.Writer.TryWrite(true);
        }
    }

    /// <summary>The connector says how its connection is: with each new one the states of the devices come anew.</summary>
    /// <param name="status">The status.</param>
    public void OnConnection(Integration.Abstractions.Context.ConnectionStatus status)
    {
        lock (_lock)
        {
            var connected = status is Integration.Abstractions.Context.ConnectionStatus.Connected or Integration.Abstractions.Context.ConnectionStatus.Degraded;
            if (connected != _connected)
            {
                _connected = connected;
                _reported.Clear();
                _reported.TrimExcess();
            }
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

    private Lane LaneOf(Observation observation) => LaneOf(observation.Device?.Value ?? observation.Server?.Value ?? Guid.Empty);

    private Lane LaneOf(Guid target) => _lanes.Length == 1 ? _lanes[0] : _lanes[Partitioning.Of(target)];

    /// <summary>The partitions of some targets, a bit each; all of them when one is not in the map any more: its reports can be in any.</summary>
    private ulong PartitionsOf(IReadOnlyCollection<Target> targets)
    {
        if (_lanes.Length == 1)
        {
            return AllLanes;
        }

        var map = _map.Snapshot;
        var partitions = 0UL;
        foreach (var target in targets)
        {
            if (target.Device is { } device && map.Ids.TryGetValue(new DeviceKey(target.Server, device), out var id))
            {
                partitions |= 1UL << Partitioning.Of(id);
            }
            else if (target.Device is null && map.Servers.TryGetValue(target.Server, out var server))
            {
                partitions |= 1UL << Partitioning.Of(server.Id);
            }
            else
            {
                return AllLanes;
            }
        }

        return partitions;
    }

    /// <summary>
    /// Whether everything a flush waits for is ingested: up to its place, except what a partition holds back that is not in its
    /// <see cref="Waiter.Always"/>. Nothing is excepted when the buffer is full: then a flush is the back-pressure (INT S2). First states
    /// do not count for either: there is one for each property at most. Called with the lock held.
    /// </summary>
    private bool IsFlushed(Waiter waiter)
    {
        if (waiter.FirstStates && _firstStates > 0)
        {
            return false;
        }

        foreach (var lane in _lanes)
        {
            if (lane.OldestPlace <= waiter.Place && ((waiter.Always & lane.Bit) != 0 || !IsHeldBack(lane) || _fresh >= _capacity / 2))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>In a cluster: whether the partition has not taken its batch for <see cref="HoldBackAfter"/>.</summary>
    private bool IsHeldBack(Lane lane) => IsHeldBack(lane.Fresh.IsBusy ? lane.Fresh : lane.FirstStates);

    private bool IsHeldBack(Track track) => track.IsBusy && _time.GetElapsedTime(track.SentAt) >= HoldBackAfter;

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
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await SendDueAsync(ct).ConfigureAwait(false);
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
                }
            }
        }
        finally
        {
            await Task.WhenAll(_lanes.SelectMany(l => new[] { l.Fresh.Sending, l.FirstStates.Sending })).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>
    /// Sends a batch of every lane that has none under way, when 500 items are buffered, a flush is asked for, or the oldest item has
    /// waited 50 ms. Otherwise waits until one of these can be true, or a flush need not wait any longer. The first states have a
    /// batch of their own beside it.
    /// </summary>
    private async Task SendDueAsync(CancellationToken ct)
    {
        List<(Lane Lane, Track Track)> due = [];
        List<TaskCompletionSource> flushed;
        var wait = Timeout.InfiniteTimeSpan;
        lock (_lock)
        {
            var all = _lanes.Sum(l => l.Fresh.IsBusy ? 0 : l.Fresh.Queue.Count) >= BatchSize;
            foreach (var lane in _lanes)
            {
                if (lane.Fresh.Queue.First is { } oldest && !lane.Fresh.IsBusy)
                {
                    var left = FlushInterval - _time.GetElapsedTime(oldest.Value.EnqueuedAt);
                    if (all || lane.OldestPlace <= _flushTo || left <= TimeSpan.Zero)
                    {
                        TakeBatch(lane.Fresh, BatchSize);
                        due.Add((lane, lane.Fresh));
                    }
                    else
                    {
                        wait = Sooner(wait, left);
                    }
                }
            }

            if (_firstStates > 0)
            {
                wait = Sooner(wait, TakeFirstStates(due));
            }

            if (_waiters.Count > 0 && _lanes.Length > 1)
            {
                foreach (var track in _lanes.SelectMany(l => new[] { l.Fresh, l.FirstStates }).Where(t => t.IsBusy))
                {
                    wait = Sooner(wait, HoldBackAfter - _time.GetElapsedTime(track.SentAt));
                }
            }

            flushed = TakeFlushed();
        }

        flushed.ForEach(d => d.TrySetResult());
        foreach (var (lane, track) in due)
        {
            track.Sending = SendAsync(lane, track, ct);
        }

        if (due.Count > 0)
        {
            return;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var woken = _wake.Reader.WaitToReadAsync(timeout.Token).AsTask();
        await Task.WhenAny(Task.Delay(wait, _time, timeout.Token), woken).ConfigureAwait(false);
        await timeout.CancelAsync().ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        _wake.Reader.TryRead(out _);

    }

    // What is already over is not waited for again: only the end of a batch can change it.
    private static TimeSpan Sooner(TimeSpan wait, TimeSpan left) =>
        left > TimeSpan.Zero && (wait == Timeout.InfiniteTimeSpan || left < wait) ? left : wait;

    /// <summary>
    /// Takes the next first states: at most 500 of the connection are under way, so that the node does other work between them and a
    /// newer report of one of these devices waits for little. In a cluster several partitions share them, and one that is held back
    /// does not count. Called with the lock held.
    /// </summary>
    /// <returns>After which time to look again, zero when only the end of a batch matters.</returns>
    private TimeSpan TakeFirstStates(List<(Lane Lane, Track Track)> due)
    {
        var room = BatchSize;
        var wait = Timeout.InfiniteTimeSpan;
        var waiting = new List<Lane>();
        for (var i = 0; i < _lanes.Length; i++)
        {
            var lane = _lanes[(_nextLane + i) % _lanes.Length];
            if (!lane.FirstStates.IsBusy)
            {
                if (lane.FirstStates.Queue.Count > 0)
                {
                    waiting.Add(lane);
                }
            }
            else if (_lanes.Length > 1 && !IsHeldBack(lane.FirstStates))
            {
                room -= lane.FirstStates.InFlight.Count;
                wait = Sooner(wait, HoldBackAfter - _time.GetElapsedTime(lane.FirstStates.SentAt));
            }
        }

        if (waiting.Count == 0)
        {
            return TimeSpan.Zero;
        }

        var all = _flushFirstStates || waiting.Sum(l => l.FirstStates.Queue.Count) >= BatchSize;
        var share = Math.Max(MinFirstStates, BatchSize / waiting.Count);
        foreach (var lane in waiting)
        {
            if (room <= 0)
            {
                break;
            }

            var left = FlushInterval - _time.GetElapsedTime(lane.FirstStates.Queue.First!.Value.EnqueuedAt);
            if (!all && left > TimeSpan.Zero)
            {
                wait = Sooner(wait, left);
                continue;
            }

            TakeBatch(lane.FirstStates, Math.Min(room, share));
            room -= lane.FirstStates.InFlight.Count;
            due.Add((lane, lane.FirstStates));
            _nextLane = (Array.IndexOf(_lanes, lane) + 1) % _lanes.Length;
        }

        return wait;
    }

    /// <summary>Moves the next items of a queue into its batch (with the lock held).</summary>
    private void TakeBatch(Track track, int count)
    {
        var taken = new List<Entry>(Math.Min(count, track.Queue.Count));
        while (taken.Count < count && track.Queue.First is { } node)
        {
            track.Queue.RemoveFirst();
            var entry = node.Value;
            entry.Node = null;
            if (entry.CoalesceKey is { } key && _coalescible.TryGetValue(key, out var indexed) && ReferenceEquals(indexed, entry))
            {
                _coalescible.Remove(key);
            }

            taken.Add(entry);
        }

        _queued -= taken.Count;
        _sending += taken.Count;
        track.InFlight = taken;
        track.SentAt = _time.GetTimestamp();
    }

    /// <summary>The flushes that need not wait any longer (with the lock held).</summary>
    private List<TaskCompletionSource> TakeFlushed()
    {
        List<TaskCompletionSource> done = [];
        for (var i = _waiters.Count - 1; i >= 0; i--)
        {
            if (IsFlushed(_waiters[i]))
            {
                done.Add(_waiters[i].Done);
                _waiters.RemoveAt(i);
            }
        }

        return done;
    }

    private async Task SendAsync(Lane lane, Track track, CancellationToken ct)
    {
        List<Observation> batch = [.. track.InFlight.Select(e => e.IsFirstState ? e.Observation with { FirstState = true } : e.Observation)];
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

        List<TaskCompletionSource> flushed;
        var (count, took) = (0L, TimeSpan.Zero);
        lock (_lock)
        {
            flushed = Taken(lane, track);
            if (ReferenceEquals(track, lane.FirstStates) && _firstStates == 0)
            {
                (count, took) = (_firstStatesSent, _time.GetElapsedTime(_firstStatesSince));
            }

            flushed.AddRange(TakeFlushed());
        }

        if (took > LongFirstStates)
        {
            IntegrationLog.FirstStatesTaken(_logger, _connection.Value, count, (long)took.TotalSeconds);
        }

        flushed.ForEach(d => d.TrySetResult());
        _wake.Writer.TryWrite(true);
    }

    /// <summary>
    /// A batch is ingested: what waited for the first states of its device goes on. Called with the lock held; not after the sink was
    /// disposed, which waits for the flusher.
    /// </summary>
    /// <returns>Who waits for one of the reports.</returns>
    private List<TaskCompletionSource> Taken(Lane lane, Track track)
    {
        List<TaskCompletionSource> done = [];
        foreach (var entry in track.InFlight)
        {
            entry.Done = true;
            if (entry.Gone is { } gone)
            {
                done.Add(gone);
            }

            var pending = _pending[entry.Target];
            if (entry.IsFirstState)
            {
                FirstStatesGone(1);
                _firstStatesSent++;
                pending.FirstStates.Remove(entry);
                if (pending.Behind.Count > 0 && pending.FirstStates.Count == 0)
                {
                    pending.Behind.ForEach(e => lane.Fresh.Queue.AddLast(e));
                    pending.Behind.Clear();
                }
            }
            else
            {
                _fresh--;
                pending.Fresh--;
            }

            if (pending.Fresh == 0 && pending.FirstStates.Count == 0)
            {
                _pending.Remove(entry.Target);
            }
        }

        _sending -= track.InFlight.Count;
        track.InFlight = [];
        lane.Settle();
        return done;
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

    /// <summary>What waits for a flush: everything up to <see cref="Place"/>, always that of the partitions <see cref="Always"/>, and all first states if <see cref="FirstStates"/>.</summary>
    private readonly record struct Waiter(long Place, ulong Always, bool FirstStates, TaskCompletionSource Done);

    /// <summary>Reports in the order they go: at most one batch of them is under way.</summary>
    private sealed class Track
    {
        public LinkedList<Entry> Queue { get; } = new();

        public List<Entry> InFlight { get; set; } = [];

        public long SentAt { get; set; }

        /// <summary>Gets or sets the send of the batch under way (used by the flusher alone).</summary>
        public Task Sending { get; set; } = Task.CompletedTask;

        public bool IsBusy => InFlight.Count > 0;
    }

    /// <summary>The reports of a partition (of all on a single node): the first states apart. The order of a device is kept between the two (<see cref="Pending"/>).</summary>
    private sealed class Lane(int partition)
    {
        public ulong Bit { get; } = 1UL << partition;

        public Track Fresh { get; } = new();

        public Track FirstStates { get; } = new();

        /// <summary>Gets what is not a first state, by place.</summary>
        public Queue<Entry> Order { get; } = new();

        public long OldestPlace => Order.TryPeek(out var oldest) ? oldest.Place : long.MaxValue;

        public void Settle()
        {
            while (Order.TryPeek(out var oldest) && oldest.Done)
            {
                Order.Dequeue();
            }
        }

        public void Clear()
        {
            Fresh.Queue.Clear();
            FirstStates.Queue.Clear();
            Order.Clear();
            Fresh.InFlight = FirstStates.InFlight = [];
        }
    }

    /// <summary>The reports of a device or server on their way: first its first states, then the others.</summary>
    private sealed class Pending
    {
        /// <summary>Gets the first states, waiting or being sent, in order. Only being sent while <see cref="Fresh"/> is above 0.</summary>
        public List<Entry> FirstStates { get; } = [];

        /// <summary>Gets the others that wait until the first states of the device are taken; they count in <see cref="Fresh"/>.</summary>
        public List<Entry> Behind { get; } = [];

        /// <summary>Gets or sets how many others there are.</summary>
        public int Fresh { get; set; }
    }

    private sealed class Entry(Observation observation, Guid target, long enqueuedAt, (Guid, string)? coalesceKey)
    {
        public Observation Observation { get; set; } = observation;

        public Guid Target { get; } = target;

        public long EnqueuedAt { get; } = enqueuedAt;

        public (Guid, string)? CoalesceKey { get; } = coalesceKey;

        public bool IsFirstState { get; set; }

        /// <summary>Gets or sets where a first state waits; <see langword="null"/> once it is being sent.</summary>
        public LinkedListNode<Entry>? Node { get; set; }

        /// <summary>Gets or sets the place among the reports that are no first states.</summary>
        public long Place { get; set; }

        public bool Done { get; set; }

        /// <summary>Gets or sets what completes when the report is ingested (created by who waits for it).</summary>
        public TaskCompletionSource? Gone { get; set; }
    }
}
