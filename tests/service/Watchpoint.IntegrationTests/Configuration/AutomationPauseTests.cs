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
using Watchpoint.Maintenance.Contracts;
using Watchpoint.Rights.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.IntegrationTests.Configuration;

/// <summary>The runs of automations end to end (spec AUT): started, paused, asked, ended, and what they do to alarms and to each other.</summary>
[Trait("layer", "I")]
[Trait("spec", "CFG")]
public sealed partial class AutomationRunIntegrationTests(PostgresContainerFixture postgres) : ModuleConfigTestBase(postgres)
{
    [Fact]
    [Trait("spec", "AUT")]
    public async Task AUT_I_014_A_run_is_paused_over_HTTP_and_by_a_maintenance_period_of_its_place()
    {
        await using var node = await StartAsync("aut014", new SchedulingModule(), new StateModule(), new HistoryModule(), new EventsModule(), new IdentityModule(), new CommandsModule(),
            new RightsModule(), new AlarmsModule(), new MaintenanceModule(), new AutomationsModule());
        var admin = await UserAsync(node, "admin1", administrator: true);
        var guard = await UserAsync(node, "guard", administrator: false);
        await node.Services.GetRequiredService<IGrantStore>().ReplaceAsync(guard, [.. new[] { AutomationPermissions.View, AutomationPermissions.Run, AutomationPermissions.Control }.Select(p =>
            new RightGrant(RightGrantId.New(), guard, PermissionCode.FromTrusted(p), GrantScope.All, null, GrantConstraints.None, new GrantSource.Manual(), DateTimeOffset.UtcNow, admin))], Ct);
        var (robot, hall, flow) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        await PublishAsync(node, admin,
            ("registry.location", hall, EntryOperation.Create, $$"""{"name":{"default":"Hall"},"kind":"zone","parentId":"{{node.Root.Value}}"}"""),
            ("identity.user", robot, EntryOperation.Create, """{"login":"door-robot","displayName":"Door robot","kind":"script","authSource":"none"}"""));
        await PublishAsync(node, admin, ("automations.automation", flow, EntryOperation.Create, $$$"""
            {"key":"two-ways","name":{"default":"Two ways"},"identity":"{{{robot}}}","location":"{{{hall}}}","trigger":{"kind":"manual"},"concurrency":{"policy":"parallel"},
             "variables":[{"name":"n","type":"int","initial":0}],
             "nodes":[{"id":"both","type":"parallel","join":"all","branches":[
                 {"name":"a","nodes":[{"id":"soon","type":"wait","duration":"PT2S"},{"id":"one","type":"setVariable","variable":"n","value":"vars.n + 1"}],"edges":[{"from":"soon","to":"one"}]},
                 {"name":"b","nodes":[{"id":"later","type":"wait","duration":"PT3S"},{"id":"two","type":"setVariable","variable":"n","value":"vars.n + 1"}],"edges":[{"from":"later","to":"two"}]}]},
               {"id":"end","type":"end","message":"{{steps_}}"}],
             "edges":[{"from":"both","to":"end"}]}
            """.Replace("{{steps_}}", "{{vars.n}} ways", StringComparison.Ordinal)));
        using var http = new HttpClient { BaseAddress = node.BaseAddress }.WithToken(((SignInOutcome.Signed)(await SignInAsync(node, "guard")).Value).Tokens.AccessToken);
        async Task<Guid> BeginAsync()
        {
            var response = await http.PostAsJsonAsync($"/api/v1/automations/{flow}/start", new { }, ApiJson.Options, Ct);
            response.StatusCode.ShouldBe(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync(Ct));
            return (await response.Content.ReadFromJsonAsync<JsonElement>(ApiJson.Options, Ct)).GetProperty("run").GetGuid();
        }

        async Task<HttpStatusCode> AskAsync(Guid run, string what) => (await http.PostAsync(new Uri($"/api/v1/automation-runs/{run}/{what}", UriKind.Relative), null, Ct)).StatusCode;
        Task<JsonElement> DetailAsync(Guid run) => http.GetFromJsonAsync<JsonElement>($"/api/v1/automation-runs/{run}", ApiJson.Options, Ct);
        async Task<JsonElement> UntilAsync(Guid run, string status)
        {
            await Eventually.UntilAsync(async () => (await DetailAsync(run)).GetProperty("run").GetProperty("status").GetString() == status, TimeSpan.FromSeconds(30), status, ct: Ct);
            return await DetailAsync(run);
        }

        // Paused while both ways wait: the waits end, nothing begins.
        var run = await BeginAsync();
        await Eventually.UntilAsync(async () => (await DetailAsync(run)).GetProperty("at").GetArrayLength() == 2, TimeSpan.FromSeconds(30), "both ways wait", ct: Ct);
        (await AskAsync(run, "pause")).ShouldBe(HttpStatusCode.NoContent);
        await Eventually.UntilAsync(async () => (await DetailAsync(run)).GetProperty("at").EnumerateArray().Select(a => a.GetString()).SequenceEqual(["one", "two"]), TimeSpan.FromSeconds(30),
            "it says what comes next", ct: Ct);
        var held = await UntilAsync(run, "held");
        (held.GetProperty("run").GetProperty("heldByName").GetString(), held.GetProperty("run").GetProperty("inMaintenance").GetBoolean()).ShouldBe(("guard", false));
        (await AskAsync(run, "resume")).ShouldBe(HttpStatusCode.NoContent);
        var done = await UntilAsync(run, "succeeded");
        done.GetProperty("run").GetProperty("message").GetString().ShouldBe("2 ways");
        done.GetProperty("steps").EnumerateArray().Count(s => s.GetProperty("completedAt").ValueKind == JsonValueKind.String).ShouldBe(5);
        (await AskAsync(run, "pause")).ShouldBe(HttpStatusCode.Conflict);

        // Maintenance of the place above it, with the pause of automations.
        var second = await BeginAsync();
        await Eventually.UntilAsync(async () => (await DetailAsync(second)).GetProperty("at").GetArrayLength() == 2, TimeSpan.FromSeconds(30), "both ways wait", ct: Ct);
        var maintenance = node.Services.GetRequiredService<IMaintenanceService>();
        var scope = MaintenanceScope.OfLocations([node.Root]);
        var impact = (await maintenance.PreviewImpactAsync(scope, admin, Ct)).Value;
        var period = (await maintenance.StartAsync(new StartMaintenanceRequest(scope, "Planned upgrade", DateTimeOffset.UtcNow.AddHours(1), PauseNonSafetyAutomations: true,
            ImpactConfirmationToken: impact.ConfirmationToken), admin, Ct)).Value;
        (await UntilAsync(second, "held")).GetProperty("run").GetProperty("inMaintenance").GetBoolean().ShouldBeTrue();
        (await UntilAsync(await BeginAsync(), "skipped")).GetProperty("run").GetProperty("error").GetString().ShouldBe(AutomationErrors.StartMaintenance);
        (await maintenance.EndAsync(period.Id, admin, Ct)).IsSuccess.ShouldBeTrue();
        await UntilAsync(second, "succeeded");
        await UntilAsync(await BeginAsync(), "succeeded");
        node.Problems().Split(Environment.NewLine).Where(l => l.Contains("Automations", StringComparison.OrdinalIgnoreCase)).ShouldBeEmpty();
    }
}
