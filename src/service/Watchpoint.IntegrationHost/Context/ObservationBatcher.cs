using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.IntegrationHost.Remote;
using Watchpoint.Integrations.HostProtocol;

namespace Watchpoint.IntegrationHost.Context;

/// <summary>
/// The host's observation buffer (IHO §5.3, ADR-003 eager batching): a batch leaves as soon as the previous one is
/// acknowledged, with whatever has accumulated (at most <see cref="MaxBatchItems"/>); no time window. A flush completes once
/// the node has acknowledged everything reported before it. Beyond <c>maxBuffered</c> items the oldest are dropped (counted).
/// <para>
/// Remote hosts (<see cref="ObservationDurability"/>, IHO §10): every observation is written to the durable buffer before it is
/// sent and deleted when acknowledged; batches are read back from it. While the link is down (<see cref="SetOnline"/>) reports
/// keep being written there and a flush completes once they are durable. Buffered observations of an earlier session are sent
/// with the connection's current instance; those of connections without one wait.
/// </para>
/// </summary>
internal sealed class ObservationBatcher(Action<HostToNode> send, int maxBatchItems, int maxBuffered, ObservationDurability? durable = null, TimeProvider? time = null, int maxPerSecond = ObservationBatcher.ReplayRate) : IDisposable
{
    private readonly Lock _lock = new();
    private readonly Queue<(long Ordinal, Observation Item)> _queue = new();
    private readonly List<(long Target, TaskCompletionSource Done)> _waiters = [];
    private readonly Dictionary<string, (int Accepted, int Rejected, int Unknown)> _counts = new(StringComparer.Ordinal);
    private long _enqueued;
    private ulong _nextBatch = 1;
    private ulong? _inFlight;
    private HostToNode? _inFlightMessage;
    private bool _closed;

    // Durable mode.
    private readonly List<(string Connection, Observation Item)> _unsaved = [];
    private long _persisted;
    private readonly long _seqBase = durable is null ? 0 : durable.Buffer.NextSeq - 1;
    private IReadOnlyList<long> _inFlightSeqs = [];
    private bool _online = durable is null;
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private long _windowStart;
    private int _windowCount;
    private ITimer? _resume;

    /// <summary>The most observations a remote host sends from its durable buffer per second (IHO §10: replay up to 20,000/s).</summary>
    public const int ReplayRate = 20_000;

    /// <summary>Gets whether observations are written to a durable buffer (remote hosts).</summary>
    public bool IsDurable => durable is not null;

    public int MaxBatchItems { get; set; } = maxBatchItems;

    /// <summary>Gets the items dropped because the buffer was full.</summary>
    public long Dropped { get; private set; }

    /// <summary>Gets the batches sent.</summary>
    public ulong BatchesSent => _nextBatch - 1;

    public int Buffered
    {
        get
        {
            lock (_lock)
            {
                return durable is null ? _queue.Count : (int)Math.Min(int.MaxValue, durable.Buffer.Count + _unsaved.Count);
            }
        }
    }

    public void Enqueue(Observation item)
    {
        ArgumentNullException.ThrowIfNull(item);
        HostToNode? batch;
        lock (_lock)
        {
            if (_closed)
            {
                return;
            }

            if (durable is not null)
            {
                if (durable.ConnectionOf(item.InstanceId) is not { } connection)
                {
                    return;
                }

                _unsaved.Add((connection, item));
                ++_enqueued;
                if (_unsaved.Count >= MaxBatchItems)
                {
                    Persist();
                }

                batch = NextBatch();
            }
            else
            {
                Buffer(item);
                batch = NextBatch();
            }
        }

        Send(batch);
    }

    private void Buffer(Observation item)
    {
        if (_queue.Count >= maxBuffered)
        {
            _queue.Dequeue();
            Dropped++;
        }

        _queue.Enqueue((++_enqueued, item));
    }

    /// <summary>Durable mode: writes what was reported since the last write to the buffer (one transaction).</summary>
    public void Persist()
    {
        List<TaskCompletionSource> done = [];
        lock (_lock)
        {
            if (durable is null || _unsaved.Count == 0)
            {
                return;
            }

            durable.Buffer.Append(_unsaved, offline: !_online);
            _persisted += _unsaved.Count;
            _unsaved.Clear();
            if (!_online)
            {
                CompleteWaiters(done);
            }
        }

        done.ForEach(d => d.TrySetResult());
    }

    /// <summary>
    /// Durable mode: the link to the node is up (a session is open) or down. Down: what was reported is made durable, flushes
    /// complete on durability, the batch in flight stays in the buffer. Up: sending starts again from the buffer.
    /// </summary>
    public void SetOnline(bool online)
    {
        HostToNode? batch = null;
        List<TaskCompletionSource> done = [];
        lock (_lock)
        {
            if (durable is null || _online == online)
            {
                return;
            }

            _online = online;
            if (!online)
            {
                Persist();

                // Unacknowledged when the loss is noticed: late, whatever the link looked like when it was reported.
                durable.Buffer.MarkOffline();
                foreach (var item in _inFlightMessage?.Observations.Items ?? [])
                {
                    item.Replayed = true;
                }

                CompleteWaiters(done);
            }
            else
            {
                batch = NextBatch();
            }
        }

        done.ForEach(d => d.TrySetResult());
        Send(batch);
    }

    /// <summary>Completes once everything enqueued so far is acknowledged; returns what the node's sink did with the instance's items since its last flush.</summary>
    public async ValueTask<SinkFlushResult> FlushAsync(string instance, CancellationToken ct)
    {
        await WaitAcknowledgedAsync(ct).ConfigureAwait(false);
        lock (_lock)
        {
            var (accepted, rejected, unknown) = _counts.Remove(instance, out var counts) ? counts : default;
            return new SinkFlushResult(accepted, rejected, unknown);
        }
    }

    /// <summary>Completes when every observation enqueued before the call is acknowledged by the node or was dropped.</summary>
    /// <param name="ct">Stops waiting.</param>
    public Task WaitAcknowledgedAsync(CancellationToken ct)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (durable is not null)
            {
                Persist();
                if (!_online || Settled(_enqueued))
                {
                    return Task.CompletedTask;
                }
            }
            else if (_inFlight is null && _queue.Count == 0)
            {
                return Task.CompletedTask;
            }

            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((_enqueued, done));
            return done.Task.WaitAsync(ct);
        }
    }

    public void OnAck(ObservationAck ack)
    {
        HostToNode? batch;
        List<TaskCompletionSource> done = [];
        lock (_lock)
        {
            if (_inFlight is not { } inFlight || ack.Batch < inFlight)
            {
                return;
            }

            _inFlight = null;
            _inFlightMessage = null;
            if (durable is not null)
            {
                durable.Buffer.Delete(_inFlightSeqs);
                _inFlightSeqs = [];
            }

            foreach (var count in ack.Counts)
            {
                var (a, r, u) = _counts.GetValueOrDefault(count.InstanceId);
                _counts[count.InstanceId] = (a + count.Accepted, r + count.Rejected, u + count.UnknownDevices);
            }

            CompleteWaiters(done);
            batch = NextBatch();
        }

        done.ForEach(d => d.TrySetResult());
        Send(batch);
    }

    /// <summary>The session was resumed on a new link (IHO §5.4): the batch in flight is sent again (the node ignores one it has).</summary>
    public void Resend()
    {
        HostToNode? batch;
        lock (_lock)
        {
            batch = _inFlightMessage is { } inFlight ? new HostToNode { Observations = inFlight.Observations } : null;
        }

        Send(batch);
    }

    /// <summary>
    /// The node started a new session: what was buffered for the old one is dropped (durable mode: kept, and sent with the
    /// connections' new instances), pending flushes fail.
    /// </summary>
    public void Reset()
    {
        List<TaskCompletionSource> waiters;
        lock (_lock)
        {
            _queue.Clear();
            _inFlightSeqs = [];
            _counts.Clear();
            _inFlight = null;
            _inFlightMessage = null;
            waiters = [.. _waiters.Select(w => w.Done)];
            _waiters.Clear();
        }

        waiters.ForEach(w => w.TrySetException(new OperationCanceledException("The node started a new session.")));
    }

    /// <summary>The link is gone: pending flushes fail, nothing more is sent.</summary>
    public void Close()
    {
        List<TaskCompletionSource> waiters;
        lock (_lock)
        {
            if (durable is not null && _unsaved.Count > 0)
            {
                durable.Buffer.Append(_unsaved, offline: true);
                _unsaved.Clear();
            }

            _closed = true;
            waiters = [.. _waiters.Select(w => w.Done)];
            _waiters.Clear();
        }

        waiters.ForEach(w => w.TrySetException(new OperationCanceledException("The link to the node is closed.")));
    }

    /// <summary>Completes the waiters whose observations are all acknowledged, dropped, or (link down) durable.</summary>
    private void CompleteWaiters(List<TaskCompletionSource> done)
    {
        for (var i = _waiters.Count - 1; i >= 0; i--)
        {
            if (Settled(_waiters[i].Target))
            {
                done.Add(_waiters[i].Done);
                _waiters.RemoveAt(i);
            }
        }
    }

    private bool Settled(long ordinal)
    {
        if (durable is null)
        {
            // Everything before the first item still buffered is acknowledged or was dropped (never to be acknowledged).
            return ordinal < (_queue.Count == 0 ? long.MaxValue : _queue.Peek().Ordinal);
        }

        if (ordinal > _persisted)
        {
            return false;
        }

        if (!_online)
        {
            return true;
        }

        // Acknowledged (deleted) or dropped by the buffer's limits: nothing at or before it is left for connections served now.
        var first = durable.Buffer.Read(0, 1, durable.ServedConnections());
        return first.Count == 0 || first[0].Seq > _seqBase + ordinal;
    }

    private HostToNode? NextBatch()
    {
        if (durable is not null)
        {
            return NextDurableBatch();
        }

        if (_inFlight is not null || _queue.Count == 0)
        {
            return null;
        }

        var batch = new ObservationBatch { Batch = _nextBatch++ };
        while (batch.Items.Count < MaxBatchItems && _queue.TryDequeue(out var next))
        {
            batch.Items.Add(next.Item);
        }

        _inFlight = batch.Batch;
        return _inFlightMessage = new HostToNode { Observations = batch };
    }

    private HostToNode? NextDurableBatch()
    {
        if (_inFlight is not null || !_online || _closed)
        {
            return null;
        }

        // At most maxPerSecond per second: beyond, the next batch leaves when the second is over.
        var elapsed = _time.GetElapsedTime(_windowStart);
        if (_windowStart == 0 || elapsed >= TimeSpan.FromSeconds(1))
        {
            (_windowStart, _windowCount, elapsed) = (_time.GetTimestamp(), 0, TimeSpan.Zero);
        }

        var budget = maxPerSecond - _windowCount;
        if (budget <= 0)
        {
            _resume ??= _time.CreateTimer(_ => Resume(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _resume.Change(TimeSpan.FromSeconds(1) - elapsed, Timeout.InfiniteTimeSpan);
            return null;
        }

        // Write before send.
        Persist();
        var rows = durable!.Buffer.Read(0, Math.Min(MaxBatchItems, budget), durable.ServedConnections());
        if (rows.Count == 0)
        {
            return null;
        }

        _windowCount += rows.Count;

        var batch = new ObservationBatch { Batch = _nextBatch++ };
        foreach (var row in rows)
        {
            var item = row.Item;
            item.InstanceId = durable.InstanceOf(row.ConnectionId) ?? item.InstanceId;
            item.Replayed = row.Offline;
            batch.Items.Add(item);
        }

        _inFlight = batch.Batch;
        _inFlightSeqs = [.. rows.Select(r => r.Seq)];
        return _inFlightMessage = new HostToNode { Observations = batch };
    }

    private void Resume()
    {
        HostToNode? batch;
        lock (_lock)
        {
            batch = NextBatch();
        }

        Send(batch);
    }

    public void Dispose() => _resume?.Dispose();

    private void Send(HostToNode? batch)
    {
        if (batch is not null)
        {
            send(batch);
        }
    }
}

/// <summary>The durable buffer of a remote host and how its instances map to connections (IHO §10).</summary>
/// <param name="Buffer">The buffer.</param>
/// <param name="ConnectionOf">The connection of an instance of this session (<see langword="null"/>: unknown, the report is dropped).</param>
/// <param name="InstanceOf">The current instance of a connection, if it has one in this session.</param>
/// <param name="ServedConnections">The connections that have an instance now.</param>
internal sealed record ObservationDurability(ObservationBuffer Buffer, Func<string, string?> ConnectionOf, Func<string, string?> InstanceOf,
    Func<IReadOnlyCollection<string>> ServedConnections);
