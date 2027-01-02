using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NATS.Client.Core;
using NATS.Client.JetStream;
using Npgsql;
using Shouldly;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Storage.Contracts;
using Watchpoint.Storage.Postgres;
using Watchpoint.Testing.Containers;
using Watchpoint.Testing.Logging;
using Xunit;

namespace Watchpoint.IntegrationTests.Pipeline;

[Trait("layer", "I")]
[Trait("spec", "PIP")]
public sealed class ReplacedLogIntegrationTests(PostgresContainerFixture postgres, NatsContainerFixture nats)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PIP_I_028_The_log_is_lost_under_a_running_node()
    {
        await nats.StartAsync(Ct);
        await using var server = nats.ShowServer();
        await using var db = await postgres.CreateDatabaseAsync(nameof(ReplacedLogIntegrationTests), Ct);
        await using var source = NpgsqlDataSource.Create(db.ConnectionString);
        await using (var schema = source.CreateCommand(PostgresProvider.EmbeddedSql("state-tables.sql")))
        {
            await schema.ExecuteNonQueryAsync(Ct);
        }

        var options = PipelineNode.OptionsFor(nats.CreateScope(nameof(ReplacedLogIntegrationTests)));
        options.RecreateMissingAfter = TimeSpan.Zero;
        await using var node = await PipelineNode.StartAsync(
            nats.Url, options, Ct, services => services.AddSingleton<IEventLogIdentityStore>(new PostgresStateStore(new PostgresSource(source))));
        var identity = node.Services.GetRequiredService<IEventLogIdentity>();
        await identity.StartWatchingAsync(Ct);
        var device = PipelineNode.DeviceIn(1);
        var n = 0;
        async Task PublishAsync(int count)
        {
            for (var i = 0; i < count; i++)
            {
                await node.Writer.AppendAsync([node.Envelope(device, ++n)], Ct);
            }
        }

        await using var consumer = node.Consumers.CreateDurable("history", LogStream.Log, [], new LogConsumerOptions(100));
        await using var batches = consumer.ReadBatchesAsync(Ct).GetAsyncEnumerator(Ct);
        async Task<List<long>> ReadUntilAsync(long last)
        {
            var read = new List<long>();
            while (!read.Contains(last))
            {
                (await batches.MoveNextAsync()).ShouldBeTrue();
                read.AddRange(batches.Current.Records.Select(node.NumberOf));
                await batches.Current.AckAsync(Ct);
            }

            return read;
        }

        await PublishAsync(5);
        (await ReadUntilAsync(5)).ShouldBe([1L, 2L, 3L, 4L, 5L]);

        // What the server has after its files are lost: no stream, no consumer.
        // The client says only in its log why it could not connect.
        using var clientLog = new LogCollector();
        using var clientLogs = LoggerFactory.Create(b => b.AddProvider(clientLog));
        await using (var connection = new NatsConnection(new NatsOpts { Url = nats.Url, LoggerFactory = clientLogs }))
        {
            await new NatsJSContext(connection).DeleteStreamAsync(node.StreamName(LogStream.Log), Ct);
        }

        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct))
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(60));
            while (identity.Generation(LogStream.Log) == 0)
            {
                await identity.CheckAsync(LogStream.Log, null, deadline.Token);
                await Task.Delay(TimeSpan.FromMilliseconds(200), TimeProvider.System, deadline.Token);
            }
        }

        await PublishAsync(3);
        (await ReadUntilAsync(8)).ShouldBe([6L, 7L, 8L]);
        identity.Unacknowledged.ShouldHaveSingleItem().Stream.ShouldBe(node.StreamName(LogStream.Log));
        await identity.StopWatchingAsync();
    }
}
