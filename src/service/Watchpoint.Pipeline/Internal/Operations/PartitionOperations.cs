using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Results;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal.Ingest;
using Watchpoint.Pipeline.Internal.Partitions;

namespace Watchpoint.Pipeline.Internal.Operations;

/// <summary>
/// Both sides of the operations on partitions (spec PIP §8.3): the node that was asked passes an operation to the owner of the partition and
/// asks again until it knows the answer or gives up; the owner runs it once and answers when its records are in the log. A single node is the
/// owner of every partition and sends nothing.
/// </summary>
internal sealed class PartitionOperations : IPartitionOperations, IAsyncDisposable
{
    /// <summary>How long a caller waits for the answer.</summary>
    internal static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    /// <summary>What the clocks of two nodes may differ (as the leases, spec CLU §5): the owner stops this much earlier than the caller.</summary>
    internal static readonly TimeSpan ClockSkew = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan _attemptTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan _retryDelay = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan _tidyInterval = TimeSpan.FromMinutes(1);

    // The log is read a little further back than a repeat may be late: its clock is another one.
    private static readonly TimeSpan _readBack = PartitionOperation.Remembered + TimeSpan.FromMinutes(1);

    private readonly PartitionRouter _router;
    private readonly IWorkOwnership _ownership;
    private readonly IPartitionRequests _requests;
    private readonly IEventLogReader _reader;
    private readonly TimeProvider _time;
    private readonly ILogger<PartitionOperations> _logger;
    private readonly Lazy<Dictionary<string, IPartitionOperationHandler>> _handlers;
    private readonly ConcurrentDictionary<(int Partition, Guid Id), Attempt> _attempts = new();
    private readonly (PartitionWorker? Worker, Task<IReadOnlySet<Guid>> Ids)[] _recorded = new (PartitionWorker?, Task<IReadOnlySet<Guid>>)[Partitioning.PartitionCount];
    private readonly Lock _recordedGate = new();
    private (long Began, Task<IReadOnlySet<Guid>> Ids)? _alone;
    private readonly PartitionListeners? _listeners;
    private long _tidied;

    /// <param name="router">The partitions of this node.</param>
    /// <param name="ownership">Which partitions this node owns.</param>
    /// <param name="requests">The way to the other nodes.</param>
    /// <param name="reader">The log.</param>
    /// <param name="handlers">The handlers; asked for at the first operation, because they depend on the subscribers of the pipeline.</param>
    /// <param name="time">The clock.</param>
    /// <param name="logger">The logger.</param>
    public PartitionOperations(PartitionRouter router, IWorkOwnership ownership, IOperationTransport requests, IEventLogReader reader,
        Func<IEnumerable<IPartitionOperationHandler>> handlers, TimeProvider time, ILogger<PartitionOperations> logger)
    {
        _router = router;
        _ownership = ownership;
        _requests = requests;
        _reader = reader;
        _time = time;
        _logger = logger;
        _handlers = new(() => handlers().ToDictionary(h => h.Name, StringComparer.Ordinal));
        _tidied = time.GetTimestamp();
        if (ownership.IsClustered)
        {
            _listeners = new PartitionListeners(router, requests, (worker, message) => HandleAsync(worker.Partition, message), null, time, logger);
        }
    }

    public async Task<PartitionOperationResult> InvokeAsync(int partition, string name, Guid id, ReadOnlyMemory<byte> request, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(partition);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(partition, Partitioning.PartitionCount);
        var operation = new OperationRequest(name, id, _time.GetUtcNow() + Patience - ClockSkew, request);
        var started = _time.GetTimestamp();
        var mayHaveRun = false;
        var notYet = false;
        while (Patience - _time.GetElapsedTime(started) is var left && left > TimeSpan.Zero)
        {
            var here = _router.RunningWorker(partition) is not null && _ownership.OwnsPartition(partition);
            var reply = here ? await WithinAsync(RunOnceAsync(partition, operation), IsAtOnce(name) && !_ownership.IsClustered ? Timeout.InfiniteTimeSpan : left, ct).ConfigureAwait(false)
                : !_ownership.IsClustered ? new OperationReply(OperationOutcome.NotTaken, default)
                : await AskAsync(partition, operation, left < _attemptTimeout ? left : _attemptTimeout, ct).ConfigureAwait(false);
            notYet |= reply.IsNotYet; // later the owner only says that the time is over
            switch (reply.Outcome)
            {
                case OperationOutcome.Done:
                    return new PartitionOperationResult(reply.Body, here);
                case OperationOutcome.Failed:
                    // The log of the owner says why. How far it came nobody knows.
                    throw new PipelineException(PipelineErrors.OperationFailed());
                case OperationOutcome.Unknown:
                    mayHaveRun = true;
                    break;
                case OperationOutcome.NotTaken when reply.IsNotYet && !_ownership.IsClustered:
                    throw new PipelineException(NotTaken(notYet)); // no other node knows more
            }

            await Task.Delay(_retryDelay, _time, ct).ConfigureAwait(false);
        }

        throw new PipelineException(mayHaveRun ? PipelineErrors.OperationNotConfirmed() : NotTaken(notYet));
    }

    public ValueTask DisposeAsync() => _listeners?.DisposeAsync() ?? ValueTask.CompletedTask;

    /// <summary>Answers an operation another node passes to this one.</summary>
    internal async Task<byte[]> HandleAsync(int partition, ReadOnlyMemory<byte> message)
    {
        OperationRequest request;
        try
        {
            request = OperationMessages.ReadRequest(message);
        }
        catch (FormatException ex)
        {
            PipelineLog.ForwardedAnswerFailed(_logger, ex);
            return OperationMessages.Write(new OperationReply(OperationOutcome.NotTaken, default));
        }

        return OperationMessages.Write(await RunOnceAsync(partition, request).ConfigureAwait(false));
    }

    /// <summary>
    /// Whether it is done without a look into the log. It is never too late for it: late is better than lost. On a single node its caller waits for it; in a cluster the
    /// caller asks again, because another node may have the partition by then.
    /// </summary>
    private bool IsAtOnce(string name) => _handlers.Value.TryGetValue(name, out var handler) && handler.AtOnce;

    private static Error NotTaken(bool notYet) => notYet ? PipelineErrors.OperationNotYet() : PipelineErrors.OperationNotTaken();

    private async Task<OperationReply> AskAsync(int partition, OperationRequest operation, TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            return OperationMessages.ReadReply(await _requests.RequestAsync(partition, OperationMessages.Write(operation), timeout, ct).ConfigureAwait(false));
        }
        catch (NoOwnerException)
        {
            return new OperationReply(OperationOutcome.NotTaken, default);
        }
        catch (Exception ex) when (ex is TimeoutException or FormatException)
        {
            return new OperationReply(OperationOutcome.Unknown, default);
        }
    }

    private async Task<OperationReply> WithinAsync(Task<OperationReply> attempt, TimeSpan left, CancellationToken ct)
    {
        try
        {
            return await attempt.WaitAsync(left, _time, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return new OperationReply(OperationOutcome.Unknown, default);
        }
    }

    /// <summary>Runs an operation, or joins the attempt that runs, or gives the answer of the one that ran.</summary>
    private Task<OperationReply> RunOnceAsync(int partition, OperationRequest operation)
    {
        var worker = _router.RunningWorker(partition);
        Tidy();
        var key = (partition, operation.Id);
        var attempt = new Attempt(_time.GetTimestamp());
        var known = _attempts.GetOrAdd(key, attempt);
        if (ReferenceEquals(known, attempt))
        {
            _ = CompleteAsync();
        }

        return known.Reply.Task;

        async Task CompleteAsync()
        {
            var reply = await RunAsync(partition, worker, operation).ConfigureAwait(false);
            if (reply.Outcome == OperationOutcome.Unknown && worker is not null)
            {
                // It ran: this worker never does it again. The next one decides from the log.
                worker.Stopped.UnsafeRegister(_ => Forget(), null);
            }
            else if (reply.Outcome == OperationOutcome.NotTaken)
            {
                Forget();
            }

            attempt.Reply.SetResult(reply);
        }

        void Forget() => _attempts.TryRemove(new KeyValuePair<(int, Guid), Attempt>(key, attempt));
    }

    private async Task<OperationReply> RunAsync(int partition, PartitionWorker? worker, OperationRequest operation)
    {
        const int Waiting = 0, Running = 1, GivenUp = 2;
        var state = Waiting;
        try
        {
            if (worker is null || !_ownership.OwnsPartition(partition) || !_handlers.Value.TryGetValue(operation.Name, out var handler))
            {
                return new OperationReply(OperationOutcome.NotTaken, default);
            }

            var atOnce = IsAtOnce(operation.Name) && (!_ownership.IsClustered || handler.Knows(partition));
            var recorded = atOnce ? null : await RecordedAsync(partition, worker, handler).WaitAsync(worker.Stopped).ConfigureAwait(false);
            var fence = _ownership.PartitionFence(partition);
            var dropped = 0L;
            var answer = await worker.InvokeAsync(
                context =>
                {
                    if ((!atOnce && _time.GetUtcNow() > operation.Until) || Interlocked.CompareExchange(ref state, Running, Waiting) != Waiting)
                    {
                        return ValueTask.FromResult<PartitionOperationAnswer?>(null);
                    }

                    dropped = worker.DroppedRecords;
                    return ValueTask.FromResult(handler.Run(context, new PartitionOperation(operation.Id, operation.Body, recorded)));
                },
                worker.Stopped).ConfigureAwait(false);
            if (answer is null)
            {
                return Volatile.Read(ref state) == Running ? OperationReply.NotYet : new OperationReply(OperationOutcome.NotTaken, default);
            }

            if (atOnce && !_ownership.IsClustered)
            {
                return new OperationReply(OperationOutcome.Done, answer.Body);
            }

            // The worker appends what was emitted before it takes the next work.
            var kept = await worker.InvokeAsync(
                _ =>
                {
                    var all = worker.DroppedRecords == dropped;
                    if (!all && !handler.AtOnce)
                    {
                        answer.Refused?.Invoke();
                    }

                    return ValueTask.FromResult(all);
                },
                worker.Stopped).ConfigureAwait(false)
                && (answer.Written is null || await answer.Written.WaitAsync(worker.Stopped).ConfigureAwait(false));
            if (!kept && handler.AtOnce && _ownership.OwnsPartition(partition) && _ownership.PartitionFence(partition) == fence)
            {
                // Refused for good while the partition is still here: no node will ever have the record, and it was done, as on a single node.
                kept = await worker.InvokeAsync(
                    _ =>
                    {
                        answer.Refused?.Invoke();
                        return ValueTask.FromResult(true);
                    },
                    worker.Stopped).ConfigureAwait(false);
            }

            return new OperationReply(kept ? OperationOutcome.Done : OperationOutcome.Unknown, answer.Body);
        }
        catch (Exception ex) when (ex is ChannelClosedException or OperationCanceledException or PipelineException)
        {
            // The partition stops here, or its log cannot be read. Work that still waits must not start any more.
            return new OperationReply(
                Interlocked.CompareExchange(ref state, GivenUp, Waiting) == Waiting ? OperationOutcome.NotTaken : OperationOutcome.Unknown, default);
        }
#pragma warning disable CA1031 // The caller waits for this answer.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            PipelineLog.OperationFailed(_logger, operation.Name, operation.Id, partition, ex);
            return new OperationReply(OperationOutcome.Failed, default);
        }
    }

    /// <summary>
    /// The ids of the records an earlier owner may have written for an operation that is repeated now. Nothing once the partition has run here for
    /// longer than a repeat is recognised: then this node knows the answers itself.
    /// </summary>
    private Task<IReadOnlySet<Guid>> RecordedAsync(int partition, PartitionWorker worker, IPartitionOperationHandler handler)
    {
        lock (_recordedGate)
        {
            if (!_ownership.IsClustered)
            {
                return RecordedAloneAsync(worker, handler);
            }

            if (_time.GetElapsedTime(worker.StartedAt) > PartitionOperation.Remembered)
            {
                _recorded[partition] = default;
                return Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>());
            }

            var (known, ids) = _recorded[partition];
            if (!ReferenceEquals(known, worker) || ids.IsFaulted || ids.IsCanceled)
            {
                ids = ReadRecordedAsync(partition, [], worker.Stopped);
                _recorded[partition] = (worker, ids);
            }

            return ids;
        }
    }

    /// <summary>
    /// The same on a single node, which owns all partitions since its start: one reading for all of them, and only of what its operations write. A busy site has
    /// millions of records in this time, and each partition would search them all.
    /// </summary>
    private Task<IReadOnlySet<Guid>> RecordedAloneAsync(PartitionWorker worker, IPartitionOperationHandler handler)
    {
        if (handler.RepeatedKinds.Count == 0 || _time.GetElapsedTime(worker.StartedAt) > PartitionOperation.Remembered)
        {
            return Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>());
        }

        if (_alone is not { } alone || alone.Began < worker.StartedAt || alone.Ids.IsFaulted || alone.Ids.IsCanceled)
        {
            string[] kinds = [.. _handlers.Value.Values.SelectMany(h => h.RepeatedKinds).Distinct(StringComparer.Ordinal)];
            _alone = alone = (_time.GetTimestamp(), ReadRecordedAsync(null, kinds, worker.Stopped));
        }

        return alone.Ids;
    }

    private async Task<IReadOnlySet<Guid>> ReadRecordedAsync(int? partition, IReadOnlyList<string> kinds, CancellationToken ct)
    {
        var from = _time.GetUtcNow() - _readBack;

        // What belongs to no device, such as a system alarm, is in the system stream. Both at once: the caller waits.
        var read = await Task.WhenAll(ReadIdsAsync(LogStream.Log, partition), ReadIdsAsync(LogStream.Sys, null)).ConfigureAwait(false);
        return read.SelectMany(static ids => ids).ToHashSet();

        async Task<List<Guid>> ReadIdsAsync(LogStream stream, int? of)
        {
            var ids = new List<Guid>();
            var end = await _reader.GetRecoverySequenceAsync(stream, ct).ConfigureAwait(false);
            if (await _reader.FindSequenceAsync(stream, of, from, end, ct).ConfigureAwait(false) is { } first)
            {
                var records = of is { } p ? _reader.ReadPartitionsAsync(new HashSet<int> { p }, first, end, ct) : _reader.ReadKindsAsync(stream, kinds, first, end, ct);
                await foreach (var record in records.ConfigureAwait(false))
                {
                    ids.Add(record.Envelope.Id);
                }
            }

            return ids;
        }
    }

    private void Tidy()
    {
        var last = Interlocked.Read(ref _tidied);
        var now = _time.GetTimestamp();
        if (_time.GetElapsedTime(last, now) < _tidyInterval || Interlocked.CompareExchange(ref _tidied, now, last) != last)
        {
            return;
        }

        foreach (var (key, attempt) in _attempts)
        {
            if (attempt.Reply.Task.IsCompleted && _time.GetElapsedTime(attempt.Started, now) > PartitionOperation.Remembered)
            {
                _attempts.TryRemove(new KeyValuePair<(int, Guid), Attempt>(key, attempt));
            }
        }
    }

    private sealed class Attempt(long started)
    {
        public long Started { get; } = started;

        public TaskCompletionSource<OperationReply> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
