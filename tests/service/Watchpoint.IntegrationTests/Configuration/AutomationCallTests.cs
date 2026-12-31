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
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.IntegrationTests.Configuration;

public sealed partial class AutomationRunIntegrationTests
{
    [Fact]
    [Trait("spec", "AUT")]
    public async Task AUT_I_018_An_automation_starts_another_one_that_is_neither_deleted_nor_changed_under_it()
    {
        await using var node = await StartAsync("aut018", new SchedulingModule(), new StateModule(), new HistoryModule(), new EventsModule(), new IdentityModule(), new CommandsModule(),
            new RightsModule(), new AlarmsModule(), new AutomationsModule());
        var admin = await UserAsync(node, "admin1", administrator: true);
        var guard = await UserAsync(node, "guard", administrator: false);
        var (robot, first, second) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        await PublishAsync(node, admin, ("identity.user", robot, EntryOperation.Create, """{"login":"caller","displayName":"Caller","kind":"script","authSource":"none"}"""));
        async Task GrantAsync(Guid user, params string[] permissions) => await node.Services.GetRequiredService<IGrantStore>().ReplaceAsync(UserId.From(user), [.. permissions.Select(p =>
            new RightGrant(RightGrantId.New(), UserId.From(user), PermissionCode.FromTrusted(p), GrantScope.All, null, GrantConstraints.None, new GrantSource.Manual(), DateTimeOffset.UtcNow, admin))], Ct);
        await GrantAsync(guard.Value, AutomationPermissions.View, AutomationPermissions.Run);
        string Document(string key, string trigger, string nodes, string edges = "") => $$$"""
            {"key":"{{{key}}}","name":{"default":"{{{key}}}"},"identity":"{{{robot}}}","trigger":{{{trigger}}},"concurrency":{"policy":"parallel"},"nodes":[{{{nodes}}}],"edges":[{{{edges}}}]}
            """;
        var called = Document("second", """{"kind":"called","parameters":[{"name":"text","type":"string","required":true}]}""", """{"id":"end","type":"end","message":"by {{trigger.caller}}"}""");
        var caller = Document("first", """{"kind":"manual"}""",
            $$$"""{"id":"call","type":"startAutomation","automationId":"{{{second}}}","parameters":{"text":"{{trigger.user}}"},"await":"finished","timeout":"PT1M"},{"id":"end","type":"end","message":"{{steps.call.run}}"}""",
            """{"from":"call","to":"end"}""");

        // The identity needs the right to start the other one.
        async Task<List<string>> ProblemsAsync(params (string Type, Guid Id, EntryOperation Operation, string? Content)[] entries) =>
            [.. (await DraftAsync(node, admin, entries)).Problems.Where(p => p.Severity == ProblemSeverity.Error).Select(p => p.Code)];
        (await ProblemsAsync(("automations.automation", second, EntryOperation.Create, called), ("automations.automation", first, EntryOperation.Create, caller)))
            .ShouldContain(AutomationErrors.IdentityMissingRights);
        await GrantAsync(robot, AutomationPermissions.Run);
        await PublishAsync(node, admin, ("automations.automation", second, EntryOperation.Create, called), ("automations.automation", first, EntryOperation.Create, caller));

        using var http = new HttpClient { BaseAddress = node.BaseAddress }.WithToken(((SignInOutcome.Signed)(await SignInAsync(node, "guard")).Value).Tokens.AccessToken);
        var response = await http.PostAsJsonAsync($"/api/v1/automations/{first}/start", new { }, ApiJson.Options, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync(Ct));
        var run = (await response.Content.ReadFromJsonAsync<JsonElement>(ApiJson.Options, Ct)).GetProperty("run").GetGuid();
        async Task<JsonElement> RunAsync(Guid id) => (await http.GetFromJsonAsync<JsonElement>($"/api/v1/automation-runs/{id}", ApiJson.Options, Ct)).GetProperty("run");
        await Eventually.UntilAsync(async () => (await RunAsync(run)).GetProperty("status").GetString() == "succeeded", TimeSpan.FromSeconds(30), "both ran", ct: Ct);
        var other = await RunAsync(Guid.Parse((await RunAsync(run)).GetProperty("message").GetString()!));
        (other.GetProperty("automationId").GetGuid(), other.GetProperty("trigger").GetString(), other.GetProperty("callerRun").GetGuid(), other.GetProperty("message").GetString())
            .ShouldBe((second, "called", run, "by first"));

        // What is started by another one stays, and stays as it is taken.
        (await ProblemsAsync(("automations.automation", second, EntryOperation.Delete, null))).ShouldContain(ConfigurationErrors.ReferenceInUse);
        (await ProblemsAsync(("automations.automation", second, EntryOperation.Update, called.Replace("\"text\"", "\"words\"", StringComparison.Ordinal)))).ShouldBe([AutomationErrors.CallBreaksCaller]);

        // Nobody reaches through the identity an automation they could not start themselves.
        async Task<List<string>> AsGuardAsync() => [.. (await DraftAsync(node, guard, ("automations.automation", first, EntryOperation.Update, caller))).Problems.Select(p => p.Code)];
        await GrantAsync(guard.Value, "config.automations.view", "config.automations.edit");
        (await AsGuardAsync()).ShouldBe([AutomationErrors.IdentityDelegation]);
        await GrantAsync(guard.Value, "config.automations.view", "config.automations.edit", AutomationPermissions.Run);
        (await AsGuardAsync()).ShouldBeEmpty();
    }
}
