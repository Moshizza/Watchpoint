using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Watchpoint.IntegrationTests.Pipeline;
using Watchpoint.IntegrationTests.Storage;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal;
using Watchpoint.Testing.Logging;
using Xunit;

namespace Watchpoint.IntegrationTests.Cluster;

/// <summary>Stream provisioning while the NATS cluster is still forming (spec PIP §5.1, CLU §5).</summary>
[Trait("layer", "I")]
[Trait("spec", "PIP")]
[Collection(SerialTiming.Name)]
public sealed class ClusterStreamStartupTests
{
    private const long Mb = 1024 * 1024;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PIP_I_020_Start_up_waits_while_the_cluster_is_still_forming()
    {
        await using var nats = await NatsTestCluster.StartAsync(3, Ct);

        // Two of the three servers come back: JetStream has a meta leader, but it cannot place an R3 stream.
        for (var i = 0; i < nats.Size; i++)
        {
            nats.Kill(i);
        }

        nats.Start(0);
        nats.Start(1);
        var options = new PipelineOptions
        {
            Replicas = 3,
            MaxBytes = 64 * Mb,
            GlobalMaxBytes = 16 * Mb,
            MinStreamBytes = 8 * Mb,
            AllowInsecureRemote = true,
        };

        var start = PipelineNode.StartAsync($"{nats.ClientUrl(0)},{nats.ClientUrl(1)}", options, Ct);

        // Long enough for the meta leader to be elected and to refuse the placement.
        var third = Task.Delay(TimeSpan.FromSeconds(10), TimeProvider.System, Ct);
        (await Task.WhenAny(start, third)).ShouldBe(third, start.Exception?.InnerException?.ToString());

        nats.Start(2);

        await using var node = await start.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        node.Services.GetService(typeof(IEventLogSetup)).ShouldBeOfType<Watchpoint.Pipeline.Internal.Nats.StreamProvisioner>().Ready.ShouldBeTrue();
        node.Logs.WithEventId(1616).ShouldNotBeEmpty();
    }

    /// <summary>
    /// Also pins the wording of <c>nats-server</c> that tells a lack of storage from a forming cluster.
    /// </summary>
    [Fact]
    public async Task PIP_I_021_A_cluster_without_room_reduces_the_stream_size_only_once_formed()
    {
        const long TooBig = 1L << 50;
        await using var nats = await NatsTestCluster.StartAsync(3, Ct);
        var urls = $"{nats.ClientUrl(0)},{nats.ClientUrl(1)}";

        // Not even the floor fits: the storage error, at once.
        var ex = await Should.ThrowAsync<PipelineException>(() => PipelineNode.StartAsync(urls, Options(TooBig, TooBig), Ct)
            .WaitAsync(TimeSpan.FromSeconds(60), Ct));
        ex.Error.Code.Value.ShouldBe("pipeline.stream.incompatible");
        ex.Message.ShouldContain("cannot reserve");

        for (var i = 0; i < nats.Size; i++)
        {
            nats.Kill(i);
        }

        nats.Start(0);
        nats.Start(1);

        // The answers now name the missing server and the storage: the size is kept while the third one is away.
        var logs = new LogCollector();
        var start = PipelineNode.StartAsync(urls, Options(TooBig, 8 * Mb), Ct, services => services.AddLogging(b => b.AddProvider(logs)));
        var third = Task.Delay(TimeSpan.FromSeconds(10), TimeProvider.System, Ct);
        (await Task.WhenAny(start, third)).ShouldBe(third, start.Exception?.InnerException?.ToString());
        logs.WithEventId(1616).ShouldNotBeEmpty();
        logs.WithEventId(1604).ShouldBeEmpty();

        nats.Start(2);

        await using var node = await start.WaitAsync(TimeSpan.FromSeconds(90), Ct);
        node.Logs.WithEventId(1604).ShouldNotBeEmpty();
    }

    private static PipelineOptions Options(long maxBytes, long minStreamBytes) => new()
    {
        Replicas = 3,
        MaxBytes = maxBytes,
        GlobalMaxBytes = maxBytes,
        MinStreamBytes = minStreamBytes,
        AllowInsecureRemote = true,
    };
}
