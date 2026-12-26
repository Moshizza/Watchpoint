using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using NATS.Client.Core;
using Watchpoint.Kernel.Results;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal.Ingest;
using Watchpoint.Pipeline.Internal.Log;

namespace Watchpoint.Pipeline.Internal.Nats;

/// <summary>The observations over NATS.</summary>
internal sealed class NatsObservationTransport(NatsConnectionProvider connections, PipelineOptions options, ILogger<NatsObservationTransport> logger)
    : NatsPartitionRequests(connections, new LogNaming(options).IngestSubject, logger), IObservationTransport;

/// <summary>The operations over NATS.</summary>
internal sealed class NatsOperationTransport(NatsConnectionProvider connections, PipelineOptions options, ILogger<NatsOperationTransport> logger)
    : NatsPartitionRequests(connections, new LogNaming(options).OperationSubject, logger), IOperationTransport;

/// <summary>
/// Requests between nodes over NATS (spec PIP §8.1, §8.3), on a connection of their own, so that they never queue behind the log.
/// </summary>
internal abstract class NatsPartitionRequests(NatsConnectionProvider connections, Func<int, string> subject, ILogger logger) : NatsRequests(connections, logger), IPartitionRequests
{
    public Task<byte[]> RequestAsync(int partition, ReadOnlyMemory<byte> request, TimeSpan timeout, CancellationToken ct) => RequestAsync(subject(partition), request, timeout, ct);

    public Task<IAsyncDisposable> ListenAsync(int partition, Func<ReadOnlyMemory<byte>, Task<byte[]>> handler, CancellationToken ct) => ListenAsync(subject(partition), handler, ct);
}

/// <summary>Questions to the one node that listens on a subject (spec PIP §8.4).</summary>
internal sealed class NatsNodeCalls(NatsConnectionProvider connections, PipelineOptions options, ILogger<NatsNodeCalls> logger) : NatsRequests(connections, logger), INodeCalls
{
    private readonly LogNaming _naming = new(options);

    public async Task<Result<byte[]>> CallAsync(string topic, Guid key, ReadOnlyMemory<byte> request, TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            return await RequestAsync(_naming.CallSubject(topic, key), request, timeout, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is NoOwnerException or RequestTooLargeException)
        {
            return PipelineErrors.OperationNotTaken();
        }
        catch (TimeoutException)
        {
            return PipelineErrors.OperationNotConfirmed();
        }
    }

    public async Task<IAsyncDisposable> ListenAsync(string topic, Guid key, Func<ReadOnlyMemory<byte>, Task<byte[]>> handler, CancellationToken ct)
    {
        try
        {
            return await ListenAsync(_naming.CallSubject(topic, key), handler, ct).ConfigureAwait(false);
        }
        catch (NatsException ex)
        {
            throw new PipelineException(PipelineErrors.LogUnavailable(ex.Message), ex);
        }
    }
}

/// <summary>A question on a subject and its answer.</summary>
internal abstract class NatsRequests(NatsConnectionProvider connections, ILogger logger)
{
    protected async Task<byte[]> RequestAsync(string subject, ReadOnlyMemory<byte> request, TimeSpan timeout, CancellationToken ct)
    {
        // The timeout covers the sending too: without a connection the request waits for one.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            var reply = await connections.Ingest.RequestAsync<ReadOnlyMemory<byte>, byte[]>(
                subject, request, replyOpts: new NatsSubOpts { Timeout = timeout }, cancellationToken: limit.Token).ConfigureAwait(false);
            return reply.Data ?? [];
        }
        catch (NatsNoRespondersException ex)
        {
            throw new NoOwnerException(ex.Message, ex);
        }
        catch (NatsPayloadTooLargeException ex)
        {
            throw new RequestTooLargeException(ex.Message, ex);
        }
        catch (Exception ex) when (ex is NatsException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw new TimeoutException(ex.Message, ex);
        }
    }

    protected async Task<IAsyncDisposable> ListenAsync(string subject, Func<ReadOnlyMemory<byte>, Task<byte[]>> handler, CancellationToken ct)
    {
        var subscription = await connections.Ingest.SubscribeCoreAsync<byte[]>(subject, cancellationToken: ct).ConfigureAwait(false);
        return new Listener(subscription, handler, logger);
    }

    private sealed class Listener : IAsyncDisposable
    {
        private readonly INatsSub<byte[]> _subscription;
        private readonly Func<ReadOnlyMemory<byte>, Task<byte[]>> _handler;
        private readonly ILogger _logger;
        private readonly ConcurrentDictionary<Task, bool> _running = new();
        private readonly Task _loop;

        public Listener(INatsSub<byte[]> subscription, Func<ReadOnlyMemory<byte>, Task<byte[]>> handler, ILogger logger)
        {
            _subscription = subscription;
            _handler = handler;
            _logger = logger;
            _loop = Task.Run(RunAsync);
        }

        public async ValueTask DisposeAsync()
        {
            // No new request; the ones being handled still get their answer. An unsubscribe that cannot be written is
            // thrown after the subscription's channel is completed: nothing else is lost by going on.
            try
            {
                await _subscription.DisposeAsync().ConfigureAwait(false);
            }
            catch (NatsException ex)
            {
                PipelineLog.ConnectionCloseFailed(_logger, "ingest", ex.Message);
            }

            await _loop.ConfigureAwait(false);
            await Task.WhenAll(_running.Keys).ConfigureAwait(false);
        }

        private async Task RunAsync()
        {
            await foreach (var message in _subscription.Msgs.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
            {
                // Not one after the other: a sender has one request at a time per connection and partition.
                var task = AnswerAsync(message);
                _running[task] = true;
                _ = task.ContinueWith(t => _running.TryRemove(t, out _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }

        private async Task AnswerAsync(NatsMsg<byte[]> message)
        {
            await Task.Yield();
            try
            {
                var answer = await _handler(message.Data ?? []).ConfigureAwait(false);
                await message.ReplyAsync(answer).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // The sender asks again; the listener goes on.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                PipelineLog.ForwardedAnswerFailed(_logger, ex);
            }
        }
    }
}
