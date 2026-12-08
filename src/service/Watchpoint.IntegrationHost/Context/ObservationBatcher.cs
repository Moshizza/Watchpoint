using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integrations.HostProtocol;

namespace Watchpoint.IntegrationHost.Context;

/// <summary>
/// The host's observation buffer (IHO §5.3, ADR-003 eager batching): a batch leaves as soon as the previous one is
/// acknowledged, with whatever has accumulated (at most <see cref="MaxBatchItems"/>); no time window. A flush completes once
/// the node has acknowledged everything reported before it. Beyond <c>maxBuffered</c> items the oldest are dropped (counted).
/// </summary>
internal sealed class ObservationBatcher(Action<HostToNode> send, int maxBatchItems, int maxBuffered)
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
                return _queue.Count;
            }
        }
    }

    public void Enqueue(Observation item)
    {
        HostToNode? batch;
        lock (_lock)
        {
            if (_closed)
            {
                return;
            }

            if (_queue.Count >= maxBuffered)
            {
                _queue.Dequeue();
                Dropped++;
            }

            _queue.Enqueue((++_enqueued, item));
            batch = NextBatch();
        }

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
            if (_inFlight is null && _queue.Count == 0)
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
            foreach (var count in ack.Counts)
            {
                var (a, r, u) = _counts.GetValueOrDefault(count.InstanceId);
                _counts[count.InstanceId] = (a + count.Accepted, r + count.Rejected, u + count.UnknownDevices);
            }

            // Everything before the first item still buffered is acknowledged or was dropped (never to be acknowledged).
            var firstPending = _queue.Count == 0 ? long.MaxValue : _queue.Peek().Ordinal;
            for (var i = _waiters.Count - 1; i >= 0; i--)
            {
                if (_waiters[i].Target < firstPending)
                {
                    done.Add(_waiters[i].Done);
                    _waiters.RemoveAt(i);
                }
            }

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

    /// <summary>The node started a new session: what was buffered for the old one is dropped, pending flushes fail.</summary>
    public void Reset()
    {
        List<TaskCompletionSource> waiters;
        lock (_lock)
        {
            _queue.Clear();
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
            _closed = true;
            waiters = [.. _waiters.Select(w => w.Done)];
            _waiters.Clear();
        }

        waiters.ForEach(w => w.TrySetException(new OperationCanceledException("The link to the node is closed.")));
    }

    private HostToNode? NextBatch()
    {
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

    private void Send(HostToNode? batch)
    {
        if (batch is not null)
        {
            send(batch);
        }
    }
}
