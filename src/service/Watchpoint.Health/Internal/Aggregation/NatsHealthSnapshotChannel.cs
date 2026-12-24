using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NATS.Client.Core;
using Watchpoint.Health.Contracts;

namespace Watchpoint.Health.Internal.Aggregation;

/// <summary>
/// Node snapshots on core NATS <c>wp.health.snapshot.&lt;nodeId&gt;</c> (spec HLT §6; not JetStream: a lost snapshot is
/// replaced 10 s later). This node's own snapshots are delivered in process, so its dashboard works while NATS is down.
/// Publishing never waits for NATS: the client holds a send for a connection lost just before, or one that takes no more data.
/// One send runs at a time; meanwhile only the latest snapshot is kept for the next. While the connection is not open nothing
/// is sent.
/// </summary>
internal sealed class NatsHealthSnapshotChannel(Func<NatsOpts> options, Guid self, ILogger<NatsHealthSnapshotChannel> logger)
    : BackgroundService, IHealthSnapshotChannel
{
    /// <summary>The subject prefix.</summary>
    public const string SubjectPrefix = "wp.health.snapshot.";

    private readonly LocalHealthSnapshotChannel _local = new();
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stopSending = new();
    private NatsConnection? _connection;
    private (string Subject, byte[] Data)? _unsent;
    private bool _sending;

    /// <summary>Gets the send used instead of the connection's (tests).</summary>
    internal Func<string, byte[], CancellationToken, ValueTask>? Transport { get; init; }

    public async ValueTask PublishAsync(NodeHealthSnapshot snapshot, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        await _local.PublishAsync(snapshot, ct).ConfigureAwait(false);
        var message = (SubjectPrefix + snapshot.Node.Id.ToString("N"), JsonSerializer.SerializeToUtf8Bytes(snapshot, HealthJson.Options));
        lock (_gate)
        {
            _unsent = message;
            if (_sending)
            {
                return;
            }

            _sending = true;
        }

        // Not awaited: it runs on this call up to the first wait of the client, so the snapshot of a healthy connection is
        // handed over before the caller goes on to publish its events.
        _ = SendUnsentAsync();
    }

    public IDisposable Subscribe(Action<NodeHealthSnapshot> handler) => _local.Subscribe(handler);

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stopSending.CancelAsync().ConfigureAwait(false);
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        if (Interlocked.Exchange(ref _connection, null) is { } connection)
        {
            try
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
            catch (NatsException e)
            {
                // The client could not write its last messages; it closed the socket already.
                HealthLog.PublishFailed(logger, e);
            }
        }
    }

    public override void Dispose()
    {
        _stopSending.Dispose();
        base.Dispose();
    }

    private async Task SendUnsentAsync()
    {
        while (true)
        {
            (string Subject, byte[] Data) message;
            Func<string, byte[], CancellationToken, ValueTask>? send;
            CancellationToken ct;
            lock (_gate)
            {
                send = _stopSending.IsCancellationRequested ? null : Transport ?? OpenConnectionSend();
                if (_unsent is not { } unsent || send is null)
                {
                    _unsent = null;
                    _sending = false;
                    return;
                }

                (message, _unsent, ct) = (unsent, null, _stopSending.Token);
            }

            try
            {
                await send(message.Subject, message.Data, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
            catch (Exception e)
            {
                HealthLog.PublishFailed(logger, e);
            }
        }
    }

    private Func<string, byte[], CancellationToken, ValueTask>? OpenConnectionSend() =>
        Volatile.Read(ref _connection) is { ConnectionState: NatsConnectionState.Open } connection
            ? (subject, data, ct) => connection.PublishAsync(subject, data, cancellationToken: ct)
            : null;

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
