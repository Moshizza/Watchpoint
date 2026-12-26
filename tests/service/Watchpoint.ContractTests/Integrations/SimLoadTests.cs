using Shouldly;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Kernel.Paging;
using Watchpoint.Registry.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.ContractTests.Integrations;

/// <summary>C-SIM §11, SIM-I-005: a throughput measurement, so it runs alone, after the parallel tests. Three other nodes on the
/// same CI runner took enough CPU to push it under its limit.</summary>
[Trait("spec", "C-SIM")]
[Collection(SerialLoad.Name)]
public sealed class SimLoadTests(PostgresContainerFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SIM_I_005_Stress_profile_sustains_load()
    {
        await using var node = await ContractNode.StartAsync(postgres, nameof(SIM_I_005_Stress_profile_sustains_load), Ct,
            new ContractNodeOptions { Seed = false });
        var manager = node.Get<IConnectionManager>();

        // Stress is the same load at any time (C-SIM §6.2): this does not depend on when it runs.
        var connection = await Simulators.ConnectAsync(node,
            """{ "mode": "embedded", "profile": "campus", "activity": "stress" }""");

        // Campus (C-SIM §4): 400 doors + 400 readers + 40 areas + 400 zones + 100/100/50 IO = 1,490 devices. The
        // import after connect can still be catching up on the first devices' reports; "sustains load" (SIM-I-005)
        // means steady state, so the 60 s clock starts once the whole site has actually arrived, not mid-import.
        var registry = node.Get<IRegistryReader>();
        await Eventually.UntilAsync(() =>
        {
            var servers = registry.GetServersOfConnection(connection);
            return registry.QueryDevices(new DeviceQuery(Servers: [.. servers.Select(s => s.Id)]), new PageRequest(2000)).Items.Count >= 1490;
        }, TestTimeouts.Container, "the whole campus site is imported", ct: Ct);

        var before = manager.GetStatus(connection).Counters;
        var start = DateTimeOffset.UtcNow;
        await Task.Delay(TimeSpan.FromSeconds(60), TimeProvider.System, Ct);
        var elapsed = DateTimeOffset.UtcNow - start;
        var after = manager.GetStatus(connection).Counters;

        after.ObservationsRejected.ShouldBe(before.ObservationsRejected, "no rejected observations under load: " + node.Problems());
        var accepted = after.ObservationsAccepted - before.ObservationsAccepted;
        var throughput = accepted / elapsed.TotalSeconds;

        // PIP-I-010's own benchmark is a generic pipeline target (≥5,000/s indicative, fails below 1,000/s); this test
        // asks the same question of the simulator's own stress profile, with margin for a loaded CI runner.
        throughput.ShouldBeGreaterThanOrEqualTo(500, $"accepted {accepted} observations in {elapsed.TotalSeconds:0.0} s ({throughput:0} /s)");
    }
}

/// <summary>Classes that measure throughput run one at a time, after the parallel tests (TST §8).</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SerialLoad
{
    public const string Name = "Serial load";
}
