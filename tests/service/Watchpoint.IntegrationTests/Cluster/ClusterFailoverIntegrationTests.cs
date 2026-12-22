using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Cluster.Contracts;
using Watchpoint.IntegrationTests.Storage;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.IntegrationTests.Cluster;

/// <summary>
/// Network partitions on three real <c>nats-server</c> processes whose routes go through cuttable links (spec CLU §8,
/// CLU-I-008, CLU-I-009): nodes A and B on servers 0 and 1, server 2 is the witness.
/// </summary>
[Trait("layer", "I")]
[Trait("spec", "CLU")]
[Collection(SerialTiming.Name)]
public sealed class ClusterFailoverIntegrationTests
{
    private const long Mb = 1024 * 1024;
    private const int Witness = 2;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CLU_I_008_A_cut_from_B_and_the_witness_isolates_B_takes_over_and_A_rejoins_without_conflicts()
    {
        await using var nats = await NatsTestCluster.StartAsync(3, Ct, partitionable: true);
        var (settings, pipeline) = Setup();
        await using var a = await ClusterTestNode.StartAsync(nats.ClientUrl(0), settings, pipeline, Ct, provisionStreams: true);
        await using var b = await ClusterTestNode.StartAsync(nats.ClientUrl(1), settings, pipeline, Ct);
        await Eventually.UntilAsync(() => a.OwnedPartitions.Count + b.OwnedPartitions.Count == Partitioning.PartitionCount,
            timeout: TimeSpan.FromSeconds(30), because: "every partition gets an owner", ct: Ct);
        var ofA = a.OwnedPartitions.ToList();
        ofA.ShouldNotBeEmpty();
        var leasesOfB = b.Services.GetRequiredService<ILeaseManager>();
        var tokensBefore = ofA.ToDictionary(p => p, p => a.Ownership.PartitionFence(p)!.Value);

        nats.Isolate(0);

        // A has no JetStream majority: it isolates and stops everything; B (with the witness) takes A's partitions after expiry.
        await SampleUntilAsync(a, b, () => b.OwnedPartitions.Count == Partitioning.PartitionCount, TimeSpan.FromSeconds(60), "B owns every partition");
        a.Membership.HasQuorum.ShouldBeFalse();
        a.OwnedPartitions.ShouldBeEmpty();
        a.Logs.WithEventId(3502).ShouldNotBeEmpty("A logged its isolation");
        foreach (var p in ofA)
        {
            b.Ownership.PartitionFence(p)!.Value.ShouldBeGreaterThan(tokensBefore[p], $"partition {p} has a newer token on B");
        }

        await Eventually.UntilAsync(() => b.Logs.WithEventId(3520).Any(), timeout: TimeSpan.FromSeconds(10), because: "B reports the failover", ct: Ct);
        TestContext.Current.SendDiagnosticMessage($"CLU-I-008: {b.Logs.WithEventId(3520).First().RenderedMessage}");

        // Heal: A regains its quorum and takes nothing B holds (no rebalancing before T9.03).
        nats.Isolate(0, cut: false);
        await SampleUntilAsync(a, b, () => a.Membership.HasQuorum, TimeSpan.FromSeconds(60), "A regains its quorum");
        await SampleForAsync(a, b, TimeSpan.FromSeconds(8));
        a.OwnedPartitions.ShouldBeEmpty();
        b.OwnedPartitions.Count.ShouldBe(Partitioning.PartitionCount);
        foreach (var lease in leasesOfB.List(LeaseKey.PartitionPrefix))
        {
            lease.Owner.ShouldBe(b.Id);
        }
    }

    [Fact]
    public async Task CLU_I_009_A_and_B_cut_from_each_other_but_not_from_the_witness_never_own_a_lease_twice()
    {
        await using var nats = await NatsTestCluster.StartAsync(3, Ct, partitionable: true);
        var (settings, pipeline) = Setup();
        await using var a = await ClusterTestNode.StartAsync(nats.ClientUrl(0), settings, pipeline, Ct, provisionStreams: true);
        await using var b = await ClusterTestNode.StartAsync(nats.ClientUrl(1), settings, pipeline, Ct);
        await Eventually.UntilAsync(() => a.OwnedPartitions.Count + b.OwnedPartitions.Count == Partitioning.PartitionCount,
            timeout: TimeSpan.FromSeconds(30), because: "every partition gets an owner", ct: Ct);

        nats.Partition(0, 1);

        // Whatever the Raft leaders do meanwhile (a node may lose its writes and isolate), one owner per lease at every moment.
        await SampleForAsync(a, b, TimeSpan.FromSeconds(40));
        TestContext.Current.SendDiagnosticMessage(
            $"CLU-I-009 during the cut: A owns {a.OwnedPartitions.Count} (quorum {a.Membership.HasQuorum}), B owns {b.OwnedPartitions.Count} (quorum {b.Membership.HasQuorum}).");

        nats.Partition(0, 1, cut: false);
        await SampleUntilAsync(a, b, () => a.OwnedPartitions.Count + b.OwnedPartitions.Count == Partitioning.PartitionCount && a.Membership.HasQuorum && b.Membership.HasQuorum,
            TimeSpan.FromSeconds(60), "every partition has an owner again");
        a.OwnedPartitions.Overlaps(b.OwnedPartitions).ShouldBeFalse();
    }

    /// <summary>Samples both nodes every 100 ms until the condition holds: at no sample does a partition have two owners.</summary>
    private static async Task SampleUntilAsync(ClusterTestNode a, ClusterTestNode b, Func<bool> condition, TimeSpan timeout, string because)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            var both = a.OwnedPartitions.Intersect(b.OwnedPartitions).ToList();
            both.ShouldBeEmpty($"partitions owned by both nodes at {DateTime.UtcNow:HH:mm:ss.fff}");
            if (condition())
            {
                return;
            }

            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Not reached in {timeout}: {because}.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), TimeProvider.System, Ct);
        }
    }

    /// <summary>Samples both nodes for a while: at no sample does a partition have two owners.</summary>
    private static async Task SampleForAsync(ClusterTestNode a, ClusterTestNode b, TimeSpan duration)
    {
        var until = DateTime.UtcNow + duration;
        await SampleUntilAsync(a, b, () => DateTime.UtcNow >= until, duration + TimeSpan.FromSeconds(5), "sampling");
    }

    private static (Dictionary<string, string?> Settings, PipelineOptions Pipeline) Setup()
    {
        var id = Guid.NewGuid().ToString("N")[..8];
        var pipeline = new PipelineOptions
        {
            SubjectPrefix = "t" + id,
            StreamPrefix = "T" + id + "_",
            Replicas = 3,
            MaxBytes = 64 * Mb,
            GlobalMaxBytes = 16 * Mb,
            MinStreamBytes = 8 * Mb,
            AllowInsecureRemote = true,
        };
        return (ClusterTestNode.Settings("t" + id + "_"), pipeline);
    }
}
