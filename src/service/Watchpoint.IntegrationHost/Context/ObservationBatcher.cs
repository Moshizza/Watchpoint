using Google.Protobuf;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.IntegrationHost.Remote;
using Watchpoint.Integrations.HostProtocol;

namespace Watchpoint.IntegrationHost.Context;

/// <summary>
/// The host's observation buffer (IHO §5.3, ADR-003 eager batching): a batch leaves as soon as the previous one is
/// acknowledged, with whatever has accumulated (at most <see cref="MaxBatchItems"/>); no time window. A flush completes once
/// the node has acknowledged everything reported before it. What an isolated host has not sent waits in a <see cref="ReportQueue"/>:
/// only its limit in bytes drops something, and the next batch tells the node how many of which instance.
/// <para>
/// Remote hosts (<see cref="ObservationDurability"/>, IHO §10): every observation is written to the durable buffer before it is
/// sent and deleted when acknowledged; batches are read back from it. While the link is down (<see cref="SetOnline"/>) reports
/// keep being written there and a flush completes once they are durable. Buffered observations of an earlier session are sent
/// with the connection's current instance; those of connections without one wait.
/// </para>
/// <para>
/// Items the node holds because their device is not imported yet (<see cref="ObservationAck.Held"/>) do not delay the next
/// batch. Isolated hosts: a flush for their device waits until they are settled. Remote hosts: they stay in the durable buffer
/// until then, and are sent again when the connection gets another instance or the node starts a new session.
/// </para>
/// </summary>
internal sealed class ObservationBatcher(Action<HostToNode> send, int maxBatchItems, int maxBuffered, ObservationDurability? durable = null, TimeProvider? time = null, int maxPerSecond = ObservationBatcher.ReplayRate,
    Func<string, bool>? serves = null, long maxBytes = long.MaxValue) : IDisposable
{
    private readonly Lock _lock = new();
    private readonly ReportQueue _queue = new(maxBuffered, maxBytes);
    private readonly Dictionary<string, ulong> _lost = new(StringComparer.Ordinal);
    private readonly List<(long Target, TaskCompletionSource Done)> _waiters = [];
    private readonly Dictionary<string, (int Accepted, int Rejected, int Unknown)> _counts = new(StringComparer.Ordinal);
    private long _enqueued;
    private ulong _nextBatch = 1;
    private ulong? _inFlight;
    private HostToNode? _inFlightMessage;
    private bool _closed;

    // Held by the node, by batch and item index; the node's limits bound them (IRT §7.4).
    private readonly Dictionary<(ulong Batch, uint Item), HeldItem> _heldItems = [];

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

    /// <summary>Gets the items dropped because the queue was at its limit.</summary>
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
                    durable.Refused?.Invoke(item.InstanceId);
                    return;
                }

                // The same id on every resend: the event log drops a copy it already has (PIP §7).
                item.Id = ByteString.CopyFrom(Guid.CreateVersion7(_time.GetUtcNow()).ToByteArray(bigEndian: true));
                _unsaved.Add((connection, item));
                ++_enqueued;
                // Link down: nothing else writes it soon, and written later it would look as if it had been reported with the link up.
                if (!_online || _unsaved.Count >= MaxBatchItems)
                {
                    Persist();
                }

                batch = NextBatch();
            }
            else
            {
                _queue.Add(++_enqueued, item, Lose);
                batch = NextBatch();
            }
        }

        Send(batch);
    }

    /// <summary>An item was dropped: its instance's next flush counts it as rejected, and the next batch tells the node.</summary>
    private void Lose(string instance)
    {
        Dropped++;
        _lost[instance] = _lost.GetValueOrDefault(instance) + 1;
        var (accepted, rejected, unknown) = _counts.GetValueOrDefault(instance);
        _counts[instance] = (accepted, rejected + 1, unknown);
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

    /// <summary>
    /// Like <see cref="FlushAsync(string, CancellationToken)"/>, and also waits until the node holds none of the instance's items
    /// about <paramref name="devices"/> any more. In durable mode the buffer keeps held items, so there is nothing to wait for.
    /// </summary>
    public async ValueTask<SinkFlushResult> FlushAsync(string instance, IReadOnlyCollection<Integration.Abstractions.Model.DeviceKey> devices, CancellationToken ct)
    {
        await WaitAcknowledgedAsync(ct).ConfigureAwait(false);
        if (durable is null)
        {
            List<Task> held = [];
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_closed, this);
                if (serves?.Invoke(instance) == false)
                {
                    throw new OperationCanceledException("The connector instance is stopped.");
                }

                if (_heldItems.Count > 0)
                {
                    var targets = devices.Select(d => ((string, string?))(d.ServerNativeId, d.NativeId)).ToHashSet();
                    held.AddRange(_heldItems.Values.Where(h => h.Instance == instance && targets.Contains(h.Target)).Select(h => h.Settled.Task));
                }
            }

            await Task.WhenAll(held).WaitAsync(ct).ConfigureAwait(false);
        }

        return await FlushAsync(instance, ct).ConfigureAwait(false);
    }

    /// <summary>The instance is gone, and what the node held for it is lost: who waits for it must not acknowledge its source.</summary>
    public void Forget(string instance)
    {
        List<HeldItem> held = [];
        lock (_lock)
        {
            if (durable is not null)
            {
                // The rows stay and go to the connection's next instance (HeldByNode).
                return;
            }

            foreach (var (key, item) in _heldItems.Where(h => h.Value.Instance == instance).ToList())
            {
                _heldItems.Remove(key);
                held.Add(item);
            }
        }

        held.ForEach(h => h.Settled.TrySetCanceled());
    }

    /// <summary>Held items are settled: durable, rejected or unknown for good. Unknown ones (of an earlier session) are ignored.</summary>
    public void OnSettled(ObservationSettled settled)
    {
        List<HeldItem> held = [];
        List<TaskCompletionSource> done = [];
        lock (_lock)
        {
            foreach (var index in settled.Items)
            {
                if (_heldItems.Remove((settled.Batch, index), out var item))
                {
                    held.Add(item);
                }
            }

            if (durable is not null && held.Count > 0)
            {
                durable.Buffer.Delete([.. held.Select(h => h.Seq)]);
                CompleteWaiters(done);
            }
        }

        held.ForEach(h => h.Settled.TrySetResult());
        done.ForEach(d => d.TrySetResult());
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

            var items = _inFlightMessage?.Observations.Items;
            var held = ack.Batch == inFlight && items is not null ? ack.Held.Where(i => i < items.Count).ToHashSet() : [];
            foreach (var index in held)
            {
                if (durable is null && serves?.Invoke(items![(int)index].InstanceId) == false)
                {
                    // Stopped meanwhile: its node sink is closed or closing and may never settle it.
                    continue;
                }

                _heldItems[(inFlight, index)] = new HeldItem(items![(int)index].InstanceId, items[(int)index].Target() ?? default,
                    durable is null ? 0 : _inFlightSeqs[(int)index]);
            }

            _inFlight = null;
            _inFlightMessage = null;
            if (durable is not null)
            {
                durable.Buffer.Delete(held.Count == 0 ? _inFlightSeqs : [.. _inFlightSeqs.Where((_, i) => !held.Contains((uint)i))]);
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
            // Durable mode: their rows are sent again.
            waiters = [.. _heldItems.Values.Select(h => h.Settled)];
            _heldItems.Clear();
            _queue.Clear();
            _lost.Clear();
            _inFlightSeqs = [];
            _counts.Clear();
            _inFlight = null;
            _inFlightMessage = null;
            waiters.AddRange(_waiters.Select(w => w.Done));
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
            waiters = [.. _waiters.Select(w => w.Done), .. _heldItems.Values.Select(h => h.Settled)];
            _heldItems.Clear();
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
            return ordinal < (_queue.FirstOrdinal ?? long.MaxValue);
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
        var first = durable.Buffer.Read(0, 1, durable.ServedConnections(), HeldByNode());
        return first.Count == 0 || first[0].Seq > _seqBase + ordinal;
    }

    /// <summary>
    /// Durable mode: the rows not to send because the node holds them for the instance they were sent with. Once that instance
    /// is gone the node no longer holds them: their entries are dropped and they are sent with the connection's next instance.
    /// </summary>
    private IReadOnlyCollection<long>? HeldByNode()
    {
        if (_heldItems.Count == 0)
        {
            return null;
        }

        var current = _heldItems.Values.Select(h => h.Instance).Distinct()
            .Where(i => durable!.ConnectionOf(i) is not null).ToHashSet(StringComparer.Ordinal);
        foreach (var (key, _) in _heldItems.Where(h => !current.Contains(h.Value.Instance)).ToList())
        {
            _heldItems.Remove(key);
        }

        return [.. _heldItems.Values.Select(h => h.Seq)];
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
        while (batch.Items.Count < MaxBatchItems && _queue.TryTake(out var next))
        {
            batch.Items.Add(next);
        }

        batch.Dropped.Add(_lost);
        _lost.Clear();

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
        var rows = durable!.Buffer.Read(0, Math.Min(MaxBatchItems, budget), durable.ServedConnections(), HeldByNode());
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

    /// <summary>Durable mode: a connection has an instance now, so what the buffer kept for it can go.</summary>
    public void Serve() => Resume();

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

/// <summary>An acknowledged item the node still holds.</summary>
/// <param name="Instance">The instance it was sent with.</param>
/// <param name="Target">The server and device it is about.</param>
/// <param name="Seq">Its row in the durable buffer (0: none).</param>
internal sealed record HeldItem(string Instance, (string Server, string? Device) Target, long Seq)
{
    /// <summary>Completes when the node settled it; cancelled when it is lost.</summary>
    public TaskCompletionSource Settled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>The durable buffer of a remote host and how its instances map to connections (IHO §10).</summary>
/// <param name="Buffer">The buffer.</param>
/// <param name="ConnectionOf">The connection of an instance of this session (<see langword="null"/>: unknown, the report is dropped).</param>
/// <param name="InstanceOf">The current instance of a connection, if it has one in this session.</param>
/// <param name="ServedConnections">The connections that have an instance now.</param>
/// <param name="Refused">Told when a report of an instance without a connection is dropped.</param>
internal sealed record ObservationDurability(ObservationBuffer Buffer, Func<string, string?> ConnectionOf, Func<string, string?> InstanceOf,
    Func<IReadOnlyCollection<string>> ServedConnections, Action<string>? Refused = null);
