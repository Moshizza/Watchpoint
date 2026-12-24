using NATS.Client.JetStream.Models;
using Shouldly;
using Watchpoint.Pipeline.Internal.Nats;
using Xunit;

namespace Watchpoint.Pipeline.Tests;

/// <summary>Which server's view of a stream the replays trust (spec PIP §5.4).</summary>
[Trait("layer", "U")]
[Trait("spec", "PIP")]
public sealed class StreamLeaderTests
{
    [Theory]
    [InlineData("n0", new[] { 0.5, 0.5 }, true, "a healthy leader")]
    [InlineData("n0", new[] { 0.5, 600.0 }, true, "one of three servers is down")]
    [InlineData("n0", new[] { 4.0, 600.0 }, false, "a former leader that was cut off")]
    [InlineData("", new[] { 0.5, 0.5, 0.5 }, false, "no leader")]
    [InlineData(null, new[] { 0.5, 0.5, 0.5 }, false, "no leader")]
    [InlineData("n0", new double[0], true, "one replica")]
    public void PIP_U_067_Only_a_leader_in_contact_with_the_majority_counts(string? leader, double[] silentSeconds, bool expected, string because)
    {
        var cluster = new ClusterInfo
        {
            Leader = leader,
            Replicas = [.. silentSeconds.Select((s, i) => new PeerInfo { Name = "n" + (i + 1), Active = TimeSpan.FromSeconds(s) })],
        };
        NatsLogBroker.IsFromLeader(cluster).ShouldBe(expected, because);
    }

    [Fact]
    public void PIP_U_067_A_server_without_a_cluster_is_its_own_leader() => NatsLogBroker.IsFromLeader(null).ShouldBeTrue();
}
