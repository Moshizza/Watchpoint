using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Cluster.Internal.Kv;
using Watchpoint.Cluster.Internal.Ownership;
using Watchpoint.Cluster.Tests.Support;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Time;
using Watchpoint.Pipeline;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.Cluster.Tests;

/// <summary>The module registration and the runtime on a real JetStream server (spec CLU §3, §12; CLU-U-031, CLU-U-035).</summary>
[Trait("layer", "U")]
[Trait("spec", "CLU")]
public sealed class ClusterModuleTests(NatsFixture nats)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CLU_U_035_Without_Cluster_Enabled_the_node_keeps_single_node_ownership()
    {
        await using var sp = Build(Configuration(), "nats://127.0.0.1:1");

        sp.GetService<IClusterLifecycle>().ShouldBeNull();
        sp.GetRequiredService<IWorkOwnership>().ShouldBeOfType<SingleNodeWorkOwnership>();
        sp.GetRequiredService<ILeaseGate>().ShouldBeOfType<AlwaysHeldLeaseGate>();
        sp.GetServices<IApiWriteGate>().ShouldBeEmpty();
        var cluster = await InvokeAsync(sp, ClusterEndpoints.GetCluster);
        cluster.GetProperty("enabled").GetBoolean().ShouldBeFalse();
        cluster.GetProperty("hasQuorum").GetBoolean().ShouldBeTrue();
        (await InvokeAsync(sp, c => ClusterEndpoints.ListLeases(c, null))).GetProperty("items").GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public void CLU_U_035_Cluster_settings_out_of_range_are_refused()
    {
        var configuration = Configuration(("Cluster:Enabled", "true"), ("Cluster:LeaseTtl", "00:00:03"));

        Should.Throw<InvalidOperationException>(() => Build(configuration, "nats://127.0.0.1:1")).Message.ShouldContain("LeaseTtl");
    }

    [Fact]
    public async Task CLU_U_031_A_single_clustered_node_takes_every_partition_and_hands_them_back_when_it_stops()
    {
        var url = await nats.UrlAsync(Ct);
        var prefix = "t" + Guid.NewGuid().ToString("N")[..8] + "_";
        var configuration = Configuration(
            ("Cluster:Enabled", "true"), ("Cluster:Replicas", "1"), ("Cluster:BucketPrefix", prefix),
            ("Cluster:SettleDelay", "00:00:00"), ("Cluster:TakeoverGrace", "00:00:00"), ("Cluster:RenewInterval", "00:00:00.200"),
            ("Cluster:HeartbeatInterval", "00:00:00.200"), ("Cluster:UnreachableAfter", "00:00:01"), ("Cluster:QuorumLossTimeout", "00:00:05"));
        await using var sp = Build(configuration, url);
        var ownership = sp.GetRequiredService<IWorkOwnership>();
        ownership.ShouldBeOfType<OwnershipService>();
        sp.GetRequiredService<ILeaseGate>().ShouldBeOfType<Internal.Leases.ClusterLeaseGate>();
        var cluster = sp.GetRequiredService<IClusterLifecycle>();

        await cluster.StartAsync(Ct);
        await Eventually.UntilAsync(() => Enumerable.Range(0, Partitioning.PartitionCount).All(ownership.OwnsPartition),
            because: "the only member owns every partition", timeout: TimeSpan.FromSeconds(20), ct: Ct);
        var membership = sp.GetRequiredService<IClusterMembership>();
        membership.HasQuorum.ShouldBeTrue();
        membership.Members.ShouldHaveSingleItem().State.ShouldBe(NodeState.Active);
        ownership.PartitionFence(0).ShouldNotBeNull();
        sp.GetRequiredService<IApiWriteGate>().Refusal.ShouldBeNull();
        var overview = await InvokeAsync(sp, ClusterEndpoints.GetCluster);
        overview.GetProperty("enabled").GetBoolean().ShouldBeTrue();
        overview.GetProperty("state").GetString().ShouldBe("active");
        overview.GetProperty("members").GetArrayLength().ShouldBe(1);
        var mine = overview.GetProperty("leases").GetProperty("byNode").EnumerateArray().ShouldHaveSingleItem();
        mine.GetProperty("node").GetGuid().ShouldBe(membership.Self.Value);
        mine.GetProperty("partitions").GetInt32().ShouldBe(Partitioning.PartitionCount);
        var leases = await InvokeAsync(sp, c => ClusterEndpoints.ListLeases(c, "partition.1"));
        leases.GetProperty("items").EnumerateArray().Select(l => l.GetProperty("key").GetString())
            .ShouldBe(["partition.1", .. Enumerable.Range(10, 10).Select(p => "partition." + p)]);

        await cluster.StopAsync(Ct);
        Enumerable.Range(0, Partitioning.PartitionCount).Any(ownership.OwnsPartition).ShouldBeFalse();
        var bucket = await JetStreamClusterKv.OpenAsync(nats.Connection, prefix + "leases", replicas: 1, Ct);
        (await bucket.GetAsync(LeaseKey.Partition(0).Value, Ct))!.Deleted.ShouldBeTrue("released, not left to expire");
    }

    [Fact]
    public async Task CLU_U_118_Each_member_says_whether_it_may_be_stopped_from_what_was_last_read_of_the_copies()
    {
        var url = await nats.UrlAsync(Ct);
        var configuration = Configuration(
            ("Cluster:Enabled", "true"), ("Cluster:Replicas", "1"), ("Cluster:BucketPrefix", "t" + Guid.NewGuid().ToString("N")[..8] + "_"),
            ("Cluster:HeartbeatInterval", "00:00:00.200"), ("Cluster:UnreachableAfter", "00:00:01"), ("Cluster:QuorumLossTimeout", "00:00:05"));
        var copies = new FakeCopies();
        await using var sp = Build(configuration, url, s => s.AddSingleton<IEventLogCopies>(copies));
        var cluster = sp.GetRequiredService<IClusterLifecycle>();
        await cluster.StartAsync(Ct);
        var membership = sp.GetRequiredService<IClusterMembership>();
        await Eventually.UntilAsync(() => membership.Members.Count == 1, because: "it sees itself", timeout: TimeSpan.FromSeconds(20), ct: Ct);

        (await StopAsync(sp)).ShouldBe("""{"safe":false,"reason":"unknown"}""", "nothing was counted yet");
        var self = membership.Self.Value;
        copies.Latest = new LogCopies(3, ["a", "b", "c"], new Dictionary<Guid, string> { [self] = "a" }, [new LogCopy("LOG", 3, ["a"])]);
        (await StopAsync(sp)).ShouldBe("""{"safe":false,"reason":"copiesIncomplete"}""");
        copies.Latest = copies.Latest with { Copies = [new LogCopy("LOG", 3, ["a", "b", "c"])] };
        (await StopAsync(sp)).ShouldBe("""{"safe":true,"reason":null}""");
        await cluster.StopAsync(Ct);
    }

    [Fact]
    public async Task CLU_U_124_Without_a_leader_of_the_event_log_the_node_does_not_say_that_it_has_a_majority()
    {
        var url = await nats.UrlAsync(Ct);
        var configuration = Configuration(
            ("Cluster:Enabled", "true"), ("Cluster:Replicas", "1"), ("Cluster:BucketPrefix", "t" + Guid.NewGuid().ToString("N")[..8] + "_"),
            ("Cluster:HeartbeatInterval", "00:00:00.200"), ("Cluster:UnreachableAfter", "00:00:01"), ("Cluster:QuorumLossTimeout", "00:00:05"));
        var leader = new FakeLeader();
        await using var sp = Build(configuration, url, s => s.AddSingleton<IEventLogLeader>(leader));
        var cluster = sp.GetRequiredService<IClusterLifecycle>();
        await cluster.StartAsync(Ct);
        await Eventually.UntilAsync(() => sp.GetRequiredService<IClusterMembership>().Members is [{ State: NodeState.Active }], because: "it is active", timeout: TimeSpan.FromSeconds(20), ct: Ct);
        async Task<(bool Quorum, string? State, DateTimeOffset? Since)> ReadAsync()
        {
            var answer = await InvokeAsync(sp, ClusterEndpoints.GetCluster);
            var since = answer.GetProperty("noLogLeaderSince");
            return (answer.GetProperty("hasQuorum").GetBoolean(), answer.GetProperty("state").GetString(), since.ValueKind == JsonValueKind.Null ? null : since.GetDateTimeOffset());
        }

        (await ReadAsync()).ShouldBe((true, "active", null));
        leader.MissingSince = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        (await ReadAsync()).ShouldBe((false, "active", leader.MissingSince), "what works goes on: it is not isolated");
        sp.GetRequiredService<IApiWriteGate>().Refusal.ShouldBeNull();
        await cluster.StopAsync(Ct);
    }

    private sealed class FakeLeader : IEventLogLeader
    {
        public DateTimeOffset? MissingSince { get; set; }
    }

    private static async Task<string> StopAsync(IServiceProvider services) =>
        (await InvokeAsync(services, ClusterEndpoints.GetCluster)).GetProperty("members").EnumerateArray().Single().GetProperty("stop").GetRawText();

    private sealed class FakeCopies : IEventLogCopies
    {
        public LogCopies? Latest { get; set; }
    }

    private static async Task<JsonElement> InvokeAsync(IServiceProvider services, Func<HttpContext, IResult> handler)
    {
        var context = new DefaultHttpContext { RequestServices = services };
        context.Response.Body = new MemoryStream();
        await handler(context).ExecuteAsync(context);
        context.Response.StatusCode.ShouldBe(StatusCodes.Status200OK);
        context.Response.Body.Position = 0;
        using var document = await JsonDocument.ParseAsync(context.Response.Body);
        return document.RootElement.Clone();
    }

    private static IConfiguration Configuration(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    private static ServiceProvider Build(IConfiguration configuration, string url, Action<IServiceCollection>? add = null)
    {
        var services = new ServiceCollection();
        add?.Invoke(services);
        services.AddLogging();
        services.AddSingleton(new EventLogEndpoint(url, null));
        services.AddWatchpointPipeline(configuration);
        var node = new ClusterNodeOptions(NodeId.New(), "node-1", Enum.GetValues<NodeRole>().ToHashSet(), "1.0.0", [], Guid.CreateVersion7());
        services.AddWatchpointCluster(configuration, node);
        return services.BuildServiceProvider();
    }
}
