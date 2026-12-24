using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NATS.Client.Core;
using Watchpoint.Health.Contracts;

namespace Watchpoint.Health.Internal.Aggregation;

/// <summary>
/// Node snapshots on core NATS <c>wp.health.snapshot.&lt;nodeId&gt;</c> (spec HLT §6; not JetStream: a lost snapshot is
/// replaced 10 s later). While the connection is not open nothing is sent: the client would wait for the reconnection and hold
/// up the node's snapshots. This node's own snapshots are delivered in process, so its dashboard works while NATS is down.
/// </summary>
internal sealed class NatsHealthSnapshotChannel(Func<NatsOpts> options, Guid self, ILogger<NatsHealthSnapshotChannel> logger)
    : BackgroundService, IHealthSnapshotChannel
{
    /// <summary>The subject prefix.</summary>
    public const string SubjectPrefix = "wp.health.snapshot.";

    private readonly LocalHealthSnapshotChannel _local = new();
    private NatsConnection? _connection;

    public async ValueTask PublishAsync(NodeHealthSnapshot snapshot, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        await _local.PublishAsync(snapshot, ct).ConfigureAwait(false);
        if (Volatile.Read(ref _connection) is { ConnectionState: NatsConnectionState.Open } connection)
        {
            await connection.PublishAsync(SubjectPrefix + snapshot.Node.Id.ToString("N"), JsonSerializer.SerializeToUtf8Bytes(snapshot, HealthJson.Options), cancellationToken: ct)
                .ConfigureAwait(false);
        }
    }

    public IDisposable Subscribe(Action<NodeHealthSnapshot> handler) => _local.Subscribe(handler);

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        if (Interlocked.Exchange(ref _connection, null) is { } connection)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var connection = new NatsConnection(options());
        Volatile.Write(ref _connection, connection);
        try
        {
            await foreach (var message in connection.SubscribeAsync<byte[]>(SubjectPrefix + "*", cancellationToken: stoppingToken).ConfigureAwait(false))
            {
                if (message.Subject.EndsWith(self.ToString("N"), StringComparison.Ordinal) || message.Data is not { } data)
                {
                    continue;
                }

                try
                {
                    if (JsonSerializer.Deserialize<NodeHealthSnapshot>(data, HealthJson.Options) is { } snapshot)
                    {
                        await _local.PublishAsync(snapshot, stoppingToken).ConfigureAwait(false);
                    }
                }
                catch (JsonException ex)
                {
                    HealthLog.PublishFailed(logger, ex);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
