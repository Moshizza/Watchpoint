using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NATS.Client.Core;
using NATS.Client.JetStream;
using Shouldly;
using Watchpoint.IntegrationTests.Pipeline;
using Watchpoint.IntegrationTests.Storage;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal;
using Watchpoint.Testing.Async;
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

        var logs = new LogCollector();
        var start = StartAsync($"{nats.ClientUrl(0)},{nats.ClientUrl(1)}", options, logs);
        await RefusedAsync(start, logs);

        nats.Start(2);

        await using var node = await start.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        node.Services.GetService(typeof(IEventLogSetup)).ShouldBeOfType<Watchpoint.Pipeline.Internal.Nats.StreamProvisioner>().Ready.ShouldBeTrue();
    }

    /// <summary>
    /// Also pins the wording of <c>nats-server</c> that tells a lack of storage from a forming cluster: a size that fits
    /// not even at the floor fails as soon as it is read as a lack of storage.
    /// </summary>
    [Fact]
    public async Task PIP_I_021_A_cluster_without_room_reduces_the_stream_size_only_once_formed()
    {
        const long TooBig = 1L << 50;
        await using var nats = await NatsTestCluster.StartAsync(3, Ct);
        var urls = $"{nats.ClientUrl(0)},{nats.ClientUrl(1)}";
        for (var i = 0; i < nats.Size; i++)
        {
            nats.Kill(i);
        }

        nats.Start(0);
        nats.Start(1);

        // The answers name the missing server and the storage: the node waits, although not even the floor fits.
        var logs = new LogCollector();
        var start = StartAsync(urls, Options(TooBig, TooBig), logs);
        await RefusedAsync(start, logs);

        nats.Start(2);

        // Once the third one is there only the storage is named: the storage error, not "too few peers".
        var ex = await Should.ThrowAsync<PipelineException>(() => start.WaitAsync(TimeSpan.FromSeconds(90), Ct));
        ex.Error.Code.Value.ShouldBe("pipeline.stream.no_room");
        ex.Message.ShouldContain("cannot reserve");
        ex.Message.ShouldContain("raise max_file_store");

        // With room at the floor smaller sizes are tried until all fit together.
        await using var node = await PipelineNode.StartAsync(urls, Options(TooBig, 8 * Mb), Ct).WaitAsync(TimeSpan.FromSeconds(90), Ct);
        node.Logs.WithEventId(1604).ShouldNotBeEmpty();
    }

    /// <summary>
    /// The meta leader learns up to a second later what a server has reserved. Streams placed meanwhile reserved more than there is, and
    /// then the last one fitted at no size, for good (#461).
    /// </summary>
    [Fact]
    public async Task PIP_I_025_Streams_of_a_cluster_never_reserve_more_than_there_is()
    {
        await using var nats = await NatsTestCluster.StartAsync(3, Ct);
        await nats.ReportStorageAsync(Ct);

        await using var node = await PipelineNode.StartAsync(nats.Urls, Options(1L << 50, 8 * Mb), Ct).WaitAsync(TimeSpan.FromSeconds(90), Ct);

        for (var i = 0; i < nats.Size; i++)
        {
            var (reserved, max) = await nats.StorageAsync(i, Ct);
            reserved.ShouldBeInRange(1, max, $"server {i}");
        }
    }

    /// <summary>The default sizes on a server with little room (#865): before, the last stream found none at 4 GB.</summary>
    [Theory]
    [InlineData(1, 4)]
    [InlineData(1, 8)]
    [InlineData(1, 15)]
    [InlineData(1, 50)]
    [InlineData(3, 4)]
    public async Task PIP_I_036_The_streams_share_what_a_server_has(int servers, int limitGb)
    {
        await using var nats = await NatsTestCluster.StartAsync(servers, Ct, maxFileStore: limitGb * 1024 * Mb);
        var options = new PipelineOptions { Replicas = servers, AllowInsecureRemote = true };

        // Two nodes that start at once make one plan.
        var nodes = await Task.WhenAll(PipelineNode.StartAsync(nats.Urls, options, Ct), PipelineNode.StartAsync(nats.Urls, options, Ct)).WaitAsync(TimeSpan.FromSeconds(90), Ct);
        await using var first = nodes[0];
        await using var second = nodes[1];

        await using var connection = new NatsConnection(new NatsOpts { Url = nats.Urls });
        var sizes = new Dictionary<string, long>();
        await foreach (var stream in new NatsJSContext(connection).ListStreamsAsync(cancellationToken: Ct))
        {
            sizes[stream.Info.Config.Name!] = stream.Info.Config.MaxBytes / Mb;
        }

        sizes.Keys.Order().ShouldBe(["WP_AUT", "WP_CFG", "WP_LOG", "WP_SYS"]);
        sizes.Values.Sum().ShouldBeLessThanOrEqualTo(limitGb * 1024);
        sizes["WP_LOG"].ShouldBe(limitGb switch { 4 => 960, 8 => 2560, 15 => 10240, _ => 20480 });
    }

    [Fact]
    public async Task PIP_I_037_A_server_without_room_for_all_streams_gets_none()
    {
        await using var nats = await NatsTestCluster.StartAsync(1, Ct, maxFileStore: 200 * Mb);

        var ex = await Should.ThrowAsync<PipelineException>(() => PipelineNode.StartAsync(nats.Urls, new PipelineOptions { AllowInsecureRemote = true }, Ct));

        ex.Error.Code.Value.ShouldBe("pipeline.stream.no_room");
        await using var connection = new NatsConnection(new NatsOpts { Url = nats.Urls });
        await foreach (var stream in new NatsJSContext(connection).ListStreamsAsync(cancellationToken: Ct))
        {
            Assert.Fail(stream.Info.Config.Name + " was made");
        }
    }

    /// <summary>Starts a node whose log entries can be read while it starts.</summary>
    private static Task<PipelineNode> StartAsync(string urls, PipelineOptions options, LogCollector logs) =>
        PipelineNode.StartAsync(urls, options, Ct, services => services.AddLogging(b => b.AddProvider(logs)));

    /// <summary>
    /// Waits for the first refused placement. It comes once the meta leader is elected, which takes a few seconds after
    /// a restart; until then the requests stay unanswered and the node reports the log as unavailable.
    /// </summary>
    private static async Task RefusedAsync(Task<PipelineNode> start, LogCollector logs)
    {
        await Eventually.UntilAsync(
            () => start.IsCompleted || logs.WithEventId(1616).Any(),
            timeout: TimeSpan.FromSeconds(60),
            because: "the meta leader refuses to place the stream",
            ct: Ct);
        start.IsCompleted.ShouldBeFalse(start.Exception?.InnerException?.ToString());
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
