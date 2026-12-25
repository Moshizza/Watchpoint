using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Automations.Contracts;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Host.Modules;
using Watchpoint.IntegrationTests.Integrations;
using Watchpoint.Kernel.Ids;
using Watchpoint.Model.Documents;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Rights.Contracts;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.IntegrationTests.Configuration;

public sealed partial class ModuleConfigIntegrationTests
{
    private static readonly string[] _flowPermissions = ["config.automations.view", "config.automations.edit", "config.publish"];

    [Fact]
    [Trait("spec", "AUT")]
    public async Task AUT_I_009_An_automation_publishes_with_its_rights_reloads_and_rolls_back()
    {
        await using var node = await StartAsync("aut009", new SchedulingModule(), new StateModule(), new HistoryModule(), new EventsModule(), new IdentityModule(), new CommandsModule(), new RightsModule(),
            new AlarmsModule(), new AutomationsModule());
        var admin = await UserAsync(node, "admin1", administrator: true);
        var editor = await UserAsync(node, "flows", administrator: false);
        await node.Services.GetRequiredService<IGrantStore>().ReplaceAsync(editor, [.. _flowPermissions.Select(p =>
            new RightGrant(RightGrantId.New(), editor, PermissionCode.FromTrusted(p), GrantScope.All, null, GrantConstraints.None, new GrantSource.Manual(), DateTimeOffset.UtcNow, admin))], Ct);
        var robot = Guid.CreateVersion7();
        var nights = Guid.CreateVersion7();
        var flow = Guid.CreateVersion7();
        string Flow(string mode, bool enabled = true) => $$$"""
            {"key":"door-forced","name":{"default":"Door forced"},"enabled":{{{(enabled ? "true" : "false")}}},"identity":"{{{robot}}}",
             "trigger":{"kind":"event","events":["doorPosition.forced"],"scope":{"types":["ac.door"]},"condition":"inSchedule('nights')"},
             "concurrency":{"policy":"queue"},
             "nodes":[{"id":"lock","type":"command","target":{"deviceId":"{{trigger.device}}"},"command":"doorMode.setMode","arguments":{"mode":"{{{mode}}}"}}]}
            """;
        await PublishAsync(node, admin,
            ("identity.user", robot, EntryOperation.Create, """{"login":"door-robot","displayName":"Door robot","kind":"script","authSource":"none"}"""),
            ("scheduling.calendar", nights, EntryOperation.Create, """{"key":"nights","name":{"default":"Nights"}}"""));

        // The robot has no right yet; what is wrong is said while editing.
        var refused = await DraftAsync(node, admin, ("automations.automation", flow, EntryOperation.Create, Flow("unlocked")));
        refused.Problems.ShouldContain(p => p.Code == AutomationErrors.IdentityMissingRights && p.Severity == ProblemSeverity.Error);
        (await TryPublishAsync(node, refused)).IsSuccess.ShouldBeFalse();

        await PublishAsync(node, admin, ("rights.grants", robot, EntryOperation.Create, """{"grants":[{"permission":"commands.doorMode.setMode","scope":{"everything":true}},{"permission":"operate.devices.view","scope":{"everything":true}}]}"""));
        await PublishAsync(node, admin, ("automations.automation", flow, EntryOperation.Create, Flow("unlocked")));
        (await node.ScalarAsync<long>("SELECT version FROM wp_automations.definitions WHERE key = 'door-forced'", Ct)).ShouldBe(1);

        // Somebody without the rights of the robot cannot let it act, a critical command needs a proof, and switching off needs neither.
        (await DraftAsync(node, editor, ("automations.automation", flow, EntryOperation.Update, Flow("normal")))).Problems.ShouldContain(p => p.Code == AutomationErrors.IdentityDelegation);
        (await TryPublishAsync(node, await DraftAsync(node, admin, ("automations.automation", flow, EntryOperation.Update, Flow("lockedDown"))))).Error.Code.Value.ShouldBe("identity.stepup.required");
        await PublishAsync(node, editor, ("automations.automation", flow, EntryOperation.Update, Flow("lockedDown", enabled: false)));

        // What the automation needs stays.
        (await DraftAsync(node, admin, ("identity.user", robot, EntryOperation.Delete, null))).Problems.ShouldContain(p => p.Code == ConfigurationErrors.ReferenceInUse);
        (await DraftAsync(node, admin, ("scheduling.calendar", nights, EntryOperation.Delete, null))).Problems.ShouldContain(p => p.Code == "scheduling.calendar.in_use");

        await node.RestartAsync(Ct);
        var stored = (await node.Services.GetRequiredService<IConfigObjectTypeRegistry>().Find("automations.automation")!.LoadAsync(flow, Ct))!;
        stored.Version.ShouldBe(2);
        stored.Content.GetProperty("enabled").GetBoolean().ShouldBeFalse();

        await RollbackAsync(node, admin, await node.ScalarAsync<long>("SELECT max(version) FROM wp_config.versions", Ct));
        stored = (await node.Services.GetRequiredService<IConfigObjectTypeRegistry>().Find("automations.automation")!.LoadAsync(flow, Ct))!;
        stored.Content.GetProperty("enabled").GetBoolean().ShouldBeTrue();
        stored.Content.GetProperty("nodes")[0].GetProperty("arguments").GetProperty("mode").GetString().ShouldBe("unlocked");

        await PublishAsync(node, admin, ("automations.automation", flow, EntryOperation.Delete, null));
        (await node.ScalarAsync<long>("SELECT count(*) FROM wp_automations.definitions", Ct)).ShouldBe(0);
    }

    [Fact]
    [Trait("spec", "AUT")]
    public async Task AUT_I_010_A_trigger_asks_for_its_run_once_also_when_the_node_stops_and_reads_the_records_again()
    {
        await using var node = await StartAsync("aut010", new SchedulingModule(), new StateModule(), new HistoryModule(), new EventsModule(), new IdentityModule(), new CommandsModule(),
            new RightsModule(), new AlarmsModule(), new AutomationsModule());
        var admin = await UserAsync(node, "admin1", administrator: true);
        var robot = Guid.CreateVersion7();
        var door = await DoorAsync(node);
        var connection = node.Registry.GetServer(node.Registry.GetDevice(door).Value.ServerId).Value.ConnectionId;
        await PublishAsync(node, admin,
            ("identity.user", robot, EntryOperation.Create, """{"login":"door-robot","displayName":"Door robot","kind":"script","authSource":"none"}"""),
            ("rights.grants", robot, EntryOperation.Create, """{"grants":[{"permission":"operate.devices.view","scope":{"everything":true}}]}"""));
        string Flow(string key, string trigger) => $$$"""
            {"key":"{{{key}}}","name":{"default":"{{{key}}}"},"identity":"{{{robot}}}","trigger":{{{trigger}}},"concurrency":{"policy":"queue"},"nodes":[{"id":"done","type":"end"}]}
            """;
        await PublishAsync(node, admin,
            ("automations.automation", Guid.CreateVersion7(), EntryOperation.Create, Flow("forced", """{"kind":"event","events":["doorPosition.forced"],"scope":{"types":["ac.door"]}}""")),
            ("automations.automation", Guid.CreateVersion7(), EntryOperation.Create, Flow("opened", """{"kind":"property","scope":{"types":["ac.door"]},"condition":"device.doorPosition.position == 'open'"}""")));

        Observation Position(string code) => new()
        {
            Id = Guid.CreateVersion7(),
            Kind = ObservationKind.Property,
            Device = door,
            Property = PropertyPath.FromTrusted("doorPosition.position"),
            Value = WpValue.Enum(code),
            Connection = connection,
        };
        Observation[] batch =
        [
            Position("closed"), Position("open"),
            new() { Id = Guid.CreateVersion7(), Kind = ObservationKind.Event, Device = door, Event = EventPath.FromTrusted("doorPosition.forced"), Connection = connection },
            Position("closed"), Position("open"),
        ];
        foreach (var observation in batch)
        {
            var taken = await node.Services.GetRequiredService<IObservationIngest>().IngestAsync([observation], Ct);
            taken.Accepted.ShouldBe(1, string.Join(", ", taken.Rejected.Select(r => r.Error.Code.Value)));
        }

        async Task<List<Guid>> RequestsAsync() => [.. (await node.ReadLogAsync(Ct)).Where(r => r.Envelope.Kind == "automation.startRequested").Select(r => r.Envelope.Id)];
        await Eventually.UntilAsync(async () => (await RequestsAsync()).Count == 3, TimeSpan.FromSeconds(30), "opened twice, forced once", ct: Ct);
        var before = await RequestsAsync();

        // As after a crash before the first snapshot: the node does not know how far it was and looks at every record again.
        await node.RestartAsync(() => node.ScalarAsync<object>("DELETE FROM wp_state.checkpoints WHERE consumer = 'automations' RETURNING 1", Ct), Ct);
        await node.Services.GetRequiredService<IObservationIngest>().IngestAsync([Position("closed"), Position("open")], Ct);
        await Eventually.UntilAsync(async () => (await RequestsAsync()).Count >= 4, TimeSpan.FromSeconds(30), "the triggers work after the start", ct: Ct);

        var after = await RequestsAsync();
        after.Count.ShouldBe(4, node.Problems());
        after.Take(3).ShouldBe(before);
    }

    private static async Task<DeviceId> DoorAsync(ConnectionNode node)
    {
        var server = ServerId.New();
        var door = DeviceId.New();
        (await node.Services.GetRequiredService<IRegistryWriter>().ApplyAsync(new RegistryChangeBatch(
        [
            new RegistryChange.UpsertServer(new Server(server, new TypeRef(TypeId.FromTrusted("generic.server"), SemVersion.Parse("1.0.0").Value), ConnectionId.New(), null, "srv-1", null, "Server",
                node.Root, [], new Dictionary<string, WpValue>(), true, false, 0)),
            new RegistryChange.UpsertDevice(new Device(door, new TypeRef(TypeId.FromTrusted("ac.door"), SemVersion.Parse("1.0.0").Value), server, null, "door-1", null, "Door 1", node.Root, [],
                new Dictionary<string, WpValue>(), new Dictionary<CustomFieldId, WpValue>(), new HashSet<CapabilityId>(), null, true, false, false, default, 0)),
        ]), new Watchpoint.Registry.Contracts.ChangeContext(null, "test"), Ct)).IsSuccess.ShouldBeTrue();
        return door;
    }
}
