using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Engine;
using Watchpoint.Automations.Internal.History;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Host.Modules;
using Watchpoint.Identity.Contracts;
using Watchpoint.IntegrationTests.Integrations;
using Watchpoint.IntegrationTests.Testing;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Rights.Contracts;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.IntegrationTests.Configuration;

public sealed partial class AutomationRunIntegrationTests
{
    [Fact]
    [Trait("spec", "AUT")]
    public async Task AUT_I_012_Somebody_starts_an_automation_over_HTTP_sees_its_run_and_ends_it()
    {
        await using var node = await StartAsync("aut012", new SchedulingModule(), new StateModule(), new HistoryModule(), new EventsModule(), new IdentityModule(), new CommandsModule(),
            new RightsModule(), new AlarmsModule(), new AutomationsModule());
        var admin = await UserAsync(node, "admin1", administrator: true);
        var chief = await UserAsync(node, "chief", administrator: false);
        var guard = await UserAsync(node, "guard", administrator: false);
        var stranger = await UserAsync(node, "stranger", administrator: false);
        var (robot, hall, yard, open, notify) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());

        // A connection that is there and does not run: commands wait for it.
        var connection = (await node.Connections.CreateAsync(ConnectionIntegrationTests.Relay(node, "Relay-Pa55word-2026", startNow: false), new(null, "test"), Ct)).Value;
        var door = await DoorAsync(node, connection);
        string Location(string name) => $$"""{"name":{"default":"{{name}}"},"kind":"zone","parentId":"{{node.Root.Value}}"}""";
        await PublishAsync(node, admin,
            ("registry.location", hall, EntryOperation.Create, Location("Hall")), ("registry.location", yard, EntryOperation.Create, Location("Yard")),
            ("identity.user", robot, EntryOperation.Create, """{"login":"door-robot","displayName":"Door robot","kind":"script","authSource":"none"}"""),
            ("rights.grants", robot, EntryOperation.Create, """{"grants":[{"permission":"commands.doorMode.setMode","scope":{"everything":true}},{"permission":"operate.devices.view","scope":{"everything":true}}]}"""));
        await PublishAsync(node, admin,
            ("automations.automation", open, EntryOperation.Create, $$$"""
                {"key":"open-door","name":{"default":"Open a door","translations":{"fr":"Ouvrir une porte"}},"identity":"{{{robot}}}","location":"{{{hall}}}",
                 "trigger":{"kind":"manual","parameters":[{"name":"door","type":"string","required":true}]},"concurrency":{"policy":"queue"},
                 "nodes":[{"id":"open","type":"command","target":{"deviceId":"{{trigger.parameters.door}}"},"command":"doorMode.setMode","arguments":{"mode":"unlocked"},"timeout":"PT5M"}]}
                """),
            ("automations.automation", notify, EntryOperation.Create, $$$"""
                {"key":"yard","name":{"default":"Yard"},"identity":"{{{robot}}}","location":"{{{yard}}}","trigger":{"kind":"manual"},"concurrency":{"policy":"queue"},
                 "nodes":[{"id":"end","type":"end","message":"Started by {{trigger.user}}"}]}
                """));
        async Task GrantAsync(UserId user, params (string Permission, Guid? Location)[] grants) => await node.Services.GetRequiredService<IGrantStore>().ReplaceAsync(user, [.. grants.Select(g =>
            new RightGrant(RightGrantId.New(), user, PermissionCode.FromTrusted(g.Permission), g.Location is { } place ? new GrantScope(false, [LocationId.From(place)]) : GrantScope.All, null, GrantConstraints.None, new GrantSource.Manual(),
                DateTimeOffset.UtcNow, admin))], Ct);
        await GrantAsync(chief, (AutomationPermissions.View, null));
        await GrantAsync(guard, (AutomationPermissions.View, hall), (AutomationPermissions.Run, hall), (AutomationPermissions.Control, hall));
        await GrantAsync(stranger, (AutomationPermissions.View, yard), (AutomationPermissions.Run, yard), (AutomationPermissions.Control, yard));
        using var boss = await ClientAsync("chief");
        using var here = await ClientAsync("guard");
        using var elsewhere = await ClientAsync("stranger");

        async Task<HttpClient> ClientAsync(string login) =>
            new HttpClient { BaseAddress = node.BaseAddress }.WithToken(((SignInOutcome.Signed)(await SignInAsync(node, login)).Value).Tokens.AccessToken);
        async Task<JsonElement> GetAsync(HttpClient http, string url)
        {
            var response = await http.GetAsync(new Uri(url, UriKind.Relative), Ct);
            response.StatusCode.ShouldBe(HttpStatusCode.OK, $"{url} {await response.Content.ReadAsStringAsync(Ct)}");
            return await response.Content.ReadFromJsonAsync<JsonElement>(ApiJson.Options, Ct);
        }

        async Task<(HttpStatusCode Status, string? Code, Guid Run)> PostAsync(HttpClient http, string url, object? body = null)
        {
            var response = await http.PostAsJsonAsync(url, body ?? new { }, ApiJson.Options, Ct);
            var json = response.StatusCode == HttpStatusCode.NoContent ? default : await response.Content.ReadFromJsonAsync<JsonElement>(ApiJson.Options, Ct);
            return (response.StatusCode, json.ValueKind == JsonValueKind.Object && json.TryGetProperty("code", out var code) ? code.GetString() : null,
                json.ValueKind == JsonValueKind.Object && json.TryGetProperty("run", out var run) ? run.GetGuid() : default);
        }

        static List<string?> Texts(JsonElement list, string name) => [.. list.EnumerateArray().Select(i => i.GetProperty(name).GetString())];

        // Each one sees the automations of their place.
        var seen = (await GetAsync(here, "/api/v1/automations")).EnumerateArray().Single();
        (seen.GetProperty("key").GetString(), seen.GetProperty("trigger").GetString(), seen.GetProperty("mayStart").GetBoolean(), seen.GetProperty("needsStepUp").GetBoolean())
            .ShouldBe(("open-door", "manual", true, false));
        seen.GetProperty("parameters")[0].GetRawText().ShouldBe("""{"name":"door","type":"string","required":true}""");
        Texts(await GetAsync(boss, "/api/v1/automations"), "key").ShouldBe(["open-door", "yard"]);

        // The guard starts it; asked twice, it runs once.
        var start = new { parameters = new { door = door.Value }, clientKey = "click-1" };
        (await PostAsync(elsewhere, $"/api/v1/automations/{open}/start", start)).ShouldBe((HttpStatusCode.NotFound, AutomationErrors.AutomationNotFound, default));
        var (status, _, run) = await PostAsync(here, $"/api/v1/automations/{open}/start", start);
        status.ShouldBe(HttpStatusCode.Accepted);
        (await GetAsync(here, $"/api/v1/automation-runs/{run}")).GetProperty("run").GetProperty("automationId").GetGuid().ShouldBe(open, "at once, before the database has it");
        (await PostAsync(here, $"/api/v1/automations/{open}/start", start)).Run.ShouldBe(run);
        await Eventually.UntilAsync(async () => (await GetAsync(here, $"/api/v1/automation-runs/{run}")) is var d && d.GetProperty("steps").EnumerateArray().Any(s =>
            s.GetProperty("commandId").ValueKind == JsonValueKind.String), TimeSpan.FromSeconds(30), "the command waits for the connection", ct: Ct);
        var detail = (await GetAsync(here, $"/api/v1/automation-runs/{run}")).GetProperty("run");
        (detail.GetProperty("status").GetString(), detail.GetProperty("trigger").GetString(), detail.GetProperty("startedByName").GetString()).ShouldBe(("running", "manual", "guard"));
        (await elsewhere.GetAsync(new Uri($"/api/v1/automation-runs/{run}", UriKind.Relative), Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        // Somebody of another place cannot end it; the guard can.
        (await PostAsync(elsewhere, $"/api/v1/automation-runs/{run}/cancel")).Code.ShouldBe(AutomationErrors.RunNotFound);
        (await PostAsync(here, $"/api/v1/automation-runs/{run}/cancel")).Status.ShouldBe(HttpStatusCode.NoContent);
        await Eventually.UntilAsync(async () => (await GetAsync(here, "/api/v1/automation-runs?status=cancelled")).GetProperty("items").GetArrayLength() == 1, TimeSpan.FromSeconds(30), "it ends", ct: Ct);
        (await PostAsync(here, $"/api/v1/automation-runs/{run}/cancel")).ShouldBe((HttpStatusCode.Conflict, AutomationErrors.RunNotRunning, default));

        // Lists: one's own place, filters, pages; the runs of an automation that is gone are for those who see the whole site.
        var second = (await PostAsync(elsewhere, $"/api/v1/automations/{notify}/start")).Run;
        await Eventually.UntilAsync(async () => (await GetAsync(elsewhere, "/api/v1/automation-runs?status=succeeded")).GetProperty("items").GetArrayLength() == 1, TimeSpan.FromSeconds(30), "it runs", ct: Ct);
        (await GetAsync(elsewhere, $"/api/v1/automation-runs/{second}")).GetProperty("run").GetProperty("message").GetString().ShouldBe("Started by stranger");
        Texts((await GetAsync(here, "/api/v1/automation-runs")).GetProperty("items"), "id").ShouldBe([run.ToString()]);
        (await GetAsync(here, $"/api/v1/automation-runs?automation={notify}")).GetProperty("items").GetArrayLength().ShouldBe(0);
        var first = await GetAsync(boss, "/api/v1/automation-runs?limit=1");
        Texts(first.GetProperty("items"), "id").ShouldBe([second.ToString()]);
        var rest = await GetAsync(boss, $"/api/v1/automation-runs?limit=1&cursor={first.GetProperty("nextCursor").GetString()}");
        Texts(rest.GetProperty("items"), "id").ShouldBe([run.ToString()]);
        rest.GetProperty("nextCursor").ValueKind.ShouldBe(JsonValueKind.Null);
        (await GetAsync(boss, "/api/v1/automation-runs?from=2030-01-01T00:00:00Z")).GetProperty("items").GetArrayLength().ShouldBe(0);
        (await boss.GetAsync(new Uri("/api/v1/automation-runs?status=lost&from=x", UriKind.Relative), Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        await PublishAsync(node, admin, ("automations.automation", notify, EntryOperation.Delete, null));
        (await GetAsync(elsewhere, "/api/v1/automation-runs")).GetProperty("items").GetArrayLength().ShouldBe(0);
        (await GetAsync(boss, $"/api/v1/automation-runs/{second}")).GetProperty("run").GetProperty("automationName").GetProperty("default").GetString().ShouldBe("Yard");

        // The rows and their place in the log change together: from another place than the tables are at, nothing is written.
        var history = node.Services.GetRequiredService<IRunHistoryStore>();
        var at = await history.PositionAsync(Ct);
        at.Position.ShouldBeGreaterThan(0);
        (await history.ApplyAsync((at.Generation, at.Position - 1), (at.Generation, at.Position + 1), [], _ => string.Empty, _ => throw new InvalidOperationException(), Ct)).ShouldBeFalse();
        await Should.ThrowAsync<InvalidOperationException>(() => history.ApplyAsync(at, (at.Generation, at.Position + 1), [], _ => string.Empty, _ => throw new InvalidOperationException(), Ct));
        (await history.PositionAsync(Ct)).ShouldBe(at);

        // Another log is read from its beginning: every row stays as it is. Then old rows go, with their steps.
        var before = await history.FindAsync(run, Ct);
        var records = node.Services.GetRequiredService<Watchpoint.Pipeline.Contracts.ILogRecordTypeRegistry>();
        var all = await node.Services.GetRequiredService<Watchpoint.Pipeline.Contracts.IEventLogReader>().ReadGlobalAsync(Watchpoint.Pipeline.Contracts.LogStream.Aut, 1, Ct)
            .Where(r => r.Envelope.Kind != AutomationRecords.RequestsRead).ToListAsync(Ct);
        (await history.ApplyAsync(at, at, [.. all.Select(RunFold.RowOf).Distinct()], _ => "other", fold => all.ForEach(r => fold.Apply(r, records)), Ct)).ShouldBeTrue();
        JsonSerializer.Serialize((await history.FindAsync(run, Ct))!.Value.Run).ShouldBe(JsonSerializer.Serialize(before!.Value.Run));
        (await history.UnfinishedAsync(DateTimeOffset.UtcNow.AddHours(1), Ct)).ShouldBeEmpty();
        (await history.DeleteAsync(DateTimeOffset.UtcNow.AddHours(1), Ct)).ShouldBe(2);
        (await node.ScalarAsync<long>("SELECT count(*) FROM wp_automations.run_steps", Ct)).ShouldBe(0);
        (await history.QueryAsync(new RunQuery(null), new PageRequest(10, "nonsense"), Ct)).Error.Code.Value.ShouldBe("common.cursor.invalid");
    }
}
