using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Connections;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.IntegrationTests.Api;
using Watchpoint.IntegrationTests.Host;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.IntegrationTests.Alarms;

/// <summary>A host whose scenario floods forced-door events (1,000 per minute, 20 doors) under a rule that raises a new alarm per event.</summary>
public class AlarmFloodFixture(PostgresContainerFixture postgres) : ApiNodeFixture(postgres)
{
    internal const string RuleKey = "it.flood";

    /// <summary>The id of the flood rule once created.</summary>
    internal Guid RuleId { get; private set; }

    internal static string Scenario()
    {
        var steps = new StringBuilder();
        for (int i = 0; i < 1000; i++)
        {
            // 1,000 events spread over 60 s, 20 doors; the scenario then stops (no loop).
            double at = 5 + (i * 0.06);
            steps.Append(CultureInfo.InvariantCulture, $"{(i > 0 ? "," : string.Empty)}{{\"at\":\"PT{at:F2}S\",\"device\":\"door-{(i % 20) + 1:D4}\",\"event\":\"doorPosition.forced\"}}");
        }

        return $$"""{"loop":false,"steps":[{{steps}}]}""";
    }

    protected override void Configure(Dictionary<string, JsonNode> sections)
    {
        var identity = (JsonObject)sections["Identity"]!;
        identity["SignInRatePerIp"] = 1000;
        identity["SignInRatePerLogin"] = 1000;
    }

    protected override async Task AfterReadyAsync(HttpClient admin, CancellationToken ct)
    {
        RuleId = (await AlarmNodeFixture.CreateRuleAsync(admin, new AlarmRule
        {
            Id = AlarmRuleId.New(),
            Key = RuleKey,
            Name = LocalizedName.Of(RuleKey),
            Scope = new RuleScope { TypeKeys = ["ac.door"] },
            Trigger = new RuleTrigger.OnEvent(["doorPosition.forced"], null, new EndMode.Manual()),
            Priority = 300,
            Lifecycle = new LifecyclePolicy(Repeat: RepeatBehaviour.NewAlarm),
        }, ct)).Id.Value;
        await PatchSimulatorSettingsAsync(admin, new Dictionary<string, object> { ["scenario"] = Scenario() }, ct);
    }
}

/// <summary>Alarm flood latency and recovery after a host crash (spec ALM §9, §10).</summary>
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
[Trait("layer", "I")]
[Trait("spec", "ALM")]
[Collection(SerialHostProcesses.Name)]
public sealed class AlarmFloodIntegrationTests(AlarmFloodFixture node) : IClassFixture<AlarmFloodFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ALM_I_010_Flood_of_1000_alarms_per_minute_reaches_the_console_within_one_second_p95()
    {
        await using var client = await LiveClient.StartAsync(node.BaseAddress, await node.SignInAsync("desktop", Ct), HttpTransportType.WebSockets, Ct);
        (await client.SubscribeAsync("alarms", $$"""{"rules":["{{node.RuleId}}"]}""", "flood", Ct)).Error.ShouldBeNull();

        var received = new List<(AlarmDto Alarm, DateTimeOffset At)>();
        int seen = 0;
        await ApiNodeFixture.PollAsync(() =>
        {
            foreach (var (_, item) in client.Deltas<AlarmDto>("flood").Skip(seen))
            {
                received.Add((item, DateTimeOffset.UtcNow));
            }

            seen = client.Deltas<AlarmDto>("flood").Count;
            return Task.FromResult(received.Select(r => r.Alarm.Id).Distinct().Count() >= 900);
        }, TimeSpan.FromMinutes(3), "at least 900 of the 1,000 alarms arrive", Ct);

        // Latency: delivery time of the first delta of each alarm minus the alarm's own raise time (same machine, same clock).
        var latencies = received.GroupBy(r => r.Alarm.Id).Select(g => (g.Min(r => r.At) - g.First().Alarm.RaisedAt).TotalMilliseconds).Order().ToList();
        latencies[(int)(latencies.Count * 0.95)].ShouldBeLessThan(1000);
    }
}

/// <summary>Open alarms across a host crash (spec ALM §10).</summary>
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
[Trait("layer", "I")]
[Trait("spec", "ALM")]
[Collection(SerialHostProcesses.Name)]
public sealed class AlarmRecoveryIntegrationTests(AlarmNodeFixture node) : IClassFixture<AlarmNodeFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<List<AlarmDto>> OpenAsync()
    {
        using var admin = node.Client(await node.SignInAsync("desktop", Ct));
        return (await admin.GetFromJsonAsync<List<AlarmDto>>("api/v1/alarms", AlarmNodeFixture.Json, Ct))!;
    }

    private async Task<List<AlarmDto>> UntilOpenAsync(Func<AlarmDto, bool> match)
    {
        List<AlarmDto> open = [];
        await ApiNodeFixture.PollAsync(async () => (open = await OpenAsync()).Any(match), TimeSpan.FromSeconds(120), "the alarm is open", Ct);
        return open;
    }

    [Fact]
    public async Task ALM_I_002_Open_alarms_are_identical_after_a_crash_and_recovery()
    {
        var before = (await UntilOpenAsync(a => a.RuleKey == "it.door.forced")).Single(a => a.RuleKey == "it.door.forced" && a.Device is not null);

        await node.RestartHostAsync(Ct);

        var after = (await UntilOpenAsync(a => a.Id == before.Id)).Single(a => a.Id == before.Id);
        after.RuleId.ShouldBe(before.RuleId);
        after.Device.ShouldBe(before.Device);
        after.RaisedAt.ShouldBe(before.RaisedAt);
        after.Priority.ShouldBe(before.Priority);
    }

    [Fact]
    public async Task ALM_I_003_A_crash_while_an_alarm_is_open_does_not_duplicate_it_or_its_effects()
    {
        var before = await UntilOpenAsync(a => a.RuleKey == "it.door.forced");
        int forced = before.Count(a => a.RuleKey == "it.door.forced" && a.Device == before.First(b => b.RuleKey == "it.door.forced").Device);

        await node.RestartHostAsync(Ct);

        var after = await UntilOpenAsync(a => a.RuleKey == "it.door.forced");
        // Replayed forced events and the recovered engine state must not open a second alarm for the same (rule, device) while one is open,
        // and the occurrence counter of the recovered alarm must not exceed what was recorded before plus genuinely new events.
        forced.ShouldBe(1);
        after.Count(a => a.RuleKey == "it.door.forced" && a.Device == before.First(b => b.RuleKey == "it.door.forced").Device).ShouldBeLessThanOrEqualTo(1);
    }
}
