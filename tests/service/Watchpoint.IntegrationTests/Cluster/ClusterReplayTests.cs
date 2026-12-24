using Shouldly;
using Watchpoint.IntegrationTests.Pipeline;
using Watchpoint.IntegrationTests.Storage;
using Watchpoint.Pipeline.Internal;
using Xunit;

namespace Watchpoint.IntegrationTests.Cluster;

/// <summary>Replays on a cluster of which one server is behind (spec PIP §5.4).</summary>
[Trait("layer", "I")]
[Trait("spec", "PIP")]
[Collection(SerialTiming.Name)]
public sealed class ClusterReplayTests
{
    private const long Mb = 1024 * 1024;
    private const int Rounds = 3;
    private const int Records = 1_000;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// JetStream may place the consumer of a replay on the server that has just come back: its copy of the stream ends before
    /// the records the others stored meanwhile, and it says that nothing is pending (#419).
    /// </summary>
    [Fact]
    public async Task PIP_I_024_A_replay_is_complete_while_a_server_that_came_back_catches_up()
    {
        await using var nats = await NatsTestCluster.StartAsync(3, Ct, partitionable: true);
        var options = new PipelineOptions
        {
            Replicas = 3,
            MaxBytes = 64 * Mb,
            GlobalMaxBytes = 16 * Mb,
            MinStreamBytes = 8 * Mb,
            AllowInsecureRemote = true,
        };
        await using var node = await PipelineNode.StartAsync($"{nats.ClientUrl(0)},{nats.ClientUrl(1)}", options, Ct);
        var device = PipelineNode.DeviceIn(5);
        var incomplete = new List<string>();
        var replays = 0;
        for (var round = 0; round < Rounds; round++)
        {
            nats.Isolate(2);
            var sequences = await node.Writer.AppendAsync([.. Enumerable.Range(0, Records).Select(n => node.Envelope(device, n))], Ct);
            nats.Isolate(2, cut: false);

            // One replay after the other, from before the server is back until it has caught up.
            var healed = TimeProvider.System.GetTimestamp();
            while (TimeProvider.System.GetElapsedTime(healed) < TimeSpan.FromSeconds(6))
            {
                var count = await node.Reader.ReadPartitionAsync(5, sequences[0], Ct).CountAsync(Ct);
                replays++;
                if (count != Records)
                {
                    incomplete.Add($"{count} after {TimeProvider.System.GetElapsedTime(healed).TotalSeconds:0.0} s");
                }
            }
        }

        incomplete.ShouldBeEmpty($"{replays} replays of {Records} records");
    }
}
