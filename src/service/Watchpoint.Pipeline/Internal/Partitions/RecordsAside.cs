using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Ids;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal.Ingest;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Pipeline.Internal.Partitions;

/// <summary>
/// Puts the records of targets this node does not know beside their partition until the registry was compared with the database (spec PIP §7.6):
/// another node may have created the device. After a comparison they go on to the subscribers, in their order: of a device that is known now,
/// and of one that does not exist, which the subscribers leave out as always. The partition never waits. Alone, a node puts nothing aside.
/// </summary>
internal sealed class RecordsAside : IRecordsAside, IAsyncDisposable
{
    /// <summary>How many records may wait on a node.</summary>
    public const int Capacity = 10_000;

    /// <summary>The pause after a comparison that failed, and before asking again for a partition that is moving.</summary>
    public static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);

    private readonly IIngestDirectory? _directory;
    private readonly IRegistryCatchUp? _catchUp;
    private readonly ILogRecordTypeRegistry _types;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _gate = new();
    private readonly LinkedList<Entry>[] _entries = [.. Enumerable.Range(0, Partitioning.PartitionCount).Select(_ => new LinkedList<Entry>())];
    private readonly Dictionary<Guid, int> _targets = [];

    // The values in the order they came, and the newest of each property: what gives way first when too many wait.
    private readonly LinkedList<Entry> _values = [];
    private readonly Dictionary<(Guid Target, string Path), Entry> _newest = [];
    private readonly LinkedList<Entry> _facts = [];
    private Func<int, Task<bool>>? _deliver;
    private IEventLogIdentity? _identity;
    private Task _loop = Task.CompletedTask;
    private long _ticket;
    private long _compared;
    private int _count;
    private long _dropped;
    private bool _full;

    public RecordsAside(IIngestDirectory? directory, IRegistryCatchUp? catchUp, ILogRecordTypeRegistry types, TimeProvider time, ILogger<RecordsAside> logger)
    {
        _directory = directory;
        _catchUp = catchUp;
        _types = types;
        _time = time;
        _logger = logger;
    }

    /// <inheritdoc />
    public int Count => Volatile.Read(ref _count);

    /// <inheritdoc />
    public long Dropped => Volatile.Read(ref _dropped);

    /// <inheritdoc />
    public DateTimeOffset? WaitingSince
    {
        get
        {
            lock (_gate)
            {
                return _count == 0 ? null : _entries.Where(p => p.Count > 0).Min(p => p.First!.Value.Since);
            }
        }
    }

    /// <inheritdoc />
    public bool IsFull
    {
        get
        {
            lock (_gate)
            {
                return _full;
            }
        }
    }

    /// <summary>Sets what hands the records of a partition out where it runs (<see cref="Take"/>); <see langword="false"/> while it moves.</summary>
    /// <param name="deliver">The delivery.</param>
    /// <param name="identity">Which log it is: what waited while it was replaced must not raise a position past the new one.</param>
    public void DeliverWith(Func<int, Task<bool>> deliver, IEventLogIdentity? identity)
    {
        _deliver = deliver;
        _identity = identity;
    }

    /// <inheritdoc />
    public bool Any(int partition)
    {
        if (Count == 0)
        {
            return false;
        }

        lock (_gate)
        {
            return _entries[partition].Count > 0;
        }
    }

    /// <summary>Compares the registry before a partition is recovered or read again: what the log holds of it is of devices that existed then.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task; without the database it ends after a short time.</returns>
    public async Task CompareAsync(CancellationToken ct)
    {
        if (_catchUp is not { HasOtherNodes: true })
        {
            return;
        }

        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5), _time);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try
        {
            await _catchUp.CatchUpAsync(both.Token).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The partition is needed also without the database.
        catch (Exception ex) when (!ct.IsCancellationRequested)
#pragma warning restore CA1031
        {
            PipelineLog.RegistryNotCompared(_logger, ex);
        }
    }

    /// <summary>
    /// The records the subscribers can have now, in order; the others are put aside. Called where the partition runs, before the subscribers.
    /// </summary>
    /// <param name="partition">The partition.</param>
    /// <param name="records">The records.</param>
    /// <returns>The same list when nothing is unknown.</returns>
    public List<LogRecord> Known(int partition, List<LogRecord> records)
    {
        if (_catchUp is not { HasOtherNodes: true } || _directory is null || records.TrueForAll(IsReady))
        {
            return records;
        }

        var known = new List<LogRecord>(records.Count);
        foreach (var record in records)
        {
            if (IsReady(record))
            {
                known.Add(record);
            }
            else
            {
                Put(partition, record);
            }
        }

        return known;
    }

    /// <summary>
    /// Takes the records of a partition that can go on: of a target that is known now, or that a comparison since did not find. Called where the
    /// partition runs.
    /// </summary>
    /// <param name="partition">The partition.</param>
    /// <returns>The records, in order: those for a subscriber with a recovery position, and those for one without.</returns>
    public (List<LogRecord> WithPosition, List<LogRecord> Without) Take(int partition)
    {
        lock (_gate)
        {
            var taken = new List<LogRecord>();
            var waited = new List<LogRecord>();
            for (var node = _entries[partition].First; node is not null;)
            {
                var next = node.Next;
                if (node.Value.Ticket <= _compared || IsKnown(node.Value.Target))
                {
                    var record = InThisLog(node.Value);
                    taken.Add(record);
                    if (!node.Value.FromLog)
                    {
                        waited.Add(record);
                    }

                    Remove(node.Value);
                }

                node = next;
            }

            if (_count == 0 && _full)
            {
                _full = false;
                PipelineLog.AsideEmptied(_logger, _dropped);
            }

            return (waited, taken);
        }
    }

    /// <inheritdoc />
    public void Loaded(int partition)
    {
        lock (_gate)
        {
            foreach (var entry in _entries[partition])
            {
                entry.FromLog = true;
            }
        }
    }

    /// <summary>
    /// The records of a partition read from the log a second time (a recovery, or a followed partition that was behind), without those that still
    /// wait here: they are handed out once, by <see cref="Take"/>. What follows them of the same target goes behind them.
    /// </summary>
    /// <param name="partition">The partition; its worker does not run.</param>
    /// <param name="records">The records.</param>
    /// <returns>The same list when nothing waits.</returns>
    public IReadOnlyList<LogRecord> Again(int partition, IReadOnlyList<LogRecord> records)
    {
        if (!Any(partition))
        {
            return records;
        }

        var waiting = new HashSet<Guid>();
        var last = new Dictionary<Guid, long>();
        lock (_gate)
        {
            foreach (var entry in _entries[partition].Where(e => !e.FromLog))
            {
                waiting.Add(entry.Record.Envelope.Id);
                last[entry.Target] = InThisLog(entry).Sequence;
            }
        }

        var rest = new List<LogRecord>(records.Count);
        foreach (var record in records)
        {
            if (waiting.Contains(record.Envelope.Id))
            {
                continue;
            }

            if (TargetOf(record) is { } target && last.TryGetValue(target, out var before) && record.Sequence > before)
            {
                Put(partition, record);
            }
            else
            {
                rest.Add(record);
            }
        }

        return rest;
    }

    public async ValueTask DisposeAsync()
    {
        if (!_stop.IsCancellationRequested)
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            await _loop.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>A number of a log that was replaced since says nothing in the new one: it counts as before what is new there (spec PIP §5.6).</summary>
    private LogRecord InThisLog(Entry entry) =>
        _identity is null || _identity.Generation(LogStream.Log) == entry.Generation
            ? entry.Record
            : entry.Record with { Sequence = Math.Min(entry.Record.Sequence, _identity.ResumeFrom(LogStream.Log) - 1) };

    private static Guid? TargetOf(LogRecord record) => record.Envelope.Dev?.Value ?? record.Envelope.Srv?.Value;

    private bool IsKnown(Guid target) => _directory!.FindDevice(DeviceId.From(target)) is not null || _directory.FindServer(ServerId.From(target)) is not null;

    private bool IsReady(LogRecord record)
    {
        if (TargetOf(record) is not { } target)
        {
            return true;
        }

        if (!IsKnown(target))
        {
            return false;
        }

        // Known by now, but earlier records of it still wait: it goes behind them.
        if (Count == 0)
        {
            return true;
        }

        lock (_gate)
        {
            return !_targets.ContainsKey(target);
        }
    }

    private void Put(int partition, LogRecord record)
    {
        var target = TargetOf(record)!.Value;
        var path = record.Envelope.Kind switch
        {
            RecordKinds.Property => record.BodyAs<PropertyRecordBody>(_types).Path,
            RecordKinds.Health => string.Empty,
            _ => null,
        };
        lock (_gate)
        {
            if (_count >= Capacity)
            {
                GiveWay(target, path);
            }

            var entry = new Entry(partition, target, path, record, ++_ticket, _identity?.Generation(LogStream.Log) ?? 0, _time.GetUtcNow());
            entry.InPartition = _entries[partition].AddLast(entry);
            entry.InKind = (path is null ? _facts : _values).AddLast(entry);
            if (path is not null)
            {
                _newest[(target, path)] = entry;
            }

            _targets[target] = _targets.GetValueOrDefault(target) + 1;
            _count++;
            if (_loop.IsCompleted && !_stop.IsCancellationRequested)
            {
                _loop = Task.Run(() => RunAsync(_stop.Token), CancellationToken.None);
            }
        }
    }

    /// <summary>Too many wait: the value the new one replaces, else the oldest value, and an event only when there is no value left.</summary>
    private void GiveWay(Guid target, string? path)
    {
        var entry = path is not null && _newest.TryGetValue((target, path), out var replaced) ? replaced : _values.First?.Value ?? _facts.First!.Value;
        Remove(entry);
        Interlocked.Increment(ref _dropped);
        if (!_full)
        {
            _full = true;
            PipelineLog.AsideFull(_logger, Capacity);
        }
    }

    private void Remove(Entry entry)
    {
        _entries[entry.Partition].Remove(entry.InPartition!);
        entry.InKind!.List!.Remove(entry.InKind);
        if (entry.Path is { } path && _newest.TryGetValue((entry.Target, path), out var newest) && ReferenceEquals(newest, entry))
        {
            _newest.Remove((entry.Target, path));
        }

        if (--_targets[entry.Target] == 0)
        {
            _targets.Remove(entry.Target);
        }

        _count--;
    }

    /// <summary>Compares the registry and hands out what waits, until nothing waits.</summary>
    private async Task RunAsync(CancellationToken ct)
    {
        while (true)
        {
            long ticket;
            lock (_gate)
            {
                if (_count == 0)
                {
                    // Under the gate: a record put aside from here on starts the next loop.
                    _loop = Task.CompletedTask;
                    return;
                }

                ticket = _ticket;
            }

            var delivered = false;
            try
            {
                await _catchUp!.CatchUpAsync(ct).ConfigureAwait(false);
                lock (_gate)
                {
                    _compared = ticket;
                }

                delivered = await DeliverAsync().ConfigureAwait(false);
            }
#pragma warning disable CA1031 // The registry says what is wrong (event 1507); the records wait.
            catch (Exception) when (!ct.IsCancellationRequested)
#pragma warning restore CA1031
            {
            }

            if (!delivered)
            {
                await Task.Delay(RetryDelay, _time, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<bool> DeliverAsync()
    {
        var all = true;
        for (var p = 0; p < _entries.Length; p++)
        {
            if (Any(p))
            {
                all &= _deliver is not null && await _deliver(p).ConfigureAwait(false);
            }
        }

        return all;
    }

    private sealed class Entry(int partition, Guid target, string? path, LogRecord record, long ticket, int generation, DateTimeOffset since)
    {
        public int Partition { get; } = partition;

        public Guid Target { get; } = target;

        /// <summary>The property, empty for the health, <see langword="null"/> for what happened (an event, a command, an alarm).</summary>
        public string? Path { get; } = path;

        public LogRecord Record { get; } = record;

        public long Ticket { get; } = ticket;

        public DateTimeOffset Since { get; } = since;

        /// <summary>The generation of the log its number belongs to.</summary>
        public int Generation { get; } = generation;

        /// <summary>The log gave it again to the subscribers with a recovery position (<see cref="Loaded"/>).</summary>
        public bool FromLog { get; set; }

        public LinkedListNode<Entry>? InPartition { get; set; }

        public LinkedListNode<Entry>? InKind { get; set; }
    }
}
