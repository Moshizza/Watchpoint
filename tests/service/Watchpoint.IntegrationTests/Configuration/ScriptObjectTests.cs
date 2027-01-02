using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Configuration;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Api.Contracts;
using Watchpoint.Audit.Contracts;
using Watchpoint.Automations.Contracts;
using Watchpoint.Configuration.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Host.Modules;
using Watchpoint.Identity.Contracts;
using Watchpoint.IntegrationTests.Integrations;
using Watchpoint.IntegrationTests.Testing;
using Watchpoint.Kernel.Values;
using Watchpoint.Kernel.Ids;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Testing;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Text;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Scheduling;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.Internal.Hooks;
using SortDirection = Watchpoint.Audit.Contracts.SortDirection;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Watchpoint.State.Contracts;
using Xunit;

namespace Watchpoint.IntegrationTests.Configuration;

/// <summary>Scripts as documents end to end (spec SCR §6, §7): published, run in the real script host of the node, answered by the real gateway.</summary>
[Trait("layer", "I")]
[Trait("spec", "SCR")]
public sealed class ScriptObjectTests(PostgresContainerFixture postgres) : ModuleConfigTestBase(postgres)
{
    private const string Code = """
        import { devices, time } from "watchpoint";
        import { version } from "./lib/version.js";
        let calls = 0;
        export async function read(name) { const door = await devices.get(name); return { id: door.id, type: door.type, version, calls: ++calls }; }
        export async function night() { return await time.inSchedule("nights"); }
        """;

    [Fact]
    public async Task SCR_I_005_The_forced_door_script_moves_the_cameras_and_raises_an_alarm_within_its_rights()
    {
        await using var node = await StartAsync("scr005", new() { ["Identity:Mfa:RequireFor"] = "none" }, services => services.AddSingleton<IScriptingLicence, Licensed>(),
            new SchedulingModule(), new StateModule(), new HistoryModule(), new EventsModule(), new AuditModule(), new IdentityModule(), new CommandsModule(), new RightsModule(), new AlarmsModule(), new AutomationsModule(), new FilesModule(), new NotificationsModule(), new ScriptingModule());
        var admin = await UserAsync(node, "admin1", administrator: true);
        (await node.Connections.CreateAsync(
            new NewConnection(LocalizedName.Of("Simulator"), PackageId.FromTrusted(SimulatorPackage.Id), null, "sim.server",
                JsonSerializer.SerializeToElement(new { profile = "custom", doors = 1, readersPerDoor = 0, areas = 1, zonesPerArea = 1, cameras = 3, seed = 3, activity = "calm" }),
                new Dictionary<string, string>(), node.Root, AutoImport: true, StartNow: true),
            new(null, "test"), Ct)).IsSuccess.ShouldBeTrue();
        List<DeviceId> Of(string type) =>
            [.. node.Registry.QueryDevices(new DeviceQuery(), new PageRequest(PageRequest.MaxLimit)).Items.Where(d => d.Type.Id.Value == type).OrderBy(d => d.NativeId, StringComparer.Ordinal).Select(d => d.Id)];
        await Eventually.UntilAsync(() => Task.FromResult(Of("ac.door").Count == 1 && Of("video.camera").Count == 3), TimeSpan.FromSeconds(60), "the door and the cameras are imported", ct: Ct);
        var (door, cameras) = (Of("ac.door")[0], Of("video.camera"));
        (await node.Services.GetRequiredService<IRegistryWriter>().ApplyAsync(
            new RegistryChangeBatch([.. cameras.Select(c => new RegistryChange.UpsertLink(new DeviceLink(LinkId.New(), LinkKind.CameraViews, c, door, 0)))]),
            new Watchpoint.Registry.Contracts.ChangeContext(null, "test"), Ct)).IsSuccess.ShouldBeTrue();

        // It sees two of the three cameras and may move one of them (the simulator gives the odd ones a motor). It may raise alarms at the door only.
        var robot = Guid.CreateVersion7();
        var script = Guid.CreateVersion7();
        string Grant(string permission, params DeviceId[] on) => $$$"""{"permission":"{{{permission}}}","scope":{"devices":[{{{string.Join(",", on.Select(d => $"\"{d.Value:D}\""))}}}]}}""";
        await PublishAsync(node, admin, ("identity.user", robot, EntryOperation.Create, """{"login":"door-robot","displayName":"Door robot","kind":"script","authSource":"none"}"""));
        await PublishAsync(node, admin, ("rights.grants", robot, EntryOperation.Create, $$"""
            {"grants":[{{Grant("operate.devices.view", door, cameras[0], cameras[2])}},{{Grant("operate.events.view", door)}},{{Grant("commands.ptz.gotoPreset", cameras[0])}},{{Grant("alarms.view", door, cameras[0])}},
            {{Grant("alarms.raise.script", door)}},{{Grant("alarms.comment", door)}},{{Grant("alarms.close", door)}},
            {"permission":"commands.openable.open","scope":{"devices":["{{door.Value:D}}"]},"constraints":{"requireFourEyes":true} }]}
            """));
        await PublishWithProofAsync(node, admin, ("scripts.script", script, EntryOperation.Create, JsonSerializer.Serialize(new
        {
            key = "forced-door",
            name = new { @default = "Forced door" },
            identity = robot,
            entry = "main.js",
            files = new Dictionary<string, string>
            {
                ["main.js"] = """
                    import { on, devices, commands, alarms } from "watchpoint";
                    const said = async (ask) => { try { return await ask(); } catch (e) { return e.code; } };
                    let last = null;
                    export function done() { return last; }
                    on.event({ path: "doorPosition.forced" }, async (e) => {
                      const door = await devices.get(e.source);
                      const cameras = await door.linked("cameraViews");
                      const moved = {};
                      for (const c of cameras) moved[c.id] = await said(async () => (await commands.send(c, "ptz.gotoPreset", { preset: "2" })).outcome);
                      const open = await commands.send(door, "openable.open");
                      const alarm = await alarms.raise({ title: `Forced: ${door.name}`, priority: 200, source: door.id });
                      await alarms.comment(alarm, "Cameras moved");
                      last = { moved, door: { waits: open.awaitingApproval, outcome: open.outcome }, alarm: alarm.id, name: door.name, open: await alarms.query(),
                        elsewhere: await said(() => alarms.raise({ title: "x", priority: 200, source: cameras[0].id })),
                        system: await said(() => alarms.raise({ title: "x", priority: 200 })), close: await said(() => alarms.close(alarm)) };
                    });
                    """,
            },
        })));
        var scripts = node.Services.GetRequiredService<IScriptHost>();
        await Eventually.UntilAsync(() => Task.FromResult(scripts.GetState(script) is { Deployed: true }), TimeSpan.FromSeconds(60), "the script runs", ct: Ct);

        // The door says so itself; the script waits for it.
        await ListensAsync(node);
        await node.Services.GetRequiredService<IObservationIngest>().IngestAsync(
            [new Observation { Id = Guid.CreateVersion7(), Kind = ObservationKind.Event, Device = door, Event = Watchpoint.Model.Contracts.EventPath.FromTrusted("doorPosition.forced"), Connection = ConnectionOf(node, door) }], Ct);
        var result = default(JsonElement);
        await Eventually.UntilAsync(async () =>
        {
            result = JsonDocument.Parse((await scripts.InvokeAsync(new ScriptInvocation(script, "export:done", "null", DateTimeOffset.UtcNow), Ct)).Result ?? "null").RootElement;
            return result.ValueKind == JsonValueKind.Object;
        }, TimeSpan.FromSeconds(60), "the event of the door started the script", ct: Ct);
        result.GetProperty("moved").EnumerateObject().ToDictionary(c => c.Name, c => c.Value.GetString()).ShouldBe(
            new Dictionary<string, string?> { [cameras[0].Value.ToString("D")] = "succeeded", [cameras[2].Value.ToString("D")] = ScriptErrors.ApiForbidden }, ignoreOrder: true);
        // What a second person has to approve is sent to nobody, and holds the script up for nothing.
        result.GetProperty("door").GetRawText().ShouldBe("""{"waits":true,"outcome":null}""");
        foreach (var refused in new[] { "elsewhere", "system", "close" })
        {
            result.GetProperty(refused).GetString().ShouldBe(ScriptErrors.ApiForbidden, refused);
        }

        // The rule of the product for a forced door raises its own alarm beside that of the script.
        var shown = result.GetProperty("open").EnumerateArray().Where(a => a.GetProperty("rule").GetString() != "std.ac.door.forced").ShouldHaveSingleItem();
        (shown.GetProperty("id").GetGuid(), shown.GetProperty("rule").GetString(), shown.GetProperty("title").GetString()).ShouldBe(
            (result.GetProperty("alarm").GetGuid(), "script.forced-door", "Forced: " + result.GetProperty("name").GetString()));
        var alarm = node.Services.GetRequiredService<IAlarmQuery>().GetActive(AlarmFilter.All, EverythingScope.Instance).Where(a => a.Source.Script is not null).ShouldHaveSingleItem();
        (alarm.Id.Value, alarm.Source, alarm.State, alarm.Priority).ShouldBe((shown.GetProperty("id").GetGuid(), new AlarmSource(door, null, ScriptId.From(script)), AlarmState.Active, 200));

        // The commands, the refused one too, and the alarm are in the audit, with the script, its run and its identity.
        IReadOnlyList<AuditEntry> audited = [];
        await Eventually.UntilAsync(async () =>
        {
            var now = DateTimeOffset.UtcNow;
            audited = (await node.Services.GetRequiredService<IAuditQuery>().QueryAsync(
                new AuditQuery(now.AddHours(-1), now.AddHours(1), ActionPrefixes: ["commands.", "alarms."], Sort: SortDirection.Ascending), new PageRequest(10), Ct)).Value.Items;
            return audited.Count >= 5;
        }, TimeSpan.FromSeconds(60), "the audit has them", ct: Ct);
        audited.Select(a => a.Action.Value).ShouldBe(["commands.requested", "commands.rejected", "commands.requested", "alarms.raised", "alarms.commented"], ignoreOrder: true);
        audited.ShouldAllBe(a => a.Actor.Kind == ActorKind.Script && a.Actor.Id == script);
        audited.Select(a => a.Details!.Value.GetProperty("run").GetString()).Distinct().ShouldHaveSingleItem().ShouldNotBeNull();
        audited.ShouldAllBe(a => a.Details!.Value.GetProperty("runsAs").GetString() == robot.ToString("D"));
    }

    [Fact]
    public async Task SCR_I_007_A_published_script_runs_in_the_node_and_reaches_it_only_with_the_rights_of_its_identity()
    {
        // The node restarts in this process with the same signing key: the library must not sign with the one of the node before.
        Microsoft.IdentityModel.Tokens.CryptoProviderFactory.Default.CacheSignatureProviders = false;
        await using var node = await StartAsync("scr007", new() { ["Identity:Mfa:RequireFor"] = "none" }, services => services.AddSingleton<IScriptingLicence, Licensed>(),
            new SchedulingModule(), new StateModule(), new HistoryModule(), new EventsModule(), new IdentityModule(), new CommandsModule(), new RightsModule(), new AlarmsModule(), new AutomationsModule(), new FilesModule(), new NotificationsModule(), new ScriptingModule());
        var admin = await UserAsync(node, "admin1", administrator: true);
        var door = await DoorAsync(node);
        var robot = Guid.CreateVersion7();
        var script = Guid.CreateVersion7();
        var scripts = node.Services.GetRequiredService<IScriptHost>();
        string Script(int version, bool enabled = true) => JsonSerializer.Serialize(new
        {
            key = "doors",
            name = new { @default = "Doors" },
            enabled,
            identity = robot,
            entry = "main.js",
            files = new Dictionary<string, string> { ["main.js"] = Code, ["lib/version.js"] = $"export const version = {version};" },
        });
        async Task<ScriptInvocationResult> CallAsync(string handler, string arguments) => await scripts.InvokeAsync(new ScriptInvocation(script, "export:" + handler, arguments, DateTimeOffset.UtcNow), Ct);
        Task RunsAsync(long version) =>
            Eventually.UntilAsync(() => Task.FromResult(scripts.GetState(script) is { Deployed: true } state && state.Version == version), TimeSpan.FromSeconds(60), $"version {version} runs", ct: Ct);

        await PublishAsync(node, admin,
            ("identity.user", robot, EntryOperation.Create, """{"login":"door-robot","displayName":"Door robot","kind":"script","authSource":"none"}"""),
            ("scheduling.calendar", Guid.CreateVersion7(), EntryOperation.Create, """{"key":"nights","name":{"default":"Nights"}}"""));

        // It can do what its identity may do, so who publishes it has to prove who they are.
        var draft = await DraftAsync(node, admin, ("scripts.script", script, EntryOperation.Create, Script(1)));
        draft.Problems.ShouldBeEmpty();
        (await TryPublishAsync(node, draft)).Error.Code.Value.ShouldBe("identity.stepup.required");
        await PublishWithProofAsync(node, admin, ("scripts.script", script, EntryOperation.Create, Script(1)));
        await RunsAsync(1);

        // Without a right the door does not exist for it; with one it does, and no longer when the right is taken away.
        var refused = await CallAsync("read", "\"Door 1\"");
        refused.Error.ShouldNotBeNull().ToString().ShouldContain("Door 1", customMessage: node.Problems());
        (await CallAsync("night", "null")).Result.ShouldBe("false", node.Problems());
        await PublishAsync(node, admin, ("rights.grants", robot, EntryOperation.Create, """{"grants":[{"permission":"operate.devices.view","scope":{"everything":true}}]}"""));
        (await CallAsync("read", "\"Door 1\"")).Result.ShouldBe($$"""{"id":"{{door.Value:D}}","type":"ac.door","version":1,"calls":1}""", node.Problems());

        await PublishAsync(node, admin, ("rights.grants", robot, EntryOperation.Delete, null));
        (await CallAsync("read", "\"Door 1\"")).Error.ShouldNotBeNull();
        await PublishAsync(node, admin, ("rights.grants", robot, EntryOperation.Create, """{"grants":[{"permission":"operate.devices.view","scope":{"everything":true}}]}"""));

        // A new version takes over; what was published runs again after the node starts.
        await PublishWithProofAsync(node, admin, ("scripts.script", script, EntryOperation.Update, Script(2)));
        await RunsAsync(2);
        (await CallAsync("read", "\"Door 1\"")).Result!.ShouldContain("\"version\":2,\"calls\":1");
        await node.RestartAsync(Ct);
        scripts = node.Services.GetRequiredService<IScriptHost>();
        await RunsAsync(2);
        (await CallAsync("read", "\"Door 1\"")).Result!.ShouldContain("\"version\":2,\"calls\":1");

        // Undoing the last publish is a new version too, and needs the proof as well.
        var last = await node.ScalarAsync<long>("SELECT max(version) FROM wp_config.versions", Ct);
        var id = (await node.Services.GetRequiredService<IVersionService>().CreateRollbackDraftAsync(last, admin, restore: false, Ct)).Value;
        await PublishWithProofAsync(node, (await node.Services.GetRequiredService<IDraftService>().GetAsync(id, admin, Ct)).Value);
        await RunsAsync(3);
        (await CallAsync("read", "\"Door 1\"")).Result!.ShouldContain("\"version\":1,\"calls\":1");

        // Two scripts may exchange their keys in one publish.
        var other = Guid.CreateVersion7();
        await PublishWithProofAsync(node, admin, ("scripts.script", other, EntryOperation.Create, Script(1).Replace("\"doors\"", "\"other\"", StringComparison.Ordinal)));
        await PublishWithProofAsync(node, admin, ("scripts.script", script, EntryOperation.Update, Script(1).Replace("\"doors\"", "\"other\"", StringComparison.Ordinal)),
            ("scripts.script", other, EntryOperation.Update, Script(1)));
        await PublishAsync(node, admin, ("scripts.script", other, EntryOperation.Delete, null));
        await RunsAsync(4);
        await Eventually.UntilAsync(() => Task.FromResult(scripts.GetState(other) is null), TimeSpan.FromSeconds(30), "the deleted one ended", ct: Ct);

        // Its identity stays as long as it is there; switching it off needs no proof and ends it.
        (await DraftAsync(node, admin, ("identity.user", robot, EntryOperation.Delete, null))).Problems.ShouldContain(p => p.Code == ConfigurationErrors.ReferenceInUse);
        await PublishAsync(node, admin, ("scripts.script", script, EntryOperation.Update, Script(3, enabled: false)));
        await Eventually.UntilAsync(() => Task.FromResult(scripts.GetState(script) is null), TimeSpan.FromSeconds(30), "it ended", ct: Ct);
        (await CallAsync("read", "\"Door 1\"")).Outcome.ShouldBe(ScriptInvocationOutcome.Refused);
    }

    [Fact]
    public async Task SCR_I_009_An_HTTP_entry_is_published_with_its_secret_in_the_vault_and_leads_no_script_to_the_node_itself()
    {
        await using var node = await StartAsync("scr009", new() { ["Identity:Mfa:RequireFor"] = "none" }, services => services.AddSingleton<IScriptingLicence, Licensed>(),
            new SchedulingModule(), new StateModule(), new HistoryModule(), new EventsModule(), new IdentityModule(), new CommandsModule(), new RightsModule(), new AlarmsModule(), new AutomationsModule(), new FilesModule(), new NotificationsModule(), new ScriptingModule());
        var admin = await UserAsync(node, "admin1", administrator: true);
        var robot = Guid.CreateVersion7();
        var script = Guid.CreateVersion7();
        var entry = Guid.CreateVersion7();
        const string Ref = "$secretRef";
        string Entry(string secret, string name = "Node", string host = "localhost") =>
            $$$"""{"key":"node","name":{"default":"{{{name}}}"},"baseUrl":"https://{{{host}}}:1/api","methods":["GET"],"secretHeaders":{"Authorization":{{{secret}}}}}""";
        async Task<string> ReferenceAsync() => (await node.ScalarAsync<string>("SELECT document->'secretHeaders'->'Authorization'->>'$secretRef' FROM wp_scripting.http_endpoints", Ct))!;
        Task<long> SecretsAsync(string module) => node.ScalarAsync<long>($"SELECT count(*) FROM wp_secrets.secrets WHERE owner_module = '{module}'", Ct);

        // A new entry decides where a secret goes: it needs the proof. The secret is then that of the entry, and the draft has none left.
        const string Given = """{"$secret":"Bearer very-secret-1"}""";
        (await TryPublishAsync(node, await DraftAsync(node, admin, ("scripts.httpEndpoint", entry, EntryOperation.Create, Entry(Given))))).Error.Code.Value.ShouldBe("identity.stepup.required");
        await PublishAsync(node, admin, ("identity.user", robot, EntryOperation.Create, """{"login":"door-robot","displayName":"Door robot","kind":"script","authSource":"none"}"""));
        await PublishWithProofAsync(node, admin,
            ("scripts.script", script, EntryOperation.Create, JsonSerializer.Serialize(new
            {
                key = "asks",
                name = new { @default = "Asks" },
                identity = robot,
                entry = "main.js",
                files = new Dictionary<string, string>
                {
                    ["main.js"] = """import { http } from "watchpoint"; export async function ask(url) { try { return (await http.fetch(url)).status; } catch (e) { return e.code; } }""",
                },
                httpEndpoints = new[] { entry },
            })),
            ("scripts.httpEndpoint", entry, EntryOperation.Create, Entry(Given)));
        (await SecretsAsync("Scripting")).ShouldBe(1);
        var kept = await ReferenceAsync();

        var scripts = node.Services.GetRequiredService<IScriptHost>();
        await Eventually.UntilAsync(() => Task.FromResult(scripts.GetState(script) is { Deployed: true }), TimeSpan.FromSeconds(60), "the script runs", ct: Ct);
        async Task<string?> AskAsync(string url) => (await scripts.InvokeAsync(new ScriptInvocation(script, "export:ask", JsonSerializer.Serialize(url), DateTimeOffset.UtcNow), Ct)).Result;
        (await AskAsync("https://localhost:1/api/x")).ShouldBe("\"scr.http.address_not_allowed\"", node.Problems());
        (await AskAsync("https://localhost:1/other")).ShouldBe("\"scr.http.endpoint_not_allowed\"", node.Problems());

        // A new name keeps the secret and needs no proof; another address needs the secret again, also when a publish is undone.
        string Kept(string id) => $$"""{"{{Ref}}":"{{id}}"}""";
        await PublishAsync(node, admin, ("scripts.httpEndpoint", entry, EntryOperation.Update, Entry(Kept(kept), "Other")));
        (await ReferenceAsync()).ShouldBe(kept);
        (await DraftAsync(node, admin, ("scripts.httpEndpoint", entry, EntryOperation.Update, Entry(Kept(kept), host: "other.example.com")))).Problems.ShouldContain(p => p.Code == ConfigurationErrors.SecretRequired);
        await PublishWithProofAsync(node, admin, ("scripts.httpEndpoint", entry, EntryOperation.Update, Entry("""{"$secret":"Bearer very-secret-2"}""", host: "other.example.com")));
        (await ReferenceAsync()).ShouldNotBe(kept);
        (await SecretsAsync("Scripting")).ShouldBe(1);
        var last = await node.ScalarAsync<long>("SELECT max(version) FROM wp_config.versions", Ct);
        var undo = (await node.Services.GetRequiredService<IVersionService>().CreateRollbackDraftAsync(last, admin, restore: false, Ct)).Value;
        (await node.Services.GetRequiredService<IDraftService>().GetAsync(undo, admin, Ct)).Value.Problems.ShouldContain(p => p.Code == ConfigurationErrors.SecretRequired);

        // It stays as long as a script names it.
        (await DraftAsync(node, admin, ("scripts.httpEndpoint", entry, EntryOperation.Delete, null))).Problems.ShouldContain(p => p.Code == ConfigurationErrors.ReferenceInUse);
        await PublishAsync(node, admin, ("scripts.script", script, EntryOperation.Delete, null), ("scripts.httpEndpoint", entry, EntryOperation.Delete, null));
        (await SecretsAsync("Scripting")).ShouldBe(0);
        node.Problems().ShouldNotContain("very-secret");
    }

    [Fact]
    public async Task SCR_I_010_An_event_of_a_script_is_in_the_journal_and_raises_the_alarm_of_a_rule_that_was_published_with_it()
    {
        // The node restarts in this process with the same signing key: the library must not sign with the one of the node before.
        Microsoft.IdentityModel.Tokens.CryptoProviderFactory.Default.CacheSignatureProviders = false;
        await using var node = await StartAsync("scr010", new() { ["Identity:Mfa:RequireFor"] = "none" }, services => services.AddSingleton<IScriptingLicence, Licensed>(),
            new SchedulingModule(), new StateModule(), new HistoryModule(), new EventsModule(), new IdentityModule(), new CommandsModule(), new RightsModule(), new AlarmsModule(), new AutomationsModule(), new FilesModule(), new NotificationsModule(), new ScriptingModule());
        var admin = await UserAsync(node, "admin1", administrator: true);
        var robot = Guid.CreateVersion7();
        var script = Guid.CreateVersion7();
        string Script(string events) => $$$"""
            {"key":"meeting-rooms","name":{"default":"Rooms"},"identity":"{{{robot:D}}}","entry":"main.js","eventTypes":{{{events}}},
             "files":{"main.js":"import { events } from 'watchpoint'; export async function full(count) { try { await events.emit('roomFull', { count, guest: 'Ana' }); return 'ok'; } catch (e) { return e.code; } }"}}
            """;
        const string Events = """{"roomFull":{"title":{"default":"Room is full"},"severity":"warning","fields":{"count":{"type":"integer","required":true},"guest":{"type":"string","personal":true}}}}""";
        var rule = new AlarmRule
        {
            Id = AlarmRuleId.New(),
            Key = "site.roomFull",
            Name = LocalizedName.Of("Room is full"),
            Trigger = new RuleTrigger.OnEvent(["sysevent:script.meeting-rooms.roomFull"], null, new EndMode.Immediate()),
            Scope = new RuleScope { System = true },
            Lifecycle = new LifecyclePolicy(),
            Priority = 300,
        };
        var ruleDocument = AlarmDocuments.Of(rule).Content.GetRawText();

        // The rule alone names an event that nobody declares; with the script it is right.
        await PublishAsync(node, admin, ("identity.user", robot, EntryOperation.Create, """{"login":"room-robot","displayName":"Room robot","kind":"script","authSource":"none"}"""));
        (await DraftAsync(node, admin, (AlarmDocuments.RuleType, rule.Id.Value, EntryOperation.Create, ruleDocument))).Problems.ShouldContain(p => p.Code == AlarmErrors.RuleEventKindUnknown);
        await PublishWithProofAsync(node, admin, (AlarmDocuments.RuleType, rule.Id.Value, EntryOperation.Create, ruleDocument), ("scripts.script", script, EntryOperation.Create, Script(Events)));

        async Task<string?> EmitAsync(object count)
        {
            var scripts = node.Services.GetRequiredService<IScriptHost>();
            await Eventually.UntilAsync(() => Task.FromResult(scripts.GetState(script) is { Deployed: true }), TimeSpan.FromSeconds(60), "the script runs", ct: Ct);
            return (await scripts.InvokeAsync(new ScriptInvocation(script, "export:full", JsonSerializer.Serialize(count), DateTimeOffset.UtcNow), Ct)).Result;
        }

        IReadOnlyList<Alarm> Alarms() => node.Services.GetRequiredService<IAlarmQuery>().GetActive(AlarmFilter.All, EverythingScope.Instance);
        (await EmitAsync(12)).ShouldBe($"\"{ScriptErrors.ApiForbidden}\"", node.Problems());
        await PublishAsync(node, admin, ("rights.grants", robot, EntryOperation.Create, """{"grants":[{"permission":"events.emit.script","scope":{"everything":true}}]}"""));
        (await EmitAsync("many")).ShouldBe($"\"{ScriptErrors.ApiInvalidArguments}\"", node.Problems());
        (await EmitAsync(12)).ShouldBe("\"ok\"", node.Problems());

        await Eventually.UntilAsync(() => Task.FromResult(Alarms().Count == 1), TimeSpan.FromSeconds(30), "the rule raised its alarm", ct: Ct);
        Alarms()[0].RuleId.ShouldBe(rule.Id);
        IReadOnlyList<JournalEvent> journal = [];
        await Eventually.UntilAsync(async () =>
        {
            var now = DateTimeOffset.UtcNow;
            journal = (await node.Services.GetRequiredService<IHistoryQueries>().QueryEventsAsync(new EventQuery(now.AddHours(-1), now.AddHours(1), Kinds: ["script.*"]), new PageRequest(10), Ct)).Value.Items;
            return journal.Count > 0;
        }, TimeSpan.FromSeconds(60), "the journal has the event", ct: Ct);
        var until = DateTimeOffset.UtcNow.AddHours(1);
        (await node.Services.GetRequiredService<IHistoryQueries>().QueryEventsAsync(new EventQuery(until.AddHours(-2), until, Kinds: ["script.meeting-rooms.roomFull"]), new PageRequest(10), Ct))
            .Value.Items.ShouldHaveSingleItem().Id.ShouldBe(journal[0].Id);
        var shown = journal.ShouldHaveSingleItem();
        (shown.Kind, shown.Severity, shown.TitleKey, shown.Origin).ShouldBe(
            ("script.meeting-rooms.roomFull", Watchpoint.Model.Contracts.Severity.Warning, "events.script.title", new RecordOrigin(RecordOriginType.Script, script)));
        shown.TitleArgs.GetRawText().ShouldContain("Room is full");
        shown.Payload.GetRawText().ShouldContain("12");
        shown.Payload.GetRawText().ShouldNotContain("Ana");

        // The event goes only with the rule that names it.
        var gone = await DraftAsync(node, admin, ("scripts.script", script, EntryOperation.Update, Script("{}")));
        gone.Problems.Single(p => p.Code == ScriptErrors.EventInUse).Path.ShouldBe("/eventTypes");
        (await DraftAsync(node, admin, ("scripts.script", script, EntryOperation.Delete, null))).Problems.ShouldContain(p => p.Code == ScriptErrors.EventInUse);

        // After a start the rules find the events of the scripts again.
        await node.RestartAsync(Ct);
        node.Services.GetRequiredService<AlarmRuleService>().Get(rule.Id).IsSuccess.ShouldBeTrue();
        node.Services.GetRequiredService<Watchpoint.Alarms.RuleSet>().Index.Rules.ShouldContain(r => r.Rule.Id == rule.Id, node.Problems());
        (await EmitAsync(13)).ShouldBe("\"ok\"", node.Problems());
        await PublishAsync(node, admin, ("scripts.script", script, EntryOperation.Delete, null), (AlarmDocuments.RuleType, rule.Id.Value, EntryOperation.Delete, null));
        node.Services.GetRequiredService<Watchpoint.Events.Contracts.ISystemEventCatalogue>().Find("script.meeting-rooms.roomFull").ShouldBeNull();
    }

    [Fact]
    public async Task SCR_I_011_A_ring_of_scripts_events_and_an_alarm_rule_ends_at_the_limit_in_a_real_node()
    {
        await using var node = await StartAsync("scr011", new() { ["Identity:Mfa:RequireFor"] = "none" }, services => services.AddSingleton<IScriptingLicence, Licensed>(),
            new SchedulingModule(), new StateModule(), new HistoryModule(), new EventsModule(), new IdentityModule(), new CommandsModule(), new RightsModule(), new AlarmsModule(), new AutomationsModule(), new FilesModule(), new NotificationsModule(), new ScriptingModule());
        var admin = await UserAsync(node, "admin1", administrator: true);
        var robot = Guid.CreateVersion7();
        var (events, alarms) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        string Script(string key, string emits, string code) => JsonSerializer.Serialize(new
        {
            key,
            name = new { @default = key },
            identity = robot,
            entry = "main.js",
            eventTypes = new Dictionary<string, object> { [emits] = new { title = new { @default = emits }, severity = "warning", fields = new { } } },
            files = new Dictionary<string, string> { ["main.js"] = "import { on, events } from 'watchpoint';\n" + code },
        });
        var rule = new AlarmRule
        {
            Id = AlarmRuleId.New(),
            Key = "site.ring",
            Name = LocalizedName.Of("Ring"),
            Trigger = new RuleTrigger.OnEvent(["sysevent:script.ring-events.asked"], null, new EndMode.Immediate()),
            Scope = new RuleScope { System = true },
            Lifecycle = new LifecyclePolicy(Repeat: RepeatBehaviour.NewAlarm),
            Priority = 300,
        };
        await PublishAsync(node, admin, ("identity.user", robot, EntryOperation.Create, """{"login":"ring-robot","displayName":"Ring robot","kind":"script","authSource":"none"}"""));
        await PublishAsync(node, admin, ("rights.grants", robot, EntryOperation.Create, """
            {"grants":[{"permission":"events.emit.script","scope":{"everything":true}},{"permission":"admin.systemEvents.view","scope":{"everything":true}},{"permission":"alarms.view","scope":{"everything":true}}]}
            """));

        // An alarm starts the one, its event starts the other, and the event of that raises the next alarm.
        await PublishWithProofAsync(node, admin,
            ("scripts.script", events, EntryOperation.Create, Script("ring-events", "asked", "on.event({ path: 'script.ring-alarms.answered' }, () => events.emit('asked'));")),
            ("scripts.script", alarms, EntryOperation.Create, Script("ring-alarms", "answered", "on.alarm({ transition: 'raised', rule: 'site.ring' }, () => events.emit('answered'));\nexport async function begin() { await events.emit('answered'); }")),
            (AlarmDocuments.RuleType, rule.Id.Value, EntryOperation.Create, AlarmDocuments.Of(rule).Content.GetRawText()));
        var scripts = node.Services.GetRequiredService<IScriptHost>();
        await Eventually.UntilAsync(() => Task.FromResult(scripts.GetState(events) is { Deployed: true } && scripts.GetState(alarms) is { Deployed: true }), TimeSpan.FromSeconds(60), "the scripts run", ct: Ct);
        await ListensAsync(node);
        (await scripts.InvokeAsync(new ScriptInvocation(alarms, "export:begin", "null", DateTimeOffset.UtcNow), Ct)).Error.ShouldBeNull(node.Problems());

        // Each run counts: five answers, five questions, and the alarm of the last one starts nothing more.
        await Eventually.UntilAsync(() => Task.FromResult(node.ProblemsNaming(ScriptErrors.LimitChain).Count > 0), TimeSpan.FromSeconds(60), "the ring ended", ct: Ct);
        node.Services.GetRequiredService<IAlarmQuery>().GetActive(AlarmFilter.All, EverythingScope.Instance).Count.ShouldBe(5, node.Problems());
        IReadOnlyList<JournalEvent> journal = [];
        await Eventually.UntilAsync(async () =>
        {
            var now = DateTimeOffset.UtcNow;
            journal = (await node.Services.GetRequiredService<IHistoryQueries>().QueryEventsAsync(new EventQuery(now.AddHours(-1), now.AddHours(1), Kinds: ["script.*"]), new PageRequest(50), Ct)).Value.Items;
            return journal.Count >= 10;
        }, TimeSpan.FromSeconds(60), "the journal has the events", ct: Ct);
        journal.CountBy(e => e.Kind).OrderBy(k => k.Key).ShouldBe([new("script.ring-alarms.answered", 5), new("script.ring-events.asked", 5)]);
    }

    [Fact(DisplayName = "SCR_I_013: a script runs an automation, its event starts another, and a ring through an automation ends at the limit")]
    public async Task SCR_I_013_Scripts_and_automations_start_each_other_in_a_real_node()
    {
        await using var node = await StartAsync("scr013", new() { ["Identity:Mfa:RequireFor"] = "none" }, services => services.AddSingleton<IScriptingLicence, Licensed>(),
            new SchedulingModule(), new StateModule(), new HistoryModule(), new EventsModule(), new AuditModule(), new IdentityModule(), new CommandsModule(), new RightsModule(), new AlarmsModule(), new AutomationsModule(), new FilesModule(), new NotificationsModule(), new ScriptingModule());
        var admin = await UserAsync(node, "admin1", administrator: true);
        var robot = Guid.CreateVersion7();
        var (asks, answers) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        string Script(string key, string emits, string code) => JsonSerializer.Serialize(new
        {
            key,
            name = new { @default = key },
            identity = robot,
            entry = "main.js",
            eventTypes = new Dictionary<string, object> { [emits] = new { title = new { @default = emits }, severity = "warning", fields = new { } } },
            files = new Dictionary<string, string> { ["main.js"] = "import { on, events, automations } from 'watchpoint';\n" + code },
        });
        string Automation(string key, string trigger, string step) =>
            $$$"""{"key":"{{{key}}}","name":{"default":"{{{key}}}"},"identity":"{{{robot:D}}}","trigger":{{{trigger}}},"concurrency":{"policy":"parallel"},"nodes":[{{{step}}}],"edges":[]}""";
        const string Waits = """{"id":"done","type":"end","message":"{{trigger.caller}} {{trigger.parameters.name}}"}""";
        await PublishAsync(node, admin, ("identity.user", robot, EntryOperation.Create, """{"login":"ring-robot","displayName":"Ring robot","kind":"script","authSource":"none"}"""));
        await PublishAsync(node, admin, ("rights.grants", robot, EntryOperation.Create, """
            {"grants":[{"permission":"events.emit.script","scope":{"everything":true}},{"permission":"admin.systemEvents.view","scope":{"everything":true}},{"permission":"alarms.view","scope":{"everything":true}},
            {"permission":"automations.run","scope":{"everything":true}}]}
            """));

        // An event of the one script starts the automation, its alarm starts the other script, and the event of that starts the first one again.
        await PublishWithProofAsync(node, admin,
            ("scripts.script", asks, EntryOperation.Create, Script("ring-asks", "asked", "on.event({ path: 'script.ring-answers.answered' }, () => events.emit('asked'));")),
            ("scripts.script", answers, EntryOperation.Create, Script("ring-answers", "answered", """
                on.alarm({ transition: "raised", rule: "automation.raised" }, () => events.emit("answered"));
                export async function begin() { await events.emit("answered"); }
                export async function greet() {
                  const said = await automations.run("greets", { name: "Ada" });
                  const started = await automations.start("greets", { name: "Bob" });
                  let missing, wrong;
                  try { await automations.start("nobody"); } catch (e) { missing = e.code; }
                  try { await automations.start("greets", { name: 5 }); } catch (e) { wrong = e.code; }
                  return { said, started, missing, wrong };
                }
                """)),
            ("automations.automation", Guid.CreateVersion7(), EntryOperation.Create, Automation("ring-raises", """{"kind":"scriptEvent","events":["script.ring-asks.asked"]}""", """{"id":"tell","type":"raiseAlarm","text":"Asked","priority":300}""")),
            ("automations.automation", Guid.CreateVersion7(), EntryOperation.Create, Automation("greets", """{"kind":"called","parameters":[{"name":"name","type":"string","required":true}]}""", Waits)));
        var scripts = node.Services.GetRequiredService<IScriptHost>();
        await Eventually.UntilAsync(() => Task.FromResult(scripts.GetState(asks) is { Deployed: true } && scripts.GetState(answers) is { Deployed: true }), TimeSpan.FromSeconds(60), "the scripts run", ct: Ct);
        await ListensAsync(node);

        var greeted = await scripts.InvokeAsync(new ScriptInvocation(answers, "export:greet", "null", DateTimeOffset.UtcNow), Ct);
        greeted.Error.ShouldBeNull(node.Problems());
        var result = JsonDocument.Parse(greeted.Result!).RootElement;
        (result.GetProperty("said").GetProperty("succeeded").GetBoolean(), result.GetProperty("missing").GetString(), result.GetProperty("wrong").GetString())
            .ShouldBe((true, ScriptErrors.ApiNotFound, ScriptErrors.ApiInvalidArguments), greeted.Result);
        Guid[] runs = [result.GetProperty("said").GetProperty("run").GetGuid(), result.GetProperty("started").GetProperty("run").GetGuid()];
        (await scripts.InvokeAsync(new ScriptInvocation(answers, "export:begin", "null", DateTimeOffset.UtcNow), Ct)).Error.ShouldBeNull(node.Problems());
        await Eventually.UntilAsync(() => Task.FromResult(node.ProblemsNaming(ScriptErrors.LimitChain).Count > 0), TimeSpan.FromSeconds(60), "the ring ended", ct: Ct);

        // Each run of a script counts, those of the automation do not: five answers, five questions, five alarms.
        node.Services.GetRequiredService<IAlarmQuery>().GetActive(AlarmFilter.All, EverythingScope.Instance).Count.ShouldBe(5, node.Problems());

        // What the script did is in the audit as its own, and what the automation did because of it is not.
        IReadOnlyList<AuditEntry> audited = [];
        await Eventually.UntilAsync(async () =>
        {
            var now = DateTimeOffset.UtcNow;
            audited = (await node.Services.GetRequiredService<IAuditQuery>().QueryAsync(new AuditQuery(now.AddHours(-1), now.AddHours(1), ActionPrefixes: ["automations.", "alarms."]), new PageRequest(50), Ct)).Value.Items;
            return audited.Count >= 2;
        }, TimeSpan.FromSeconds(60), "both starts are in the audit", ct: Ct);
        audited.Select(a => (a.Action.Value, a.Actor.Kind, a.Actor.Id, a.Details!.Value.GetProperty("run").GetGuid()))
            .ShouldBe(runs.Select(r => ("automations.started", ActorKind.Script, (Guid?)answers, r)), ignoreOrder: true);
    }

    [Fact(DisplayName = "SCR_I_012: the clock starts one script, its message another, and that one writes to a person, after the alarms")]
    public async Task SCR_I_012_A_schedule_a_message_and_a_notification_in_a_real_node()
    {
        await using var node = await StartAsync("scr012", new() { ["Identity:Mfa:RequireFor"] = "none" }, services => services.AddSingleton<IScriptingLicence, Licensed>(),
            new SchedulingModule(), new StateModule(), new HistoryModule(), new EventsModule(), new IdentityModule(), new CommandsModule(), new RightsModule(), new AlarmsModule(), new AutomationsModule(), new FilesModule(), new NotificationsModule(), new ScriptingModule());
        var admin = await UserAsync(node, "admin1", administrator: true);
        var (robot, clock, post, keeper) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        string Script(string key, string code) => JsonSerializer.Serialize(new
        {
            key,
            name = new { @default = key },
            identity = robot,
            entry = "main.js",
            files = new Dictionary<string, string> { ["main.js"] = "import { on, messages, notify } from 'watchpoint';\n" + code },
        });
        await PublishAsync(node, admin, ("identity.user", robot, EntryOperation.Create, """{"login":"clock-robot","displayName":"Clock robot","kind":"script","authSource":"none"}"""));
        await PublishAsync(node, admin, ("rights.grants", robot, EntryOperation.Create, """{"grants":[{"permission":"notifications.send.script","scope":{"everything":true}}]}"""),
            ("notifications.contact", keeper, EntryOperation.Create, """{"name":"Keeper","email":"keeper@example.com"}"""),
            ("notifications.channel", Guid.CreateVersion7(), EntryOperation.Create, """{"instanceId":"email-default","kind":"email","email":{"host":"smtp.invalid","from":"wp@example.com"}}"""));
        await PublishWithProofAsync(node, admin,
            ("scripts.script", post, EntryOperation.Create, Script("post", """
                let said = null;
                export function last() { return said; }
                on.message("minutes", async (m) => {
                  await notify.send({ to: { contacts: ["Keeper"] }, channels: ["email"], subject: "Minute", body: m.payload.at, priority: "critical" });
                  try { await notify.send({ to: { users: ["nobody"] }, subject: "x", body: "x" }); } catch (e) { said = { from: m.from, at: m.payload.at, unknown: e.code }; }
                });
                """)),
            ("scripts.script", clock, EntryOperation.Create, Script("clock", "on.schedule({ cron: '* * * * *' }, (t) => messages.publish('minutes', { at: t.time, edge: t.edge }));")));
        var scripts = node.Services.GetRequiredService<IScriptHost>();
        await Eventually.UntilAsync(() => Task.FromResult(scripts.GetState(clock) is { Deployed: true } && scripts.GetState(post) is { Deployed: true }), TimeSpan.FromSeconds(60), "the scripts run", ct: Ct);

        // The next full minute.
        var result = default(JsonElement);
        await Eventually.UntilAsync(async () =>
        {
            result = JsonDocument.Parse((await scripts.InvokeAsync(new ScriptInvocation(post, "export:last", "null", DateTimeOffset.UtcNow), Ct)).Result ?? "null").RootElement;
            return result.ValueKind == JsonValueKind.Object;
        }, TimeSpan.FromSeconds(90), "a minute began", ct: Ct);
        (result.GetProperty("from").GetString(), result.GetProperty("unknown").GetString()).ShouldBe(("clock", ScriptErrors.ApiNotFound), node.Problems());
        result.GetProperty("at").GetDateTimeOffset().Second.ShouldBe(0);

        // It waited for its turn and was tried; the mail server does not exist.
        IReadOnlyList<NotificationMessageDto> sent = [];
        await Eventually.UntilAsync(async () =>
        {
            sent = (await node.Services.GetRequiredService<INotificationService>().QueryAsync(new NotificationQuery(), new PageRequest(10), Ct)).Items;
            return sent.Any(m => m.Attempts > 0);
        }, TimeSpan.FromSeconds(60), "the worker took it", ct: Ct);
        sent.Count.ShouldBeInRange(1, 2, "one for each minute");
        sent.ShouldAllBe(m => m.Kind == NotificationKind.ScriptMessage.Value);
        node.Services.GetRequiredService<ITimeTriggerService>().NextFire("scripts", clock.ToString("D")).ShouldBeNull("the clock of the scripts is their own");
    }

    [Fact(DisplayName = "SCR_I_014: scripts define devices that are like any other, a ring through them ends at the limit, and they go with their script")]
    public async Task SCR_I_014_Devices_of_scripts_in_a_real_node()
    {
        await using var node = await StartAsync("scr014", new() { ["Identity:Mfa:RequireFor"] = "none" }, services => services.AddSingleton<IScriptingLicence, Licensed>(),
            new SchedulingModule(), new StateModule(), new HistoryModule(), new EventsModule(), new AuditModule(), new IdentityModule(), new CommandsModule(), new RightsModule(), new AlarmsModule(), new AutomationsModule(), new FilesModule(), new NotificationsModule(), new ScriptingModule());
        var admin = await UserAsync(node, "admin1", administrator: true);
        var (robot, left, right) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        var place = node.Registry.GetLocationTree().Single(l => l.ParentId is null).Id;
        string Script(string key, bool enabled = true) => JsonSerializer.Serialize(new
        {
            key,
            name = new { @default = key },
            identity = robot,
            enabled,
            entry = "main.js",
            files = new Dictionary<string, string>
            {
                ["main.js"] = $$"""
                    import { on, virtual, devices, commands } from "watchpoint";
                    const at = { name: "{{key}}", location: "{{place.Value:D}}" };
                    on.property({ scope: { types: ["generic.analog-input"] }, property: "measurement.value" }, (c) => virtual.set("count", "measurement.value", c.value + 1));
                    export async function begin() {
                      const device = await virtual.define({ ...at, id: "count", type: "generic.analog-input" });
                      await virtual.set("count", "measurement.value", 0);
                      return device.id;
                    }
                    export async function set(value) { await virtual.set("count", "measurement.value", value); }
                    export async function order() {
                      const lamp = await virtual.define({ ...at, id: "lamp", name: "{{key}} lamp", type: "generic.binary-output" });
                      try { return (await commands.send(lamp, "switchable.switchOn")).error.code; } catch (e) { return e.code; }
                    }
                    """,
            },
        });
        await PublishAsync(node, admin, ("identity.user", robot, EntryOperation.Create, """{"login":"count-robot","displayName":"Count robot","kind":"script","authSource":"none"}"""));
        await PublishAsync(node, admin, ("rights.grants", robot, EntryOperation.Create, """
            {"grants":[{"permission":"operate.devices.view","scope":{"everything":true}},{"permission":"commands.switchable.switchOn","scope":{"everything":true}}]}
            """));
        await PublishWithProofAsync(node, admin, ("scripts.script", left, EntryOperation.Create, Script("left")), ("scripts.script", right, EntryOperation.Create, Script("right")));
        var scripts = node.Services.GetRequiredService<IScriptHost>();
        await Eventually.UntilAsync(() => Task.FromResult(scripts.GetState(left) is { Deployed: true } && scripts.GetState(right) is { Deployed: true }), TimeSpan.FromSeconds(60), "the scripts run", ct: Ct);
        await Eventually.UntilAsync(() => Task.FromResult(node.Logs.Entries.Any(e => e.EventId == 3028)), TimeSpan.FromSeconds(60), "the node listens for its scripts", ct: Ct);
        async Task<ScriptInvocationResult> CallAsync(Guid script, string handler, string arguments = "null") =>
            await scripts.InvokeAsync(new ScriptInvocation(script, "export:" + handler, arguments, DateTimeOffset.UtcNow), Ct);

        // Without the right there is nothing; the administrator gives it for the place.
        (await CallAsync(left, "begin")).Error.ShouldNotBeNull();
        node.Registry.GetServersOfConnection(ConnectionId.From(left)).ShouldBeEmpty();
        await PublishAsync(node, admin, ("rights.grants", robot, EntryOperation.Update, $$$"""
            {"grants":[{"permission":"operate.devices.view","scope":{"everything":true}},{"permission":"commands.switchable.switchOn","scope":{"everything":true}},
            {"permission":"devices.virtual.script","scope":{"locations":["{{{place.Value:D}}}"]}}]}
            """));
        var counts = new Dictionary<Guid, DeviceId>();
        foreach (var script in new[] { left, right })
        {
            var begun = await CallAsync(script, "begin");
            begun.Error.ShouldBeNull(node.Problems());
            counts[script] = DeviceId.From(JsonDocument.Parse(begun.Result!).RootElement.GetGuid());
        }

        // Each change of the one starts the other, until ten runs followed from one another.
        var states = node.Services.GetRequiredService<IStateReader>();
        var number = PropertyPath.FromTrusted("measurement.value");
        decimal? Value(Guid script) => states.Get(counts[script].Value).Value.Properties.GetValueOrDefault(number)?.Value?.AsDecimal();
        await Eventually.UntilAsync(() => Task.FromResult(Value(left) == 0 && Value(right) == 0), TimeSpan.FromSeconds(30), "both values are known", ct: Ct);
        (await CallAsync(left, "set", "100")).Error.ShouldBeNull(node.Problems());
        await Eventually.UntilAsync(() => Task.FromResult(node.ProblemsNaming(ScriptErrors.LimitChain).Count > 0), TimeSpan.FromSeconds(60), "the ring ended", ct: Ct);
        (Value(left), Value(right)).ShouldBe((108m, 109m), node.Problems());
        states.Get(counts[left].Value).Value.Health.Connectivity.ShouldBe(Connectivity.Online);

        // They take no commands, whoever gives them.
        (await CallAsync(left, "order")).Result.ShouldBe("\"commands.connection.missing\"", node.Problems());

        // An alarm rule names a device: the script stays as long as it does.
        var rule = new AlarmRule
        {
            Id = AlarmRuleId.New(),
            Key = "site.leftCount",
            Name = LocalizedName.Of("Left count"),
            Trigger = new RuleTrigger.OnEvent(["health.wentOffline"], null, new EndMode.Immediate()),
            Scope = new RuleScope { Devices = [counts[left]] },
            Lifecycle = new LifecyclePolicy(),
            Priority = 300,
        };
        await PublishAsync(node, admin, (AlarmDocuments.RuleType, rule.Id.Value, EntryOperation.Create, AlarmDocuments.Of(rule).Content.GetRawText()));
        (await DraftAsync(node, admin, ("scripts.script", left, EntryOperation.Delete, null))).Problems.ShouldContain(p => p.Code == ScriptErrors.VirtualInUse);

        // Switched off, its devices can no longer be relied on.
        await PublishAsync(node, admin, ("scripts.script", left, EntryOperation.Update, Script("left", enabled: false)));
        await Eventually.UntilAsync(() => Task.FromResult(states.Get(counts[left].Value).Value.ServerUnavailable), TimeSpan.FromSeconds(60), "its server is offline", ct: Ct);
        states.Get(counts[right].Value).Value.ServerUnavailable.ShouldBeFalse();

        await PublishAsync(node, admin, ("scripts.script", left, EntryOperation.Delete, null), (AlarmDocuments.RuleType, rule.Id.Value, EntryOperation.Delete, null));
        await Eventually.UntilAsync(() => Task.FromResult(node.Registry.GetServersOfConnection(ConnectionId.From(left)).Count == 0), TimeSpan.FromSeconds(60), "its devices went with it", ct: Ct);
        node.Registry.GetDevice(counts[left]).IsSuccess.ShouldBeFalse();
        node.Registry.GetDevice(counts[right]).IsSuccess.ShouldBeTrue();

        IReadOnlyList<AuditEntry> audited = [];
        await Eventually.UntilAsync(async () =>
        {
            var now = DateTimeOffset.UtcNow;
            audited = (await node.Services.GetRequiredService<IAuditQuery>().QueryAsync(new AuditQuery(now.AddHours(-1), now.AddHours(1), ActionPrefixes: ["scripts."]), new PageRequest(50), Ct)).Value.Items;
            return audited.Count >= 3;
        }, TimeSpan.FromSeconds(60), "the audit has them", ct: Ct);
        audited.Select(a => (a.Action.Value, a.Actor.Kind, a.Actor.Id)).ShouldBe(
            [("scripts.deviceDefined", ActorKind.Script, left), ("scripts.deviceDefined", ActorKind.Script, left), ("scripts.deviceDefined", ActorKind.Script, right)], ignoreOrder: true);
    }

    [Fact(DisplayName = "SCR_I_015: another system starts a script with a signed request, once, and hears what the script says")]
    public async Task SCR_I_015_Webhooks_of_scripts_in_a_real_node()
    {
        await using var node = await StartAsync("scr015", new() { ["Identity:Mfa:RequireFor"] = "none" }, services => services.AddSingleton<IScriptingLicence, Licensed>(),
            new SchedulingModule(), new StateModule(), new HistoryModule(), new EventsModule(), new AuditModule(), new IdentityModule(), new CommandsModule(), new RightsModule(), new AlarmsModule(), new AutomationsModule(), new FilesModule(), new NotificationsModule(), new ScriptingModule());
        var admin = await UserAsync(node, "admin1", administrator: true);
        var (robot, script) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        string Script(string hook) => JsonSerializer.Serialize(new
        {
            key = "occupancy",
            name = new { @default = "Occupancy" },
            identity = robot,
            entry = "main.js",
            files = new Dictionary<string, string>
            {
                ["main.js"] = $$"""
                    import { on } from "watchpoint";
                    let calls = 0;
                    on.webhook("{{hook}}", { schema: { type: "object", required: ["count"], properties: { count: { type: "integer" } } } }, async (req) => {
                      if (req.body.count < 0) throw new Error("secret text of the author");
                      return { status: 201, body: { id: req.id, calls: ++calls, count: req.body.count } };
                    });
                    """,
            },
        });
        await PublishAsync(node, admin, ("identity.user", robot, EntryOperation.Create, """{"login":"hook-robot","displayName":"Hook robot","kind":"script","authSource":"none"}"""));
        await PublishWithProofAsync(node, admin, ("scripts.script", script, EntryOperation.Create, Script("in")));
        var scripts = node.Services.GetRequiredService<IScriptHost>();
        await Eventually.UntilAsync(() => Task.FromResult(scripts.GetState(script) is { Deployed: true }), TimeSpan.FromSeconds(60), "the script runs", ct: Ct);

        var tokens = ((SignInOutcome.Signed)(await SignInAsync(node, "admin1", ClientKind.Desktop)).Value).Tokens;
        using var http = new HttpClient { BaseAddress = node.BaseAddress }.WithToken(tokens.AccessToken);
        using var outside = new HttpClient { BaseAddress = node.BaseAddress };
        async Task<HttpResponseMessage> SecretAsync(string hook, bool proven = true)
        {
            var proof = proven ? (await node.Services.GetRequiredService<IAuthenticationService>().StepUpAsync(tokens.Session, new StepUpRequest(UserPassword), Ct)).Value.StepUpToken : null;
            return await http.PostAsJsonAsync($"/api/v1/scripts/{script}/hooks/{hook}/secret", new { stepUpToken = proof }, ApiJson.Options, Ct);
        }

        (await SecretAsync("in", proven: false)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await SecretAsync("out")).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var made = await SecretAsync("in");
        made.StatusCode.ShouldBe(HttpStatusCode.OK, await made.Content.ReadAsStringAsync(Ct));
        var hook = await made.Content.ReadFromJsonAsync<JsonElement>(ApiJson.Options, Ct);
        var (path, secret) = (hook.GetProperty("path").GetString()!, hook.GetProperty("secret").GetString()!);

        async Task<(HttpStatusCode Status, string? Type, string Text)> SendAsync(string to, string key, string id, string body)
        {
            var t = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            var mac = Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes($"{t}.{id}.{body}")));
            using var request = new HttpRequestMessage(HttpMethod.Post, to) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            request.Headers.Add(HookSignature.Header, $"t={t},id={id},v1={mac}");
            using var answer = await outside.SendAsync(request, Ct);
            return (answer.StatusCode, answer.Content.Headers.ContentType?.MediaType, await answer.Content.ReadAsStringAsync(Ct));
        }

        // Whoever cannot sign hears the same, whatever there is.
        const string Three = """{"count":3}""";
        var wrong = await SendAsync(path, "wrong", "e1", Three);
        var nothing = await SendAsync("/api/v1/scripts/hooks/nobody/in", secret, "e1", Three);
        (wrong.Status, nothing.Status).ShouldBe((HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized));
        JsonDocument.Parse(wrong.Text).RootElement.GetProperty("code").GetString().ShouldBe("common.unauthenticated");

        // Two at the same moment are one run.
        var both = await Task.WhenAll(SendAsync(path, secret, "e1", Three), SendAsync(path, secret, "e1", Three));
        both.Select(b => b.Status).ShouldBeSubsetOf([HttpStatusCode.Created, HttpStatusCode.Conflict]);
        (await SendAsync(path, secret, "e1", Three)).ShouldBe((HttpStatusCode.Created, "application/json", """{"id":"e1","calls":1,"count":3}"""), node.Problems());
        (await SendAsync(path, secret, "e2", Three)).Text.ShouldBe("""{"id":"e2","calls":2,"count":3}""");

        var misfit = await SendAsync(path, secret, "e3", "{}");
        (misfit.Status, misfit.Text.Contains("common.validation.failed", StringComparison.Ordinal)).ShouldBe((HttpStatusCode.BadRequest, true), misfit.Text);
        var failed = await SendAsync(path, secret, "e4", """{"count":-1}""");
        (failed.Status, failed.Text.Contains(ScriptErrors.ScriptError, StringComparison.Ordinal), failed.Text.Contains("author", StringComparison.Ordinal)).ShouldBe((HttpStatusCode.InternalServerError, true, false), failed.Text);

        // Three ran and are noted; what is over can be taken again and is deleted by the clock.
        var calls = node.Services.GetRequiredService<IHookCalls>();
        (await node.ScalarAsync<long>("SELECT count(*) FROM wp_scripting.hook_calls WHERE answer IS NOT NULL", Ct)).ShouldBe(3);
        var (call, now) = (new HookCall(script, "in", "id:race"), DateTimeOffset.UtcNow);
        (await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => calls.TakeAsync(call, now, now.AddMinutes(5), Ct)))).Count(c => c.IsNew).ShouldBe(1);
        (await calls.TakeAsync(call, now.AddMinutes(4), now.AddMinutes(9), Ct)).IsNew.ShouldBeFalse();
        (await calls.TakeAsync(call, now.AddMinutes(6), now.AddMinutes(11), Ct)).IsNew.ShouldBeFalse("it came again, signed anew");
        (await calls.TakeAsync(call, now.AddMinutes(12), now.AddMinutes(17), Ct)).IsNew.ShouldBeTrue();
        await calls.TidyAsync(now.AddMinutes(7), Ct);
        (await node.ScalarAsync<long>("SELECT count(*) FROM wp_scripting.hook_calls", Ct)).ShouldBe(1);

        // A version without the webhook ends its secret.
        await PublishWithProofAsync(node, admin, ("scripts.script", script, EntryOperation.Update, Script("other")));
        var vault = node.Services.GetRequiredService<Watchpoint.Secrets.Contracts.ISecretVault>();
        await Eventually.UntilAsync(async () => (await vault.ListAsync(new Watchpoint.Secrets.Contracts.SecretOwner("Scripting.Hooks", script), Ct)).Count == 0, TimeSpan.FromSeconds(60), "the secret went", ct: Ct);
        (await SendAsync(path, secret, "e5", Three)).Status.ShouldBe(HttpStatusCode.Unauthorized);
    }

    /// <summary>Waits until the node reads its logs for the scripts: what was before starts nothing. Events are in two, that of the devices and that of the system.</summary>
    private static Task ListensAsync(ConnectionNode node) =>
        Eventually.UntilAsync(() => Task.FromResult(node.Logs.Entries.Count(e => e.EventId == 3028) >= 2), TimeSpan.FromSeconds(60), "the node listens for its scripts", ct: Ct);

    private static ConnectionId ConnectionOf(ConnectionNode node, DeviceId device) =>
        node.Registry.GetServer(node.Registry.GetDevice(device).Value.ServerId).Value.ConnectionId;

    private static async Task PublishWithProofAsync(ConnectionNode node, UserId owner, params (string Type, Guid Id, EntryOperation Operation, string? Json)[] entries) =>
        await PublishWithProofAsync(node, await DraftAsync(node, owner, entries));

    private static async Task PublishWithProofAsync(ConnectionNode node, Draft draft)
    {
        var session = ((SignInOutcome.Signed)(await SignInAsync(node, "admin1", ClientKind.Desktop)).Value).Tokens.Session;
        var proof = (await node.Services.GetRequiredService<IAuthenticationService>().StepUpAsync(session, new StepUpRequest(UserPassword), Ct)).Value;
        var result = await node.Services.GetRequiredService<IDraftPublisher>().PublishDraftAsync(draft.Id, draft.Owner, draft.Version, null, null, new PublishProof(proof.StepUpToken, session), Ct);
        result.IsSuccess.ShouldBeTrue(result.IsSuccess ? null : result.Error.Code.Value + " " + string.Join("; ", draft.Problems.Select(p => p.Code + " " + p.Path)) + Environment.NewLine + node.Problems());
    }

    private sealed class Licensed : IScriptingLicence
    {
        public bool IsScriptingLicensed => true;
    }
}
