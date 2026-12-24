using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Ids;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal.Partitions;

namespace Watchpoint.Pipeline.Internal.Ingest;

/// <summary>
/// The owner's side of the observations of a cluster (spec PIP §8.1): gives observations to the partitions that run on this node,
/// and listens for what the other nodes send for them.
/// </summary>
internal sealed class ObservationIntake : IAsyncDisposable
{
    /// <summary>How long the last answer to a lane is kept for a sender that did not get it.</summary>
    private static readonly TimeSpan _remembered = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan _listenRetry = TimeSpan.FromSeconds(1);

    private readonly PartitionRouter _router;
    private readonly IWorkOwnership _ownership;
    private readonly IObservationTransport _transport;
    private readonly TimeProvider _time;
    private readonly ILogger<ObservationIntake> _logger;
    private readonly ConcurrentDictionary<(int Partition, Guid Lane), Attempt> _attempts = new();
    private readonly IAsyncDisposable?[] _listeners = new IAsyncDisposable?[Partitioning.PartitionCount];
    private readonly Channel<bool> _changed = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private int _disposed;

    public ObservationIntake(PartitionRouter router, IWorkOwnership ownership, IObservationTransport transport, TimeProvider time, ILogger<ObservationIntake> logger)
    {
        _router = router;
        _ownership = ownership;
        _transport = transport;
        _time = time;
        _logger = logger;
        _router.RunningChanged += OnRunningChanged;
        _changed.Writer.TryWrite(true);
        _loop = Task.Run(ListenAsync);
    }

    /// <summary>
    /// Has the partition's worker process observations of a connection. Returns <see langword="null"/> when the partition does not run
    /// here: the observations reached no worker.
    /// </summary>
    /// <param name="partition">The partition.</param>
    /// <param name="connection">The connection that reported them.</param>
    /// <param name="token">The lease token under which their node ran the connection.</param>
    /// <param name="after">Set when an earlier attempt may have been processed: its records are after this sequence.</param>
    /// <param name="items">The observations, in order.</param>
    public async Task<DeliveryResult?> DeliverAsync(int partition, ConnectionId connection, ulong? token, long? after, IReadOnlyList<IngestItem> items)
    {
        if (_router.RunningWorker(partition) is not { } worker || !_ownership.OwnsPartition(partition))
        {
            return null;
        }

        var delivery = new ObservationDelivery(items.Count);
        try
        {
            var processed = after is { } sequence
                ? await worker.InvokeAsync(_ => worker.FindProcessedAsync(items, sequence), worker.Stopped).ConfigureAwait(false)
                : null;

            // Another node has the connection now and reads the present values itself; an event happened all the same.
            var superseded = _ownership.ConnectionFence(connection) is { } current && (token ?? 0) < current;
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i].For(delivery, i);
                if (processed?[i] is { } outcome)
                {
                    item.Settle(outcome);
                }
                else if (superseded && item.Kind != ObservationKind.Event)
                {
                    item.Reject(PipelineErrors.ObservationSuperseded());
                }
                else
                {
                    await worker.Input.WriteAsync(item, worker.Stopped).ConfigureAwait(false);
                }
            }

            await delivery.Completion.WaitAsync(worker.Stopped).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ChannelClosedException or OperationCanceledException or PipelineException)
        {
            // The partition stops here: what has no outcome is sent again.
        }

        return delivery.Close(worker.Sequence);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _router.RunningChanged -= OnRunningChanged;
        await _stop.CancelAsync().ConfigureAwait(false);
        await _loop.ConfigureAwait(false);
        foreach (var listener in _listeners)
        {
            if (listener is not null)
            {
                await listener.DisposeAsync().ConfigureAwait(false);
            }
        }

        _stop.Dispose();
    }

    /// <summary>Handles a request of another node; the same attempt again gets the answer of the first.</summary>
    internal async Task<byte[]> HandleAsync(int partition, ReadOnlyMemory<byte> message)
    {
        ForwardedRequest request;
        List<IngestItem> items;
        try
        {
            request = ForwardedObservations.ReadRequest(message);
            items = ForwardedObservations.Items(request, partition, new ObservationDelivery(request.Items.Count));
        }
        catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException)
        {
            PipelineLog.ForwardedAnswerFailed(_logger, ex);
            return ForwardedObservations.WriteAnswer(new ForwardedAnswer(false, 0, [], []));
        }

        var key = (partition, request.Lane);
        Attempt attempt;
        while (true)
        {
            var known = _attempts.GetValueOrDefault(key);
            if (known is not null && known.Number >= request.Number)
            {
                // The sender did not get the answer in time. Of an older one it does not wait for the answer any more.
                attempt = known;
                break;
            }

            attempt = new Attempt(request.Number, _time.GetTimestamp());
            if (known is null ? _attempts.TryAdd(key, attempt) : _attempts.TryUpdate(key, attempt, known))
            {
                _ = RunAsync(partition, request, items, attempt);
                break;
            }
        }

        return await attempt.Answer.Task.ConfigureAwait(false);
    }

    private async Task RunAsync(int partition, ForwardedRequest request, List<IngestItem> items, Attempt attempt)
    {
        try
        {
            var result = await DeliverAsync(partition, ConnectionId.From(request.Connection), request.Token, request.After, items).ConfigureAwait(false);
            attempt.Answer.SetResult(ForwardedObservations.WriteAnswer(result is null
                ? new ForwardedAnswer(false, 0, [], [])
                : new ForwardedAnswer(
                    true, result.Sequence, result.Outcomes, [.. result.Errors.Select(e => new ForwardedError(e.Key, e.Value.Kind, e.Value.Code.Value, e.Value.DeveloperDetail))])));
        }
#pragma warning disable CA1031 // The sender waits for this answer: it gets the failure and asks again.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _attempts.TryRemove(new KeyValuePair<(int, Guid), Attempt>((partition, request.Lane), attempt));
            attempt.Answer.SetException(ex);
        }
    }

    private void OnRunningChanged(int partition) => _changed.Writer.TryWrite(true);

    /// <summary>Listens for exactly the partitions that run here.</summary>
    private async Task ListenAsync()
    {
        try
        {
            while (await _changed.Reader.WaitToReadAsync(_stop.Token).ConfigureAwait(false))
            {
                _changed.Reader.TryRead(out _);
                var failed = false;
                for (var p = 0; p < _listeners.Length; p++)
                {
                    var partition = p;
                    if (_router.RunningWorker(p) is null)
                    {
                        if (_listeners[p] is { } listener)
                        {
                            _listeners[p] = null;
                            await listener.DisposeAsync().ConfigureAwait(false);
                        }
                    }
                    else if (_listeners[p] is null)
                    {
                        try
                        {
                            _listeners[p] = await _transport.ListenAsync(p, message => HandleAsync(partition, message), _stop.Token).ConfigureAwait(false);
                        }
#pragma warning disable CA1031 // Without a listener the other nodes wait: try until it works.
                        catch (Exception ex) when (!_stop.IsCancellationRequested)
#pragma warning restore CA1031
                        {
                            PipelineLog.ListenFailed(_logger, p, ex.Message);
                            failed = true;
                            break;
                        }
                    }
                }

                var now = _time.GetTimestamp();
                foreach (var (key, attempt) in _attempts)
                {
                    if (attempt.Answer.Task.IsCompleted && _time.GetElapsedTime(attempt.Started, now) > _remembered)
                    {
                        _attempts.TryRemove(new KeyValuePair<(int, Guid), Attempt>(key, attempt));
                    }
                }

                if (failed)
                {
                    await Task.Delay(_listenRetry, _time, _stop.Token).ConfigureAwait(false);
                    _changed.Writer.TryWrite(true);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }

    private sealed class Attempt(long number, long started)
    {
        public long Number { get; } = number;

        public long Started { get; } = started;

        public TaskCompletionSource<byte[]> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
