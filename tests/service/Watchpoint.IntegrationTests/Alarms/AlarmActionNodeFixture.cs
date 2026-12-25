using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Api.Contracts;
using Watchpoint.IntegrationTests.Api;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Testing.Containers;
using Watchpoint.Testing.Http;

namespace Watchpoint.IntegrationTests.Alarms;

/// <summary>
/// A real host with the simulator forcing <c>door-0005</c> in a loop (forced at 5 s, closed again at 25 s), the alarm-actions identity
/// allowed to open doors, and two rules on the forced door: one that opens the door when raised (ALM §14), one that escalates after
/// 5 s without acknowledgement and calls the notification hook (ALM §11, §14).
/// </summary>
public class AlarmActionNodeFixture(PostgresContainerFixture postgres) : ApiNodeFixture(postgres)
{
    /// <summary>The key of the rule whose action opens the forced door.</summary>
    public const string OpenRule = "it.action.open";

    /// <summary>The key of the rule that escalates.</summary>
    public const string EscalateRule = "it.action.escalate";

    /// <summary>The scenario timeline of the simulator (C-SIM §6.5).</summary>
    public const string Scenario = """
        {"loop":true,"steps":[
          {"at":"PT5S","device":"door-0005","set":{"doorPosition.position":"forced"}},
          {"at":"PT5S","device":"door-0005","event":"doorPosition.forced"},
          {"at":"PT25S","device":"door-0005","set":{"doorPosition.position":"closed"}},
          {"at":"PT25S","device":"door-0005","event":"doorPosition.closedAgain"}]}
        """;

    internal static JsonSerializerOptions Json => ApiJson.Options;

    protected override void Configure(Dictionary<string, JsonNode> sections)
    {
        var identity = (JsonObject)sections["Identity"]!;
        identity["SignInRatePerIp"] = 1000;
        identity["SignInRatePerLogin"] = 1000;
    }

    protected override async Task AfterReadyAsync(HttpClient admin, CancellationToken ct)
    {
        await GrantOpenAsync(admin, ct);
        await PatchSimulatorSettingsAsync(admin, new Dictionary<string, object> { ["scenario"] = Scenario }, ct);
        await CreateRuleAsync(admin, Forced(OpenRule) with
        {
            Actions = [new AlarmActionSpec(AlarmActionOn.Raised, AlarmActionKind.Command, Parse("""{"target":"source","command":"openable.open"}"""))],
        }, ct);
        await CreateRuleAsync(admin, Forced(EscalateRule) with
        {
            Escalation = [new EscalationStep(TimeSpan.FromSeconds(5), EscalationWhen.NotAcknowledged, 50, [], false, null)],
            Actions = [new AlarmActionSpec(AlarmActionOn.Escalated, AlarmActionKind.Notify, Parse("{}"))],
        }, ct);
    }

    /// <summary>The alarm-actions identity (ALM §15) is created at first start without rights: the administrator grants it the door command.</summary>
    private static async Task GrantOpenAsync(HttpClient admin, CancellationToken ct)
    {
        // Paged without the `text` filter: the user search by text is not translated to SQL on PostgreSQL (IDN, reported separately).
        Guid? user = null;
        await PollAsync(async () =>
        {
            string? cursor = null;
            do
            {
                var page = JsonNode.Parse(await admin.GetStringAsync(
                    "api/v1/users?limit=100" + (cursor is null ? string.Empty : "&cursor=" + Uri.EscapeDataString(cursor)), ct))!;
                user = page["items"]!.AsArray().FirstOrDefault(u => u!["login"]!.GetValue<string>() == "alarm-actions")?["id"]!.GetValue<Guid>();
                cursor = page["nextCursor"]?.GetValue<string>();
            }
            while (user is null && cursor is not null);
            return user is not null;
        }, TimeSpan.FromSeconds(60), "the alarm-actions identity exists", ct);

        using var put = await admin.PutVersionedAsync($"api/v1/users/{user}/grants", 0,
            new { grants = new[] { new { permission = "commands.openable.open", scope = new { everything = true } } } }, ct);
        if (!put.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"PUT grants failed ({(int)put.StatusCode}): {await put.Content.ReadAsStringAsync(ct)}");
        }
    }

    private static AlarmRule Forced(string key) => new()
    {
        Id = AlarmRuleId.New(),
        Key = key,
        Name = LocalizedName.Of(key),
        Scope = new RuleScope { TypeKeys = ["ac.door"] },
        Trigger = new RuleTrigger.OnEvent(["doorPosition.forced"], null, new EndMode.OnEvent(["doorPosition.closedAgain"])),
        Priority = 300,
        Lifecycle = new LifecyclePolicy(),
    };

    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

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
