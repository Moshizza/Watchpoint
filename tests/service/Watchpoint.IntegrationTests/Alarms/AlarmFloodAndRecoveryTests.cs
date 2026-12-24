using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.History.Internal;
using Watchpoint.IntegrationTests.Api;
using Watchpoint.IntegrationTests.Host;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline;
using Watchpoint.Pipeline.Contracts;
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

/// <summary>The alarm node with a snapshot interval longer than the tests: after a kill, every record of the log is replayed.</summary>
public class AlarmRecoveryFixture(PostgresContainerFixture postgres) : AlarmNodeFixture(postgres)
{
    /// <summary>A timeline whose only step is a day away: nothing happens, also on the node restarted later (C-SIM §6.5).</summary>
    private const string Quiet = """{"steps":[{"at":"PT24H","device":"door-0001","set":{"doorPosition.position":"closed"}}]}""";

    private Dictionary<string, JsonNode>? _sections;

    /// <summary>Writes a system event to the event log of the node, as its modules do.</summary>
    internal async Task PublishSystemEventAsync(string kind, CancellationToken ct)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new EventLogEndpoint(_sections!["Nats"]["Url"]!.GetValue<string>(), null));
        services.AddWatchpointPipeline(new ConfigurationBuilder().Build());
        await using var provider = services.BuildServiceProvider();
        var registry = provider.GetRequiredService<ILogRecordTypeRegistry>();
        HistoryJson.RegisterKinds(registry);
        var body = registry.SerializeBody(HistoryRecordKinds.SysEvent, new SysEventBody(kind, new Dictionary<string, WpValue>()));
        await provider.GetRequiredService<IEventLogWriter>().AppendGlobalAsync(LogStream.Sys,
            new LogEnvelope(Guid.CreateVersion7(), HistoryRecordKinds.SysEvent, DateTimeOffset.UtcNow, null, 0, null, null, RecordOrigin.System, RecordCorrelation.None, body), ct);
    }

    internal static Task SetQuietAsync(HttpClient admin, CancellationToken ct) => SetScenarioAsync(admin, Quiet, ct);

    internal static Task SetLoopAsync(HttpClient admin, CancellationToken ct) => SetScenarioAsync(admin, Scenario, ct);

    protected override void Configure(Dictionary<string, JsonNode> sections)
    {
        base.Configure(sections);
        _sections = sections;
        sections["State"] = new JsonObject { ["SnapshotInterval"] = "PT5M" };
    }

    private static Task SetScenarioAsync(HttpClient admin, string scenario, CancellationToken ct) =>
        PatchSimulatorSettingsAsync(admin, new Dictionary<string, object> { ["scenario"] = scenario }, ct);
}

/// <summary>Open alarms across a host crash (spec ALM §9).</summary>
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
[Trait("layer", "I")]
[Trait("spec", "ALM")]
[Collection(SerialHostProcesses.Name)]
public sealed class AlarmRecoveryIntegrationTests(AlarmRecoveryFixture node) : IClassFixture<AlarmRecoveryFixture>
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
        // Two doors of the scenario are forced: the second one has its alarm too when another test ran before on this node.
        var before = (await UntilOpenAsync(a => a.RuleKey == "it.door.forced")).Where(a => a.RuleKey == "it.door.forced").MinBy(a => a.RaisedAt)!;
        before.Device.ShouldNotBeNull();

        await node.RestartHostAsync(Ct);

        var after = (await UntilOpenAsync(a => a.Id == before.Id)).Single(a => a.Id == before.Id);
        after.RuleId.ShouldBe(before.RuleId);
        after.Device.ShouldBe(before.Device);
        after.RaisedAt.ShouldBe(before.RaisedAt);
        after.Priority.ShouldBe(before.Priority);
    }

    /// <summary>What must survive a kill, per open alarm of the event rules: its state, count and times, and the records of its timeline.</summary>
    private async Task<IReadOnlyList<string>> EventAlarmsAsync()
    {
        using var admin = node.Client(await node.SignInAsync("desktop", Ct));
        var open = (await admin.GetFromJsonAsync<List<AlarmDto>>("api/v1/alarms", AlarmNodeFixture.Json, Ct))!;
        var result = new List<string>();
        foreach (var alarm in open.Where(a => a.RuleKey is "it.door.forced" or "it.denied.burst" or "it.forced.nogrant").OrderBy(a => a.Id))
        {
            var timeline = JsonNode.Parse(await admin.GetStringAsync($"api/v1/alarms/{alarm.Id}", Ct))!["timeline"]!.AsArray();
            var records = string.Join(", ", timeline.Select(e => $"{e!["kind"]} {e["recordId"]}"));
            result.Add($"{alarm.RuleKey} {alarm.Id} {alarm.Device} {alarm.State} x{alarm.Count} raised {alarm.RaisedAt:O} last {alarm.LastOccurrenceAt:O}: {records}");
        }

        return result;
    }

    /// <summary>Waits until the alarms are the same for 12 s: longer than the 10 s window of the sequence rule and the delay of the history.</summary>
    private async Task<IReadOnlyList<string>> SettledAsync()
    {
        IReadOnlyList<string> last = [];
        var since = DateTimeOffset.UtcNow;
        await ApiNodeFixture.PollAsync(async () =>
        {
            var now = await EventAlarmsAsync();
            if (!now.SequenceEqual(last))
            {
                (last, since) = (now, DateTimeOffset.UtcNow);
            }

            return DateTimeOffset.UtcNow - since > TimeSpan.FromSeconds(12);
        }, TimeSpan.FromSeconds(120), "the alarms no longer change", Ct);
        return last;
    }

    [Fact]
    public async Task ALM_I_003_A_crash_while_alarms_are_open_changes_neither_their_count_nor_their_timeline()
    {
        await UntilOpenAsync(a => a.RuleKey == "it.door.forced");
        await UntilOpenAsync(a => a.RuleKey == "it.denied.burst");
        using (var admin = node.Client(await node.SignInAsync("desktop", Ct)))
        {
            // Nothing happens from here on, before and after the kill: a difference can only come from the replay.
            await AlarmRecoveryFixture.SetQuietAsync(admin, Ct);
        }

        try
        {
            var before = await SettledAsync();
            before.ShouldContain(a => a.StartsWith("it.door.forced", StringComparison.Ordinal));

            await node.RestartHostAsync(Ct);
            (await SettledAsync()).ShouldBe(before);

            // The restored alarms are kept by a second kill too.
            await node.RestartHostAsync(Ct);
            (await SettledAsync()).ShouldBe(before);
        }
        finally
        {
            using var admin = node.Client(await node.SignInAsync("desktop", Ct));
            await AlarmRecoveryFixture.SetLoopAsync(admin, Ct);
        }
    }

    [Fact]
    public async Task ALM_I_021_An_alarm_shelved_before_a_crash_comes_back_at_its_time()
    {
        var alarm = (await UntilOpenAsync(a => a.RuleKey == "it.forced.nogrant" && a.State != "shelved")).First(a => a.RuleKey == "it.forced.nogrant" && a.State != "shelved");
        DateTimeOffset until;
        using (var admin = node.Client(await node.SignInAsync("desktop", Ct)))
        {
            using var shelve = await admin.PostAsJsonAsync($"api/v1/alarms/{alarm.Id}/shelve", new { durationSeconds = 60, reason = "works" }, Ct);
            shelve.IsSuccessStatusCode.ShouldBeTrue(await shelve.Content.ReadAsStringAsync(Ct));
            until = (await UntilOpenAsync(a => a.Id == alarm.Id && a.State == "shelved")).Single(a => a.Id == alarm.Id).ShelvedUntil!.Value;
        }

        // No snapshot holds the shelving: it is restored from the log.
        await node.RestartHostAsync(Ct);

        var restored = (await UntilOpenAsync(a => a.Id == alarm.Id)).Single(a => a.Id == alarm.Id);
        if (DateTimeOffset.UtcNow < until - TimeSpan.FromSeconds(5))
        {
            restored.State.ShouldBe("shelved");
            restored.ShelvedUntil!.Value.ShouldBe(until, TimeSpan.FromMilliseconds(1));
        }

        await UntilOpenAsync(a => a.Id == alarm.Id && a.State != "shelved");
        DateTimeOffset.UtcNow.ShouldBeGreaterThan(until - TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task ALM_I_022_A_system_alarm_survives_a_crash_and_counts_its_event_once()
    {
        using (var admin = node.Client(await node.SignInAsync("desktop", Ct)))
        {
            await AlarmNodeFixture.CreateRuleAsync(admin, new AlarmRule
            {
                Id = AlarmRuleId.New(),
                Key = "it.system.locked",
                Name = LocalizedName.Of("Account locked"),
                Scope = new RuleScope { System = true },
                Trigger = new RuleTrigger.OnEvent(["sysevent:identity.accountLocked"], null, new EndMode.Manual()),
                Priority = 600,
                Lifecycle = new LifecyclePolicy(),
            }, Ct);
        }

        await node.PublishSystemEventAsync("identity.accountLocked", Ct);
        var before = (await UntilOpenAsync(a => a.RuleKey == "it.system.locked")).Single(a => a.RuleKey == "it.system.locked");
        before.Count.ShouldBe(1);

        await node.RestartHostAsync(Ct);

        var after = (await UntilOpenAsync(a => a.RuleKey == "it.system.locked")).Single(a => a.RuleKey == "it.system.locked");
        after.Id.ShouldBe(before.Id);
        after.RaisedAt.ShouldBe(before.RaisedAt);

        // The durable consumer may deliver the event again: the count stays 1 for 5 s.
        var since = DateTimeOffset.UtcNow;
        await ApiNodeFixture.PollAsync(async () =>
        {
            (await OpenAsync()).Single(a => a.RuleKey == "it.system.locked").Count.ShouldBe(1);
            return DateTimeOffset.UtcNow - since > TimeSpan.FromSeconds(5);
        }, TimeSpan.FromSeconds(30), "the alarm keeps its count", Ct);
    }
}
