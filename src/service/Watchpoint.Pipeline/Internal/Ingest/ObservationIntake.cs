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

    private readonly PartitionRouter _router;
    private readonly IWorkOwnership _ownership;
    private readonly TimeProvider _time;
    private readonly ILogger<ObservationIntake> _logger;
    private readonly ConcurrentDictionary<(int Partition, Guid Lane), Attempt> _attempts = new();
    private readonly PartitionListeners _listeners;

    public ObservationIntake(PartitionRouter router, IWorkOwnership ownership, IObservationTransport transport, TimeProvider time, ILogger<ObservationIntake> logger)
    {
        _router = router;
        _ownership = ownership;
        _time = time;
        _logger = logger;
        _listeners = new PartitionListeners(router, transport, HandleAsync, Tidy, time, logger);
    }

    /// <summary>
    /// Has the worker of a partition that runs here process observations of a connection of this node. Returns <see langword="null"/> when they reached
    /// no worker. It is an attempt like one that comes as a request: the request itself can arrive here too when the partition came here meanwhile.
    /// </summary>
    /// <param name="partition">The partition.</param>
    /// <param name="lane">The lane that delivers them.</param>
    /// <param name="number">The number of the attempt in the lane.</param>
    /// <param name="connection">The connection that reported them.</param>
    /// <param name="token">The lease token under which their node ran the connection.</param>
    /// <param name="after">Set when an earlier attempt may have been processed: its records are after this sequence.</param>
    /// <param name="items">The observations, in order.</param>
    public Task<DeliveryResult?> DeliverAsync(int partition, Guid lane, long number, ConnectionId connection, ulong? token, long? after, IReadOnlyList<IngestItem> items) =>
        _router.RunningWorker(partition) is { } worker
            ? AttemptAsync(worker, lane, number, () => ProcessAsync(worker, connection, token, after, items))
            : Task.FromResult<DeliveryResult?>(null);

    public ValueTask DisposeAsync() => _listeners.DisposeAsync();

    /// <summary>Handles a request of a node, sent while <paramref name="worker"/> ran the partition.</summary>
    internal async Task<byte[]> HandleAsync(PartitionWorker worker, ReadOnlyMemory<byte> message)
    {
        ForwardedRequest request;
        List<IngestItem> items;
        try
        {
            request = ForwardedObservations.ReadRequest(message);
            items = ForwardedObservations.Items(request, worker.Partition, new ObservationDelivery(request.Items.Count));
        }
        catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException)
        {
            PipelineLog.ForwardedAnswerFailed(_logger, ex);
            return ForwardedObservations.WriteAnswer(new ForwardedAnswer(false, 0, [], []));
        }

        // It was sent for another time of the partition, here or on another node: the lane may have gone on since.
        if (request.Lease is { } lease && _ownership.PartitionFence(worker.Partition) != lease)
        {
            return ForwardedObservations.WriteAnswer(new ForwardedAnswer(false, 0, [], []));
        }

        var result = await AttemptAsync(worker, request.Lane, request.Number,
            () => ProcessAsync(worker, ConnectionId.From(request.Connection), request.Token, request.After, items)).ConfigureAwait(false);
        return ForwardedObservations.WriteAnswer(result is null
            ? new ForwardedAnswer(false, 0, [], [])
            : new ForwardedAnswer(
                true, result.Sequence, result.Outcomes, [.. result.Errors.Select(e => new ForwardedError(e.Key, e.Value.Kind, e.Value.Code.Value, e.Value.DeveloperDetail))]));
    }

    /// <summary>
    /// The one place where an attempt is processed, whichever way it came: the same number again gets the answer of the first. An older one is refused: the
    /// lane went on, and its values would come after newer ones. <see langword="null"/> is an answer like any other, also for the same number: a lane that got
    /// an answer never uses that number again (<see cref="ObservationLanes"/>), only one that got none does.
    /// </summary>
    private async Task<DeliveryResult?> AttemptAsync(PartitionWorker worker, Guid lane, long number, Func<Task<DeliveryResult?>> process)
    {
        var key = (worker.Partition, lane);
        while (true)
        {
            var known = _attempts.GetValueOrDefault(key);
            if (known is not null && known.Number > number)
            {
                return null;
            }

            if (known is not null && known.Number == number && known.Answer is { } first)
            {
                return await first.Task.ConfigureAwait(false);
            }

            var answer = new TaskCompletionSource<DeliveryResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var attempt = new Attempt(number, worker, _time.GetTimestamp(), answer);
            if (!(known is null ? _attempts.TryAdd(key, attempt) : _attempts.TryUpdate(key, attempt, known)))
            {
                continue;
            }

            try
            {
                answer.SetResult(await process().ConfigureAwait(false));
            }
#pragma warning disable CA1031 // Whoever waits for this answer gets the failure and asks again.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                // The number stays: only this attempt may be tried again.
                _attempts.TryUpdate(key, attempt with { Answer = null }, attempt);
                answer.SetException(ex);
            }

            return await answer.Task.ConfigureAwait(false);
        }
    }

    private async Task<DeliveryResult?> ProcessAsync(PartitionWorker worker, ConnectionId connection, ulong? token, long? after, IReadOnlyList<IngestItem> items)
    {
        // Also when the partition was lost and came back since: another node may have gone on with the lane.
        if (_router.RunningWorker(worker.Partition) != worker || !_ownership.OwnsPartition(worker.Partition))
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

    /// <summary>
    /// Forgets the answers nobody waits for any more, and the numbers of partitions that run here no longer or anew: a request of before does not reach the
    /// new worker.
    /// </summary>
    private void Tidy()
    {
        var now = _time.GetTimestamp();
        foreach (var (key, attempt) in _attempts)
        {
            if (attempt.Answer is { Task.IsCompleted: false } || _time.GetElapsedTime(attempt.Started, now) <= _remembered)
            {
                continue;
            }

            if (_router.RunningWorker(key.Partition) != attempt.Worker)
            {
                _attempts.TryRemove(new KeyValuePair<(int, Guid), Attempt>(key, attempt));
            }
            else if (attempt.Answer is not null)
            {
                _attempts.TryUpdate(key, attempt with { Answer = null }, attempt);
            }
        }
    }

    /// <summary>The last attempt of a lane.</summary>
    /// <param name="Number">Its number: kept as long as the partition runs here without a break.</param>
    /// <param name="Worker">The worker it was for.</param>
    /// <param name="Started">When it began.</param>
    /// <param name="Answer">Its answer; <see langword="null"/> when it failed or is forgotten.</param>
    private sealed record Attempt(long Number, PartitionWorker Worker, long Started, TaskCompletionSource<DeliveryResult?>? Answer);
}
