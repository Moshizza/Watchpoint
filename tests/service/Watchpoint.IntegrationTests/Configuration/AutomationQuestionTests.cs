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
    [Fact]
    [Trait("spec", "AUT")]
    public async Task AUT_I_016_A_guard_answers_the_question_of_a_run_over_HTTP_and_nobody_else_sees_it()
    {
        await using var node = await StartAsync("aut016", new SchedulingModule(), new StateModule(), new HistoryModule(), new EventsModule(), new IdentityModule(), new CommandsModule(),
            new RightsModule(), new AlarmsModule(), new FilesModule(), new NotificationsModule(), new AutomationsModule());
        var admin = await UserAsync(node, "admin1", administrator: true);
        var (guard, clerk) = (await UserAsync(node, "guard", administrator: false), await UserAsync(node, "clerk", administrator: false));
        var grants = node.Services.GetRequiredService<IGrantStore>();
        foreach (var user in new[] { guard, clerk })
        {
            await grants.ReplaceAsync(user, [.. _questionRights.Select(p =>
                new RightGrant(RightGrantId.New(), user, PermissionCode.FromTrusted(p), GrantScope.All, null, GrantConstraints.None, new GrantSource.Manual(), DateTimeOffset.UtcNow, admin))], Ct);
        }

        var (robot, group, flow) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        await PublishAsync(node, admin, ("identity.user", robot, EntryOperation.Create, """{"login":"gate-robot","displayName":"Gate robot","kind":"script","authSource":"none"}"""),
            ("rights.userGroup", group, EntryOperation.Create, $$"""{"name":{"default":"Guards"},"members":["{{guard.Value}}"],"managers":[]}"""));
        await PublishAsync(node, admin, ("automations.automation", flow, EntryOperation.Create, $$$"""
            {"key":"gate","name":{"default":"Gate"},"identity":"{{{robot}}}","trigger":{"kind":"manual"},"concurrency":{"policy":"parallel"},
             "nodes":[{"id":"ask","type":"askOperator","audience":{"groups":["{{{group}}}"]},"kind":"choose","text":{"default":"What now?","translations":{"fr":"Que faire ?"}},
                 "options":[{"key":"open","label":{"default":"Open the gate"}},{"key":"wait","label":{"default":"Wait"}}],"timeout":"PT10M"},
               {"id":"end","type":"end","message":"{{steps.ask.answer}}"}],
             "edges":[{"from":"ask","to":"end"}]}
            """));
        async Task<HttpClient> ClientAsync(string login) => new HttpClient { BaseAddress = node.BaseAddress }.WithToken(((SignInOutcome.Signed)(await SignInAsync(node, login)).Value).Tokens.AccessToken);
        using var asGuard = await ClientAsync("guard");
        using var asClerk = await ClientAsync("clerk");
        var started = await asClerk.PostAsJsonAsync($"/api/v1/automations/{flow}/start", new { }, ApiJson.Options, Ct);
        started.StatusCode.ShouldBe(HttpStatusCode.Accepted, await started.Content.ReadAsStringAsync(Ct));
        var run = (await started.Content.ReadFromJsonAsync<JsonElement>(ApiJson.Options, Ct)).GetProperty("run").GetGuid();
        static Task<JsonElement> TasksAsync(HttpClient http) => http.GetFromJsonAsync<JsonElement>("/api/v1/automation-tasks", ApiJson.Options, Ct);
        await Eventually.UntilAsync(async () => (await TasksAsync(asGuard)).GetArrayLength() == 1, TimeSpan.FromSeconds(30), "the guard is asked", ct: Ct);

        var task = (await TasksAsync(asGuard))[0];
        (task.GetProperty("run").GetGuid(), task.GetProperty("kind").GetString(), task.GetProperty("text").GetProperty("default").GetString(), task.GetProperty("options").GetArrayLength())
            .ShouldBe((run, "choose", "What now?", 2));
        (await TasksAsync(asClerk)).GetArrayLength().ShouldBe(0);
        var answer = $"/api/v1/automation-tasks/{run}/{task.GetProperty("number").GetInt32()}/answer";
        (await asClerk.PostAsJsonAsync(answer, new { answer = "open" }, ApiJson.Options, Ct)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await asGuard.PostAsJsonAsync(answer, new { answer = "close" }, ApiJson.Options, Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await asGuard.PostAsJsonAsync(answer, new { answer = "open" }, ApiJson.Options, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await asGuard.PostAsJsonAsync(answer, new { answer = "wait" }, ApiJson.Options, Ct)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        await Eventually.UntilAsync(async () =>
        {
            var detail = (await asGuard.GetFromJsonAsync<JsonElement>($"/api/v1/automation-runs/{run}", ApiJson.Options, Ct)).GetProperty("run");
            return detail.GetProperty("status").GetString() == "succeeded" && detail.GetProperty("message").GetString() == "open";
        }, TimeSpan.FromSeconds(30), "the run goes on with the answer", ct: Ct);
    }

    private static readonly string[] _questionRights = ["automations.view", "automations.run", "automations.answer"];
}
