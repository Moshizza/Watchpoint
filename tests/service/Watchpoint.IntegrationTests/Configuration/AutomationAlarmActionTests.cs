using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Automations.Contracts;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Events.Contracts;
using Watchpoint.Host.Modules;
using Watchpoint.Identity.Contracts;
using Watchpoint.IntegrationTests.Testing;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Rights.Contracts;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.IntegrationTests.Configuration;

public sealed partial class AutomationRunIntegrationTests
{
    [Fact]
    [Trait("spec", "AUT")]
    public async Task AUT_I_019_A_rule_starts_an_automation_and_whoever_saves_it_needs_the_right_to()
    {
        await using var node = await StartAsync("aut019", new SchedulingModule(), new StateModule(), new HistoryModule(), new EventsModule(), new IdentityModule(), new CommandsModule(),
            new RightsModule(), new AlarmsModule(), new AutomationsModule());
        var admin = await UserAsync(node, "admin1", administrator: true);
        var engineer = await UserAsync(node, "engineer", administrator: false);
        async Task GrantAsync(UserId user, params string[] permissions) => await node.Services.GetRequiredService<IGrantStore>().ReplaceAsync(user, [.. permissions.Select(p =>
            new RightGrant(RightGrantId.New(), user, PermissionCode.FromTrusted(p), GrantScope.All, null, GrantConstraints.None, new GrantSource.Manual(), DateTimeOffset.UtcNow, admin))], Ct);
        await GrantAsync(engineer, "config.alarms.view", "config.alarms.edit", AutomationPermissions.View);
        var (robot, called, manual) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        await PublishAsync(node, admin, ("identity.user", robot, EntryOperation.Create, """{"login":"alarm-robot","displayName":"Alarm robot","kind":"script","authSource":"none"}"""));
        string Document(string key, string trigger, string message) => $$$"""
            {"key":"{{{key}}}","name":{"default":"{{{key}}}"},"identity":"{{{robot}}}","trigger":{{{trigger}}},"concurrency":{"policy":"parallel"},
             "nodes":[{"id":"end","type":"end","message":"{{{message}}}"}],"edges":[]}
            """;
        await PublishAsync(node, admin,
            ("automations.automation", called, EntryOperation.Create, Document("locked", """{"kind":"called","parameters":[{"name":"text","type":"string","required":true}]}""", "by {{trigger.caller}}")),
            ("automations.automation", manual, EntryOperation.Create, Document("by-hand", """{"kind":"manual"}""", "done")));

        // Rules and procedures are changed from the desktop only (API §5.3).
        using var http = new HttpClient { BaseAddress = node.BaseAddress }.WithToken(((SignInOutcome.Signed)(await SignInAsync(node, "engineer", ClientKind.Desktop)).Value).Tokens.AccessToken);
        async Task<(HttpStatusCode Status, string Body)> SaveAsync(string path, object document)
        {
            var response = await http.PostAsJsonAsync(path, document, ApiJson.Options, Ct);
            return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
        }

        Task<(HttpStatusCode Status, string Body)> RuleAsync(Guid automation, object? parameters) => SaveAsync("/api/v1/alarm-rules", new
        {
            id = Guid.NewGuid(),
            key = "site.accountLocked",
            name = new { @default = "Account locked" },
            enabled = true,
            scope = new { system = true },
            trigger = new { type = "event", kinds = new List<string> { "sysevent:identity.accountLocked" }, end = new { type = "immediate" } },
            priority = 400,
            lifecycle = new { repeat = "newAlarm" },
            actions = new[] { new { on = "raised", kind = "automation", parameters = new { automationId = automation, parameters } } },
        });
        var refused = await RuleAsync(called, new { text = "x" });
        refused.Body.ShouldContain("alarms.action.automation_forbidden");
        await GrantAsync(engineer, "config.alarms.view", "config.alarms.edit", AutomationPermissions.View, AutomationPermissions.Run);
        (await RuleAsync(manual, null)).Body.ShouldContain(AutomationErrors.CallNotCalled);
        (await RuleAsync(called, new { })).Body.ShouldContain("/actions/0/parameters/parameters/text");
        var saved = await RuleAsync(called, new { text = "x" });
        saved.Status.ShouldBe(HttpStatusCode.Created, saved.Body);

        // A procedure starts one by hand.
        Task<(HttpStatusCode Status, string Body)> ProcedureAsync(Guid automation) => SaveAsync("/api/v1/procedures", new
        {
            id = Guid.NewGuid(),
            name = new { @default = "Locked" },
            steps = new[] { new { id = "start", kind = "action", label = new { @default = "Start" }, mandatory = false, parameters = new { automation } } },
        });
        (await ProcedureAsync(called)).Body.ShouldContain(AutomationErrors.StartNotManual);
        (await ProcedureAsync(manual)).Status.ShouldBe(HttpStatusCode.Created);

        // Whoever changes an automation learns which rule or procedure it no longer starts for.
        async Task<string> LostAsync(Guid automation, string document) => string.Join(", ", (await DraftAsync(node, admin, ("automations.automation", automation, EntryOperation.Update, document))).Problems
            .Where(p => p.Code == AutomationErrors.CallBreaksAlarms).Select(p => $"{p.Severity} {JsonSerializer.Serialize(p.Args["references"], ApiJson.Options)}"));
        var kept = """{"kind":"called","parameters":[{"name":"text","type":"string","required":true},{"name":"more","type":"int"}]}""";
        (await LostAsync(called, Document("locked", kept, "done"))).ShouldBeEmpty();
        var lost = await LostAsync(called, Document("locked", kept.Replace("\"text\"", "\"words\"", StringComparison.Ordinal), "done"));
        lost.ShouldStartWith("Warning ");
        lost.ShouldContain("Account locked");
        (await LostAsync(manual, Document("by-hand", """{"kind":"called"}""", "done"))).ShouldContain("alarms.procedure");

        // The identity of the actions has no right yet: the alarm says so. With it, the automation runs, once per alarm.
        async Task<List<JsonElement>> RunsAsync() =>
            [.. (await http.GetFromJsonAsync<JsonElement>($"/api/v1/automation-runs?automation={called}", ApiJson.Options, Ct)).GetProperty("items").EnumerateArray()];
        Task RaiseAsync() => node.Services.GetRequiredService<ISystemEventPublisher>().PublishAsync("identity.accountLocked", new Dictionary<string, WpValue>(), null, RecordOrigin.System, Ct).AsTask();
        await RaiseAsync();
        await Eventually.UntilAsync(() => node.Logs.WithEventId(2630).Any(l => l.RenderedMessage.Contains(AutomationErrors.IdentityMissingRights, StringComparison.Ordinal)), TimeSpan.FromSeconds(30), because: "the action failed", ct: Ct);
        (await RunsAsync()).ShouldBeEmpty();
        var actions = node.Services.GetRequiredService<IUserDirectory>().FindByLogin("alarm-actions").Value.Id;
        await GrantAsync(actions, AutomationPermissions.Run);
        await RaiseAsync();
        await Eventually.UntilAsync(async () => (await RunsAsync()).Exists(r => r.GetProperty("status").GetString() == "succeeded"), TimeSpan.FromSeconds(30), "it ran", ct: Ct);
        var run = (await RunsAsync()).ShouldHaveSingleItem();
        (run.GetProperty("trigger").GetString(), run.GetProperty("message").GetString(), run.GetProperty("alarmId").ValueKind).ShouldBe(("called", "by site.accountLocked", JsonValueKind.String));
    }
}
