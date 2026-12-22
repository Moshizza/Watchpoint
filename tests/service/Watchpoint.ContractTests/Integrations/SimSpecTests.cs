using Shouldly;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Registry.Contracts;
using Watchpoint.State.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.ContractTests.Integrations;

/// <summary>C-SIM's own spec tests (§11) that need the real integration runtime, registry and state (T1.17b):
/// SIM-I-001 and SIM-I-005. SIM-I-002…SIM-I-004 and the renumbered SIM-I-006 need only the connector and
/// <c>wpsim</c>, so they live in <c>Watchpoint.Integration.Simulator.Tests</c> instead.</summary>
[Trait("spec", "C-SIM")]
public sealed class SimSpecTests(PostgresContainerFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SIM_I_001_Embedded_connection_end_to_end_through_IRT()
    {
        await using var node = await ContractNode.StartAsync(postgres, nameof(SIM_I_001_Embedded_connection_end_to_end_through_IRT), Ct,
            new ContractNodeOptions { Seed = false });
        var manager = node.Get<IConnectionManager>();
        var registry = node.Get<IRegistryReader>();

        var connection = await Simulators.ConnectAsync(node, """{ "mode": "embedded", "profile": "office", "seed": 1 }""");
        manager.GetStatus(connection).State.ShouldBe(ConnectionState.Connected);

        var servers = registry.GetServersOfConnection(connection);
        var devices = registry.QueryDevices(new DeviceQuery(Servers: [.. servers.Select(s => s.Id)]), new PageRequest(500)).Items;

        // Office profile (C-SIM §4): 20 doors + 20 readers + 2 areas + 10 zones, plus its IO (4 inputs + 4 outputs + 2 analogs).
        devices.Count(d => d.Type.Id.Value == "ac.door").ShouldBe(20);
        devices.Count(d => d.Type.Id.Value == "ac.reader").ShouldBe(20);
        devices.Count(d => d.Type.Id.Value == "intrusion.area").ShouldBe(2);
        devices.Count(d => d.Type.Id.Value == "intrusion.zone").ShouldBe(10);
        devices.Count(d => d.Type.Id.Value is "ac.door" or "ac.reader" or "intrusion.area" or "intrusion.zone").ShouldBe(52);
        devices.Count(d => d.Type.Id.Value is "generic.binary-input" or "generic.binary-output" or "generic.analog-input").ShouldBe(4 + 4 + 2);

        // States flow: every door gets a position from the simulator through the pipeline into STA.
        var states = node.Get<IStateReader>();
        var doors = devices.Where(d => d.Type.Id.Value == "ac.door").ToList();
        await Eventually.UntilAsync(
            () => doors.All(d => states.Get(d.Id.Value) is { IsSuccess: true } s
                && s.Value.Properties.TryGetValue(PropertyPath.FromTrusted("doorPosition.position"), out var p) && p.Value is not null),
            TestTimeouts.Container, "every door has a position in STA", ct: Ct);
        doors.ShouldAllBe(d => !states.Get(d.Id.Value).Value.ServerUnavailable);
        manager.GetStatus(connection).Counters.ObservationsAccepted.ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task SIM_I_005_Stress_profile_sustains_load()
    {
        await using var node = await ContractNode.StartAsync(postgres, nameof(SIM_I_005_Stress_profile_sustains_load), Ct,
            new ContractNodeOptions { Seed = false });
        var manager = node.Get<IConnectionManager>();

        // Business hours (C-SIM §6.2) are weekday 08:00-18:00 local, or the engine runs at 1/10th rate: the test picks
        // whichever fixed UTC-offset zone makes "now" fall there, so this does not depend on when it happens to run.
        var timeZone = BusinessHourTimeZoneId(DateTimeOffset.UtcNow);
        var connection = await Simulators.ConnectAsync(node,
            $$"""{ "mode": "embedded", "profile": "campus", "activity": "stress", "timeZone": "{{timeZone}}" }""");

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

    /// <summary>A fixed (no-DST) UTC-offset time zone id whose local time for <paramref name="utcNow"/> is a weekday,
    /// 09:00-17:00 (comfortably inside C-SIM's 08:00-18:00 business-hour window for the whole test).</summary>
    private static string BusinessHourTimeZoneId(DateTimeOffset utcNow)
    {
        for (var offsetHours = -12; offsetHours <= 14; offsetHours++)
        {
            var id = offsetHours switch
            {
                0 => "Etc/UTC",
                < 0 => $"Etc/GMT+{-offsetHours}",
                _ => $"Etc/GMT-{offsetHours}",
            };
            TimeZoneInfo zone;
            try
            {
                zone = TimeZoneInfo.FindSystemTimeZoneById(id);
            }
            catch (TimeZoneNotFoundException)
            {
                continue;
            }

            var local = TimeZoneInfo.ConvertTime(utcNow, zone);
            if (local.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) && local.Hour is >= 9 and < 17)
            {
                return id;
            }
        }

        throw new InvalidOperationException($"No fixed-offset zone puts {utcNow:O} in a weekday business hour.");
    }
}
