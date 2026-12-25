using System.Diagnostics;
using NATS.Client.Core;
using NATS.Client.JetStream;
using Shouldly;
using Watchpoint.Integration.Simulator.Engine;
using Watchpoint.IntegrationTests.Host;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.ContractTests.Cluster;

/// <summary>Complete nodes that die (spec CLU §7, §13).</summary>
[Trait("layer", "I")]
[Trait("spec", "CLU")]
[Collection(SerialHostProcesses.Name)]
public sealed class NodeFailoverTests(PostgresContainerFixture postgres)
{
    /// <summary>The target of a failover (CLU §7).</summary>
    private static readonly TimeSpan _failover = TimeSpan.FromSeconds(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CLU_I_007_A_node_that_dies_under_load_loses_no_event_and_doubles_no_command()
    {
        await using var site = await ClusterSite.StartAsync(postgres, "i007", new SimulatorSettings(Profile: SiteProfile.Custom, Doors: 990, Activity: SiteActivity.Calm));
        var a = await site.StartNodeAsync("a", 0);
        await ClusterSite.TakenOverAsync(a, TimeSpan.FromSeconds(60));
        var b = await site.StartNodeAsync("b", 1);
        var devices = await DevicesAsync(b, 2000);

        await using var load = new SiteLoad(site, devices);
        load.StartEvents(200);
        load.StartCommands(() => b, 5);
        await load.EventsAsync(2000);

        List<DateTimeOffset> deaths = [];
        await KillAsync(a, deaths);
        var took = await ClusterSite.TakenOverAsync(b, TimeSpan.FromSeconds(90));
        await load.EventsAsync(1000);
        await load.StopAsync();

        TestContext.Current.TestOutputHelper!.WriteLine($"took over in {took}; {load.Events.Values.Sum()} events, {load.Commands.Count} commands, {load.Unsure.Count} asked again");
        (await load.CheckAsync(deaths, TimeSpan.FromSeconds(60))).ShouldBeEmpty();
        took.ShouldBeLessThan(_failover);
    }

    [Fact]
    public async Task CLU_I_015_Five_failovers_back_and_forth_leave_nothing_behind()
    {
        await using var site = await ClusterSite.StartAsync(postgres, "i015", new SimulatorSettings(Profile: SiteProfile.Custom, Doors: 40, Activity: SiteActivity.Calm));
        var runs = await site.StartNodeAsync("a", 0);
        await ClusterSite.TakenOverAsync(runs, TimeSpan.FromSeconds(60));
        var waits = await site.StartNodeAsync("b", 1);
        var devices = await DevicesAsync(waits, 80);
        var leases = Keys(await waits.LeasesAsync());
        var consumers = await ConsumersAsync(site);

        await using var load = new SiteLoad(site, devices);
        var person = waits;
        load.StartEvents(20);
        load.StartCommands(() => Volatile.Read(ref person), 2);
        await load.EventsAsync(100);

        List<DateTimeOffset> deaths = [];
        List<TimeSpan> took = [];
        for (var i = 0; i < 5; i++)
        {
            await KillAsync(runs, deaths);
            took.Add(await ClusterSite.TakenOverAsync(waits, TimeSpan.FromSeconds(90)));
            var back = await site.StartNodeAsync(runs.Name, runs.Name == "a" ? 0 : 1, runs.Data);
            (runs, waits) = (waits, back);

            // The person is on the node that takes over next.
            Volatile.Write(ref person, waits);
        }

        await load.StopAsync();
        TestContext.Current.TestOutputHelper!.WriteLine($"took over in {string.Join(", ", took)}; {load.Events.Values.Sum()} events, {load.Commands.Count} commands, {load.Unsure.Count} asked again");
        (await load.CheckAsync(deaths, TimeSpan.FromSeconds(60))).ShouldBeEmpty();
        took.ShouldAllBe(t => t < _failover);

        // The same leases, all with the node that runs now, and nothing of the dead processes in the streams.
        var now = await waits.LeasesAsync();
        Keys(now).ShouldBe(leases);
        now.ShouldAllBe(l => l.Owner == runs.Id);
        (await waits.GetAsync("api/v1/cluster"))["members"]!.AsArray().Count.ShouldBe(2);
        var after = await ConsumersAsync(site);
        TestContext.Current.TestOutputHelper!.WriteLine($"{TimeProvider.System.GetUtcNow():T} before {string.Join("\n", consumers.Stay.Concat(consumers.End))}\nafter {string.Join("\n", after.Stay.Concat(after.End))}");
        after.Stay.ShouldBe(consumers.Stay);
    }

    private static async Task KillAsync(ClusterSite.Node node, List<DateTimeOffset> deaths)
    {
        await node.Host.KillHostOnlyAsync(Ct);
        deaths.Add(TimeProvider.System.GetUtcNow());
    }

    private static string[] Keys(IEnumerable<(string Key, Guid Owner, ulong Token)> leases) => [.. leases.Select(l => l.Key).Order(StringComparer.Ordinal)];

    private static async Task<Dictionary<string, Guid>> DevicesAsync(ClusterSite.Node node, int atLeast)
    {
        Dictionary<string, Guid> devices = [];
        await Eventually.UntilAsync(async () => (devices = await ClusterSite.DevicesAsync(node)).Count >= atLeast, TimeSpan.FromSeconds(60), $"{atLeast} devices on {node.Name}", TimeSpan.FromMilliseconds(500), Ct);
        return devices;
    }

    /// <summary>The consumers of all streams: those that stay for good, and those that end some time after their reader.</summary>
    private static async Task<(string[] Stay, string[] End)> ConsumersAsync(ClusterSite site)
    {
        await using var client = new NatsConnection(new NatsOpts { Url = site.Nats.Urls });
        var js = new NatsJSContext(client);
        List<(string Name, bool Ends)> found = [];
        await foreach (var stream in js.ListStreamsAsync(cancellationToken: Ct))
        {
            await foreach (var consumer in stream.ListConsumersAsync(cancellationToken: Ct))
            {
                var config = consumer.Info.Config;
                found.Add(($"{stream.Info.Config.Name}/{consumer.Info.Name} {config.InactiveThreshold} {config.DeliverPolicy} {config.OptStartSeq} {string.Join(',', config.FilterSubjects ?? [])} {consumer.Info.Created:T}", config.InactiveThreshold > TimeSpan.Zero));
            }
        }

        return ([.. found.Where(c => !c.Ends).Select(c => c.Name).Order(StringComparer.Ordinal)], [.. found.Where(c => c.Ends).Select(c => c.Name)]);
    }
}
