using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Api.Contracts;
using Watchpoint.IntegrationTests.Api;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Testing.Containers;

namespace Watchpoint.IntegrationTests.Alarms;

/// <summary>
/// A real host with the simulator playing a looping scenario on <c>door-0001</c> (forced at 5 s, closed again at 20 s)
/// and a rule that raises an alarm on <c>doorPosition.forced</c> and ends it on <c>doorPosition.closedAgain</c> (ALM §7, §9).
/// </summary>
public class AlarmNodeFixture(PostgresContainerFixture postgres) : ApiNodeFixture(postgres)
{
    /// <summary>The scenario timeline of the simulator (C-SIM §6.5).</summary>
    public const string Scenario = """
        {"loop":true,"steps":[
          {"at":"PT5S","device":"door-0001","set":{"doorPosition.position":"forced"}},
          {"at":"PT5S","device":"door-0001","event":"doorPosition.forced"},
          {"at":"PT20S","device":"door-0001","set":{"doorPosition.position":"closed"}},
          {"at":"PT20S","device":"door-0001","event":"doorPosition.closedAgain"},
          {"at":"PT6S","device":"ana-0001","set":{"measurement.value":95.0}},
          {"at":"PT22S","device":"ana-0001","set":{"measurement.value":20.0}},
          {"at":"PT7S","device":"door-0002","event":"accessEvents.denied","payload":{"credentialRef":"c-1","holderRef":"h-1","holderName":"Test Holder","reason":"noRights"}},
          {"at":"PT8S","device":"door-0002","event":"accessEvents.denied","payload":{"credentialRef":"c-1","holderRef":"h-1","holderName":"Test Holder","reason":"noRights"}},
          {"at":"PT9S","device":"door-0002","event":"accessEvents.denied","payload":{"credentialRef":"c-1","holderRef":"h-1","holderName":"Test Holder","reason":"noRights"}},
          {"at":"PT10S","device":"door-0003","set":{"doorPosition.position":"forced"}},
          {"at":"PT10S","device":"door-0003","event":"doorPosition.forced"},
          {"at":"PT24S","device":"door-0003","set":{"doorPosition.position":"closed"}},
          {"at":"PT24S","device":"door-0003","event":"doorPosition.closedAgain"}]}
        """;

    internal static JsonSerializerOptions Json => ApiJson.Options;

    /// <summary>The id of the "forced door" rule once created.</summary>
    internal Guid ForcedRuleId { get; private set; }

    protected override void Configure(Dictionary<string, JsonNode> sections)
    {
        var identity = (JsonObject)sections["Identity"]!;
        identity["SignInRatePerIp"] = 1000;
        identity["SignInRatePerLogin"] = 1000;
    }

    protected override async Task AfterReadyAsync(HttpClient admin, CancellationToken ct)
    {
        await PatchSimulatorSettingsAsync(admin, new Dictionary<string, object> { ["scenario"] = Scenario }, ct);
        ForcedRuleId = (await CreateRuleAsync(admin, ForcedDoorRule(), ct)).Id.Value;
        await CreateRuleAsync(admin, Rule("it.analog.high", new RuleTrigger.OnState("device.measurement.value > 80.0"), "generic.analog-input"), ct);
        await CreateRuleAsync(admin, Rule("it.denied.burst", new RuleTrigger.OnCount(["accessEvents.denied"], null, 3, TimeSpan.FromSeconds(30), false, new EndMode.Manual()), "ac.door", "ac.reader"), ct);
        await CreateRuleAsync(admin, Rule("it.forced.nogrant", new RuleTrigger.OnSequence(
            [new SequenceStep(["doorPosition.forced"], null, false), new SequenceStep(["accessEvents.granted"], null, true)],
            TimeSpan.FromSeconds(10), false, new EndMode.Manual()), "ac.door", "ac.reader"), ct);
    }

    /// <summary>The "forced door" rule: raised on the forced event, ended by the closed-again event.</summary>
    internal static AlarmRule ForcedDoorRule() => new()
    {
        Id = AlarmRuleId.New(),
        Key = "it.door.forced",
        Name = LocalizedName.Of("Forced door"),
        Scope = new RuleScope { TypeKeys = ["ac.door"] },
        Trigger = new RuleTrigger.OnEvent(["doorPosition.forced"], null, new EndMode.OnEvent(["doorPosition.closedAgain"])),
        Priority = 200,
        Lifecycle = new LifecyclePolicy(),
    };

    /// <summary>A rule for devices of some types.</summary>
    internal static AlarmRule Rule(string key, RuleTrigger trigger, params string[] types) => new()
    {
        Id = AlarmRuleId.New(),
        Key = key,
        Name = LocalizedName.Of(key),
        Scope = new RuleScope { TypeKeys = types },
        Trigger = trigger,
        Priority = 300,
        Lifecycle = new LifecyclePolicy(),
    };

    /// <summary>Creates a rule through the API.</summary>
    internal static async Task<AlarmRule> CreateRuleAsync(HttpClient admin, AlarmRule rule, CancellationToken ct)
    {
        using var response = await admin.PostAsJsonAsync("api/v1/alarm-rules", rule, Json, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"POST alarm-rules failed ({(int)response.StatusCode}): {await response.Content.ReadAsStringAsync(ct)}");
        }

        return (await response.Content.ReadFromJsonAsync<AlarmRule>(Json, ct))!;
    }
}
