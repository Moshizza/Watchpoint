using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Host.Modules;
using Watchpoint.Identity.Contracts;
using Watchpoint.IntegrationTests.Testing;
using Watchpoint.Kernel.Ids;
using Watchpoint.Rights.Contracts;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.IntegrationTests.Configuration;

public sealed partial class AutomationRunIntegrationTests
{
    private static readonly string[] _alarmRights = ["alarms.view", "alarms.acknowledge", "alarms.comment", "alarms.close"];

    private static readonly string[] _operatorRights = ["alarms.view", "alarms.acknowledge", "automations.view", "automations.run"];

    [Fact]
    [Trait("spec", "AUT")]
    public async Task AUT_I_015_A_run_raises_changes_and_closes_an_alarm_and_says_when_it_failed()
    {
        await using var node = await StartAsync("aut015", new SchedulingModule(), new StateModule(), new HistoryModule(), new EventsModule(), new IdentityModule(), new CommandsModule(),
            new RightsModule(), new AlarmsModule(), new FilesModule(), new NotificationsModule(), new AutomationsModule());
        var admin = await UserAsync(node, "admin1", administrator: true);
        var guard = await UserAsync(node, "guard", administrator: false);
        var (robot, raise, close) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        await PublishAsync(node, admin, ("identity.user", robot, EntryOperation.Create, """{"login":"gate-robot","displayName":"Gate robot","kind":"script","authSource":"none"}"""));
        string Flow(string key, string rest) => $$"""{"key":"{{key}}","name":{"default":"{{key}}"},"identity":"{{robot}}","concurrency":{"policy":"parallel"},{{rest}}}""";
        var raising = Flow("gate-watch", $$$"""
            "trigger":{"kind":"manual"},"failurePolicy":"stopAndAlarm",
            "nodes":[{"id":"tell","type":"try","body":{"nodes":[{"id":"mail","type":"notify","recipients":{"users":["{{{admin.Value}}}"]},"subject":"Gate","text":"open"}]}},
              {"id":"raise","type":"raiseAlarm","text":"Gate open","priority":250},
              {"id":"more","type":"updateAlarm","alarm":"{{steps.raise.alarm}}","priority":120,"comment":"nobody could be told"},
              {"id":"end","type":"end","status":"failed"}],
            "edges":[{"from":"tell","to":"raise","branch":"failed"},{"from":"raise","to":"more"},{"from":"more","to":"end"}]
            """);

        // The identity needs the rights before it can be published, on the whole site for an alarm without a device.
        (await DraftAsync(node, admin, ("automations.automation", raise, EntryOperation.Create, raising))).Problems.Select(p => p.Args.GetValueOrDefault("permission")?.ToString())
            .ShouldContain("alarms.view");
        Task GrantAsync(UserId user, string[] permissions) => node.Services.GetRequiredService<IGrantStore>().ReplaceAsync(user, [.. permissions.Select(p =>
            new RightGrant(RightGrantId.New(), user, PermissionCode.FromTrusted(p), GrantScope.All, null, GrantConstraints.None, new GrantSource.Manual(), DateTimeOffset.UtcNow, admin))], Ct);
        await GrantAsync(UserId.From(robot), _alarmRights);
        await GrantAsync(guard, _operatorRights);
        await PublishAsync(node, admin, ("automations.automation", raise, EntryOperation.Create, raising), ("automations.automation", close, EntryOperation.Create, Flow("gate-shut", """
            "trigger":{"kind":"manual","parameters":[{"name":"alarm","type":"string","required":true}]},
            "nodes":[{"id":"shut","type":"closeAlarm","alarm":"{{trigger.parameters.alarm}}","report":"gate is shut"}]
            """)));
        using var http = new HttpClient { BaseAddress = node.BaseAddress }.WithToken(((SignInOutcome.Signed)(await SignInAsync(node, "guard")).Value).Tokens.AccessToken);
        async Task<JsonElement> RunAsync(Guid flow, object body, string status)
        {
            var response = await http.PostAsJsonAsync($"/api/v1/automations/{flow}/start", body, ApiJson.Options, Ct);
            response.StatusCode.ShouldBe(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync(Ct));
            var run = (await response.Content.ReadFromJsonAsync<JsonElement>(ApiJson.Options, Ct)).GetProperty("run").GetGuid();
            JsonElement detail = default;
            await Eventually.UntilAsync(async () =>
            {
                detail = await http.GetFromJsonAsync<JsonElement>($"/api/v1/automation-runs/{run}", ApiJson.Options, Ct);
                return detail.GetProperty("run").GetProperty("status").GetString() == status;
            }, TimeSpan.FromSeconds(30), $"{status}: {detail}", ct: Ct);
            return detail;
        }

        async Task<List<JsonElement>> AlarmsAsync() => [.. (await http.GetFromJsonAsync<JsonElement>("/api/v1/alarms", ApiJson.Options, Ct)).EnumerateArray().OrderBy(a => a.GetProperty("priority").GetInt32())];

        // No channel is set up, so the message reaches nobody and the flow takes its other way.
        var failed = await RunAsync(raise, new { }, "failed");
        failed.GetProperty("steps").EnumerateArray().Select(s => s.TryGetProperty("error", out var e) ? e.GetString() : null).ShouldContain("aut.step.nobody_notified");
        var alarms = await AlarmsAsync();
        alarms.Select(a => (a.GetProperty("priority").GetInt32(), a.GetProperty("titleKey").GetString(), a.GetProperty("titleArgs").GetProperty("name").GetString()))
            .ShouldBe([(120, "alarms.title", "Gate open"), (300, "alarms.automationFailed", "gate-watch")]);

        var gate = alarms[0].GetProperty("id").GetGuid();
        await RunAsync(close, new { parameters = new { alarm = gate.ToString() } }, "succeeded");
        JsonElement[] timeline = [];
        await Eventually.UntilAsync(async () =>
        {
            timeline = [.. (await http.GetFromJsonAsync<JsonElement>($"/api/v1/alarms/{gate}", ApiJson.Options, Ct)).GetProperty("timeline").EnumerateArray()];
            return timeline.Length == 5;
        }, TimeSpan.FromSeconds(30), "the history has all of it", ct: Ct);
        timeline.Select(e => (e.GetProperty("kind").GetString(), e.TryGetProperty("actorUserName", out var name) ? name.GetString() : null)).ShouldBe(
            [("alarm.raised", null), ("alarm.priorityChanged", "Gate robot"), ("alarm.commented", "Gate robot"), ("alarm.acknowledged", "Gate robot"), ("alarm.closed", "Gate robot")]);
        (await AlarmsAsync()).ShouldHaveSingleItem().GetProperty("titleKey").GetString().ShouldBe("alarms.automationFailed");

        // It fails again: the same alarm, counted. To acknowledge it is enough.
        await RunAsync(raise, new { }, "failed");
        var again = (await AlarmsAsync()).Single(a => a.GetProperty("titleKey").GetString() == "alarms.automationFailed");
        again.GetProperty("count").GetInt32().ShouldBe(2);
        (await http.PostAsync(new Uri($"/api/v1/alarms/{again.GetProperty("id").GetGuid()}/acknowledge", UriKind.Relative), null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await AlarmsAsync()).ShouldAllBe(a => a.GetProperty("titleKey").GetString() == "alarms.title");
    }
}
