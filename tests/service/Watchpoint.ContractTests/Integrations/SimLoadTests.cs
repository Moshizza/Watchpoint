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

/// <summary>Classes that measure throughput run one at a time, after the parallel tests (TST §8).</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SerialLoad
{
    public const string Name = "Serial load";
}
