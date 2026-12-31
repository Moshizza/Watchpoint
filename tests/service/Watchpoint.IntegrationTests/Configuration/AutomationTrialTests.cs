using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Automations.Contracts;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Host.Modules;
using Watchpoint.Identity.Contracts;
using Watchpoint.IntegrationTests.Testing;
using Watchpoint.Kernel.Ids;
using Watchpoint.Rights.Contracts;
using Xunit;

namespace Watchpoint.IntegrationTests.Configuration;

public sealed partial class AutomationConfigIntegrationTests
{
    [Fact]
    [Trait("spec", "AUT")]
    public async Task AUT_I_021_A_document_is_gone_through_without_doing_anything()
    {
        await using var node = await StartAsync("aut021", new SchedulingModule(), new StateModule(), new HistoryModule(), new EventsModule(), new IdentityModule(), new CommandsModule(),
            new RightsModule(), new AlarmsModule(), new AutomationsModule());
        var admin = await UserAsync(node, "admin1", administrator: true);
        var engineer = await UserAsync(node, "engineer", administrator: false);
        var (robot, automation) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await PublishAsync(node, admin, ("identity.user", robot, EntryOperation.Create, """{"login":"robot","displayName":"Robot","kind":"script","authSource":"none"}"""));
        async Task GrantAsync(Guid user, params string[] permissions) => await node.Services.GetRequiredService<IGrantStore>().ReplaceAsync(UserId.From(user), [.. permissions.Select(p =>
            new RightGrant(RightGrantId.New(), UserId.From(user), PermissionCode.FromTrusted(p), GrantScope.All, null, GrantConstraints.None, new GrantSource.Manual(), DateTimeOffset.UtcNow, admin))], Ct);
        string[] rights = ["alarms.view", "alarms.raise", "alarms.close", "alarms.acknowledge"];
        await GrantAsync(robot, rights);
        await GrantAsync(engineer.Value, "config.automations.view", "config.automations.edit", AutomationPermissions.View);
        var document = JsonSerializer.SerializeToElement(JsonDocument.Parse($$$"""
            {"key":"night","name":{"default":"Night"},"identity":"{{{robot}}}","trigger":{"kind":"manual","parameters":[{"name":"door","type":"string","required":true}]},"concurrency":{"policy":"parallel"},
             "nodes":[{"id":"pause","type":"wait","duration":"PT1M"},{"id":"alarm","type":"raiseAlarm","text":"Door {{trigger.parameters.door}}","priority":200},{"id":"end","type":"end","message":"{{steps.alarm.alarm}}"}],
             "edges":[{"from":"pause","to":"alarm"},{"from":"alarm","to":"end"}]}
            """).RootElement);
        using var http = new HttpClient { BaseAddress = node.BaseAddress }.WithToken(((SignInOutcome.Signed)(await SignInAsync(node, "engineer", ClientKind.Desktop)).Value).Tokens.AccessToken);
        async Task<(HttpStatusCode Status, JsonElement Body)> TestAsync(object body)
        {
            var response = await http.PostAsJsonAsync($"/api/v1/automations/{automation}/test", body, ApiJson.Options, Ct);
            return (response.StatusCode, await response.Content.ReadFromJsonAsync<JsonElement>(ApiJson.Options, Ct));
        }

        // Whoever could not publish it does not see through the eyes of its identity.
        var refused = await TestAsync(new { document, trigger = new { parameters = new { door = "north" } } });
        refused.Status.ShouldBe(HttpStatusCode.OK, refused.Body.ToString());
        refused.Body.GetProperty("problems").EnumerateArray().Select(p => p.GetProperty("code").GetString()).ShouldContain(AutomationErrors.IdentityDelegation);
        refused.Body.TryGetProperty("run", out var none).ShouldBe(none.ValueKind == JsonValueKind.Null);

        await GrantAsync(engineer.Value, [.. rights, "config.automations.view", "config.automations.edit", AutomationPermissions.View]);
        (await TestAsync(new { document })).Body.ToString().ShouldContain("/trigger/parameters/door");
        var tested = await TestAsync(new { document, trigger = new { parameters = new { door = "north" } } });
        tested.Status.ShouldBe(HttpStatusCode.OK, tested.Body.ToString());
        tested.Body.TryGetProperty("run", out var run).ShouldBeTrue(tested.Body.ToString());
        run.GetProperty("status").GetString().ShouldBe("succeeded");
        (run.GetProperty("finishedAt").GetDateTimeOffset() - run.GetProperty("startedAt").GetDateTimeOffset()).ShouldBe(TimeSpan.FromMinutes(1));
        var effect = run.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("step").GetString() == "alarm").GetProperty("effects")[0];
        (effect.GetProperty("kind").GetString(), effect.GetProperty("text").GetString()).ShouldBe(("raiseAlarm", "Door north"));
        run.GetProperty("assumed").EnumerateArray().Select(a => $"{a.GetProperty("what").GetString()} {a.GetProperty("name").GetString()}").ShouldBe(["step alarm"]);

        // An event nobody has, or the caller may not see.
        (await TestAsync(new { document, sampleRecordId = Guid.CreateVersion7() })).ShouldSatisfyAllConditions(
            t => t.Status.ShouldBe(HttpStatusCode.NotFound), t => t.Body.ToString().ShouldContain("events."));

        // It never was: no automation, no run, no alarm.
        (await TestAsync(new { })).Status.ShouldBe(HttpStatusCode.NotFound);
        (await http.GetFromJsonAsync<JsonElement>($"/api/v1/automation-runs?automation={automation}", ApiJson.Options, Ct)).GetProperty("items").GetArrayLength().ShouldBe(0);
        (await http.GetStringAsync("/api/v1/alarms", Ct)).ShouldNotContain("Door north");
    }
}
