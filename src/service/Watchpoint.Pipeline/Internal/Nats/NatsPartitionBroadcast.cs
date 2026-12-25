using System.Globalization;
using Microsoft.Extensions.Logging;
using NATS.Client.Core;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal.Log;

namespace Watchpoint.Pipeline.Internal.Nats;

/// <summary><see cref="IPartitionBroadcast"/> over core NATS (spec PIP §8.2), on the connection of the messages between nodes.</summary>
internal sealed class NatsPartitionBroadcast(NatsConnectionProvider connections, PipelineOptions options, ILogger<NatsPartitionBroadcast> logger) : IPartitionBroadcast
{
    private readonly LogNaming _naming = new(options);

    public async Task PublishAsync(string topic, int partition, ReadOnlyMemory<byte> message, CancellationToken ct)
    {
        try
        {
            await connections.Ingest.PublishAsync(_naming.BroadcastSubject(topic, partition), message, cancellationToken: ct).ConfigureAwait(false);
        }
        catch (NatsException ex)
        {
            throw new PipelineException(PipelineErrors.LogUnavailable(ex.Message), ex);
        }
    }

    public async Task<IAsyncDisposable> SubscribeAsync(string topic, Action<int, ReadOnlyMemory<byte>> handler, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(handler);
        try
        {
            var subscription = await connections.Ingest.SubscribeCoreAsync<byte[]>(_naming.BroadcastSubjects(topic), cancellationToken: ct).ConfigureAwait(false);
            return new Listener(subscription, handler, logger);
        }
        catch (NatsException ex)
        {
            throw new PipelineException(PipelineErrors.LogUnavailable(ex.Message), ex);
        }
    }

    private sealed class Listener : IAsyncDisposable
    {
        private readonly INatsSub<byte[]> _subscription;
        private readonly Task _loop;

        public Listener(INatsSub<byte[]> subscription, Action<int, ReadOnlyMemory<byte>> handler, ILogger logger)
        {
            _subscription = subscription;
            _loop = Task.Run(async () =>
            {
                await foreach (var message in subscription.Msgs.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
                {
                    try
                    {
                        if (int.TryParse(message.Subject.AsSpan(message.Subject.LastIndexOf('.') + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var partition)
                            && Partitioning.IsValid(partition))
                        {
                            handler(partition, message.Data ?? []);
                        }
                    }
#pragma warning disable CA1031 // One message that cannot be handled does not stop the others.
                    catch (Exception ex)
#pragma warning restore CA1031
                    {
                        PipelineLog.BroadcastNotHandled(logger, message.Subject, ex);
                    }
                }
            });
        }

        public async ValueTask DisposeAsync()
        {
            await _subscription.DisposeAsync().ConfigureAwait(false);
            await _loop.ConfigureAwait(false);
        }
    }
}
