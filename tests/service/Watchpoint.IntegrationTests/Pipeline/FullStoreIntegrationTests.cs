using Docker.DotNet.Models;
using NATS.Client.Core;
using NATS.Client.JetStream;
using Shouldly;
using Testcontainers.Nats;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.IntegrationTests.Pipeline;

/// <summary>A NATS server that cannot write its store when a node starts (PIP §5.1).</summary>
[Trait("layer", "I")]
[Trait("spec", "PIP")]
public sealed class FullStoreIntegrationTests
{
    private const long Mb = 1024 * 1024;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PIP_I_038_A_node_starts_when_the_server_can_write_its_store_again()
    {
        DockerAvailability.Ensure(new ContainerFixtureOptions());

        // A disk of its own, full; the limit is given, else the server would take it from the size of this disk.
        await using var server = new NatsBuilder(ContainerImages.Nats)
            .WithResourceMapping("jetstream { store_dir: /store, max_file_store: 10GB }"u8.ToArray(), "/etc/nats/full.conf")
            .WithCommand("-c", "/etc/nats/full.conf")
            .WithCreateParameterModifier(p => (p.HostConfig ??= new HostConfig()).Tmpfs = new Dictionary<string, string> { ["/store"] = "size=4m" })
            .Build();
        await server.StartAsync(Ct);
        await server.ExecAsync(["sh", "-c", "cat /dev/zero > /store/filler"], Ct); // ends when nothing fits any more

        var options = new PipelineOptions { MaxBytes = 64 * Mb, GlobalMaxBytes = 64 * Mb, AppendTimeout = TimeSpan.FromSeconds(3) };
        var ex = await Should.ThrowAsync<PipelineException>(async () => await PipelineNode.StartAsync(server.GetConnectionString(), options, Ct));
        ex.Error.Code.Value.ShouldBe("pipeline.log.unavailable");
        ex.Error.DeveloperDetail.ShouldNotBeNull().ShouldContain("error creating store for stream");

        // Room again while a start is trying.
        options.AppendTimeout = TimeSpan.FromSeconds(30);
        var start = PipelineNode.StartAsync(server.GetConnectionString(), options, Ct);
        await Task.WhenAny(start, Task.Delay(TimeSpan.FromSeconds(1), TimeProvider.System, Ct));
        start.IsCompleted.ShouldBeFalse("it tries again");
        (await server.ExecAsync(["rm", "/store/filler"], Ct)).ExitCode.ShouldBe(0);
        await using var node = await start;

        await using var connection = new NatsConnection(new NatsOpts { Url = server.GetConnectionString() });
        var names = new List<string>();
        await foreach (var name in new NatsJSContext(connection).ListStreamNamesAsync(cancellationToken: Ct))
        {
            names.Add(name);
        }

        names.Order(StringComparer.Ordinal).ShouldBe(["WP_AUT", "WP_CFG", "WP_LOG", "WP_SYS"]);
    }
}
