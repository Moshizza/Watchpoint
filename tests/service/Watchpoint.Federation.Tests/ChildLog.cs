using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Paging;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.State.Contracts;

namespace Watchpoint.Federation.Tests;

/// <summary>The two logs of a child in memory.</summary>
internal sealed class ChildLog(TimeProvider time) : ILogConsumerFactory, IEventLogReader
{
    private readonly Lock _gate = new();
    private readonly Dictionary<LogStream, List<LogRecord>> _records = new() { [LogStream.Log] = [], [LogStream.Sys] = [] };
    private readonly Dictionary<LogStream, long> _last = new() { [LogStream.Log] = 0, [LogStream.Sys] = 0 };
    private int _generation = 1;

    public long Add(LogRecord record, LogStream stream = LogStream.Log)
    {
        lock (_gate)
        {
            _records[stream].Add(record with { Sequence = ++_last[stream] });
            return _last[stream];
        }
    }

    /// <summary>The retention removes what is before a place.</summary>
    public void DropBefore(long sequence)
    {
        lock (_gate)
        {
            _records[LogStream.Log].RemoveAll(r => r.Sequence < sequence);
        }
    }

    /// <summary>Another log takes its place, which begins again.</summary>
    public void Replace()
    {
        lock (_gate)
        {
            _records[LogStream.Log].Clear();
            _last[LogStream.Log] = 0;
            _generation++;
        }
    }

    public ILogConsumer CreateDurable(string name, LogStream stream, IReadOnlyList<string> kindFilter, LogConsumerOptions options) => throw new NotSupportedException();

    public async IAsyncEnumerable<LogFollowerBatch> FollowAsync(
        LogStream stream, IReadOnlyList<string> kindFilter, long? fromSequence, int maxBatch, TimeSpan pollInterval, [EnumeratorCancellation] CancellationToken ct)
    {
        var (next, seen) = (fromSequence!.Value, _generation);
        yield return new LogFollowerBatch([], next - 1) { Generation = seen };
        while (true)
        {
            // Not on the thread that moves the clock: a test can hold what is made of the next batch.
            await Task.Yield();

            LogRecord[] found;
            long end;
            int generation;
            lock (_gate)
            {
                (end, generation) = (_last[stream], _generation);
                next = generation == seen ? next : 1;
                found = [.. _records[stream].Where(r => r.Sequence >= next).Take(maxBatch)];
            }

            if (found.Length == maxBatch)
            {
                end = found[^1].Sequence;
            }

            if (next <= end || generation != seen)
            {
                seen = generation;
                next = end + 1;
                yield return new LogFollowerBatch([.. found.Where(r => kindFilter.Any(k => k.EndsWith(".*", StringComparison.Ordinal) ? r.Envelope.Kind.StartsWith(k[..^1], StringComparison.Ordinal) : k == r.Envelope.Kind))], end) { Generation = generation };
            }

            await Task.Delay(pollInterval, time, ct);
        }
    }

    public ValueTask<LogStreamEnd?> GetEndAsync(LogStream stream, CancellationToken ct)
    {
        lock (_gate)
        {
            return new(new LogStreamEnd(_generation, _last[stream]));
        }
    }

    public ValueTask<long?> FindSequenceAsync(LogStream stream, int? partition, DateTimeOffset from, CancellationToken ct)
    {
        lock (_gate)
        {
            return new(_records[stream].FirstOrDefault()?.Sequence);
        }
    }

    public IAsyncEnumerable<LogRecord> ReadPartitionAsync(int partition, long fromSequence, CancellationToken ct) => throw new NotSupportedException();

    public IAsyncEnumerable<LogRecord> ReadPartitionsAsync(IReadOnlySet<int> partitions, long fromSequence, CancellationToken ct) => throw new NotSupportedException();

    public IAsyncEnumerable<LogRecord> ReadGlobalAsync(LogStream stream, long fromSequence, CancellationToken ct) => throw new NotSupportedException();

    public ValueTask<long> GetLastSequenceAsync(CancellationToken ct) => throw new NotSupportedException();

    public ValueTask<long> GetFirstAvailableSequenceAsync(CancellationToken ct) => throw new NotSupportedException();
}

/// <summary>The live state of a child.</summary>
internal sealed class ChildStates : IStateReader, IStateChangeFeed, IDisposable
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, DeviceState> _states = [];
    private Listener? _listener;

    public void Dispose() => _listener?.Dispose();

    public long CurrentSequence => 0;

    public long LastSequence => 0;

    public void Set(DeviceState state)
    {
        lock (_gate)
        {
            _states[state.EntityId] = state;
            _listener?.Written.TryWrite(new StateChange(state.EntityId, 1, [], false, null, state.UpdatedAt));
        }
    }

    /// <summary>More changes than a listener can keep.</summary>
    public void Overflow(DeviceState last)
    {
        lock (_gate)
        {
            _listener!.Overflowed = true;
        }

        Set(last);
    }

    public Result<DeviceState> Get(Guid entityId)
    {
        lock (_gate)
        {
            return _states.TryGetValue(entityId, out var state) ? state : Error.NotFound("state.entity.not_found");
        }
    }

    public IReadOnlyList<DeviceState> GetMany(IReadOnlyCollection<Guid> entityIds) => throw new NotSupportedException();

    public Result<Page<DeviceState>> Query(StateQuery query, PageRequest page) => throw new NotSupportedException();

    public IStateChangeListener Subscribe(string name, int capacity)
    {
        lock (_gate)
        {
            return _listener = new Listener();
        }
    }

    public IReadOnlyList<StateChange>? GetChangesSince(long sequence, int max) => null;

    private sealed class Listener : IStateChangeListener
    {
        private readonly Channel<StateChange> _changes = Channel.CreateUnbounded<StateChange>();

        public ChannelWriter<StateChange> Written => _changes.Writer;

        public ChannelReader<StateChange> Changes => _changes.Reader;

        public bool Overflowed
        {
            get => Interlocked.Exchange(ref field, false);
            set;
        }

        public void Dispose() => _changes.Writer.TryComplete();
    }
}
