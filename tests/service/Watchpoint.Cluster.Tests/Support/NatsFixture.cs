using NATS.Client.Core;
using Watchpoint.Cluster.Internal.Kv;
using Watchpoint.IntegrationTests.Cluster;
using Xunit;

[assembly: AssemblyFixture(typeof(Watchpoint.Cluster.Tests.Support.NatsFixture))]

namespace Watchpoint.Cluster.Tests.Support;

/// <summary>One real single-node JetStream server for the lease tests ("embedded NATS", spec CLU §13); each test uses its own bucket.</summary>
public sealed class NatsFixture : IAsyncLifetime
{
    private NatsTestCluster? _server;
    private NatsConnection? _connection;

    internal NatsTestCluster Server => _server ?? throw new InvalidOperationException("Not started.");

    internal NatsConnection Connection => _connection ?? throw new InvalidOperationException("Not started.");

    /// <summary>Opens a new bucket with a unique name (R1).</summary>
    internal async Task<JetStreamClusterKv> NewBucketAsync(CancellationToken ct)
    {
        await EnsureStartedAsync(ct);
        return await JetStreamClusterKv.OpenAsync(Connection, "t_" + Guid.NewGuid().ToString("N")[..16], replicas: 1, ct);
    }

    /// <summary>Returns the client URL of the server, starting it on first use.</summary>
    internal async Task<string> UrlAsync(CancellationToken ct)
    {
        await EnsureStartedAsync(ct);
        return Server.Urls;
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_connection is not null)
        {
            await _connection.DisposeAsync();
        }

        if (_server is not null)
        {
            await _server.DisposeAsync();
        }
    }

    private readonly SemaphoreSlim _start = new(1, 1);

    private async Task EnsureStartedAsync(CancellationToken ct)
    {
        await _start.WaitAsync(ct);
        try
        {
            if (_server is null)
            {
                // Started on first use: a test without network skips in NatsServerBinary instead of failing the assembly.
                _server = await NatsTestCluster.StartAsync(1, ct);
                _connection = new NatsConnection(NatsOpts.Default with { Url = _server.Urls });
                await _connection.ConnectAsync();
            }
        }
        finally
        {
            _start.Release();
        }
    }
}
