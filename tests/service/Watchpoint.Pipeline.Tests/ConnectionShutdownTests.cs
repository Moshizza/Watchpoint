using Microsoft.Extensions.Logging.Abstractions;
using NATS.Client.Core;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal;
using Watchpoint.Pipeline.Internal.Nats;
using Xunit;

namespace Watchpoint.Pipeline.Tests;

[Trait("layer", "U")]
[Trait("spec", "PIP")]
public sealed class ConnectionShutdownTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PIP_U_093_A_connection_that_cannot_write_does_not_fail_the_stop()
    {
        await using var server = new StalledNatsServer();
        var provider = new NatsConnectionProvider(new EventLogEndpoint(server.Url, null), new PipelineOptions(), NullLogger<NatsConnectionProvider>.Instance);
        var writer = provider.Writer;
        var reader = provider.Reader;
        await using var subscription = await writer.SubscribeCoreAsync<byte[]>("replies", cancellationToken: Ct);
        await writer.PingAsync(Ct);
        await reader.PingAsync(Ct);

        await StallAsync(server, writer);

        await provider.DisposeAsync();

        // A failure of one connection does not leave the others open: the server sees both closed.
        await server.DrainToCloseAsync().WaitAsync(TimeSpan.FromSeconds(30), TimeProvider.System, Ct);
    }

    [Fact]
    public async Task PIP_U_094_A_listener_that_cannot_unsubscribe_closes_without_an_error()
    {
        await using var server = new StalledNatsServer();
        await using var provider = new NatsConnectionProvider(new EventLogEndpoint(server.Url, null), new PipelineOptions(), NullLogger<NatsConnectionProvider>.Instance);
        var transport = new NatsObservationTransport(provider, new PipelineOptions(), NullLogger<NatsObservationTransport>.Instance);
        var listener = await transport.ListenAsync(0, _ => Task.FromResult(Array.Empty<byte>()), Ct);
        await provider.Ingest.PingAsync(Ct);
        await StallAsync(server, provider.Ingest);

        await listener.DisposeAsync();
    }

    // Publishes until a publish no longer goes out: an unsubscribe cannot be written then either.
    private static async Task StallAsync(StalledNatsServer server, NatsConnection connection)
    {
        server.StopReading();
        var payload = new byte[1024 * 1024];
        for (var sent = 0; sent < 64; sent++)
        {
            var publish = connection.PublishAsync("observations", payload, cancellationToken: CancellationToken.None).AsTask();
            try
            {
                await publish.WaitAsync(TimeSpan.FromMilliseconds(500), TimeProvider.System, Ct);
            }
            catch (TimeoutException)
            {
                return;
            }
        }

        Assert.Fail("the connection still writes");
    }
}
