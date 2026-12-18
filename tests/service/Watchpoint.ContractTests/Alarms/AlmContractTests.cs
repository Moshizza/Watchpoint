using System.Net.Http.Json;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Actions;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Commands.Contracts;
using Watchpoint.ContractTests.Integrations;
using Watchpoint.Integration.Simulator.Engine;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.State.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;
using static Watchpoint.ContractTests.Ingest;

namespace Watchpoint.ContractTests.Alarms;

/// <summary>ALM ↔ PIP, STA and CMD (integration matrix §3).</summary>
[Trait("layer", "C")]
[Trait("spec", "ALM")]
public sealed class AlmContractTests(PostgresContainerFixture postgres)
{
    private static readonly PropertyPath _binary = PropertyPath.FromTrusted("binaryValue.value");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task X_ALM_PIP_C_001_Alarm_follow_up_records_are_appended_before_the_next_input_record_of_the_partition()
    {
        await using var node = await ContractNode.StartAsync(postgres, nameof(X_ALM_PIP_C_001_Alarm_follow_up_records_are_appended_before_the_next_input_record_of_the_partition), Ct,
            new ContractNodeOptions { Seed = false });
        var (connection, devices) = await DevicesAsync(node, ("generic.binary-input", null));
        var input = devices[0];
        // Scoped by type, as the templates are: the expression is checked against the type's properties (the only device of the type is this one).
        await AlarmSteps.SaveAsync(node, AlarmSteps.Rule("contract.input.on", new RuleScope(Types: [TypeId.FromTrusted("generic.binary-input")]),
            new RuleTrigger.OnState("device.binaryValue.value")));

        // On, off, on, off: each ingest completes once its batch and the follow-ups it caused are in the log (PIP §8).
        bool[] values = [true, false, true, false];
        foreach (var value in values)
        {
            await IngestAsync(node, [Observe(input, connection, _binary, WpValue.Bool(value))]);
        }

        var types = node.Get<ILogRecordTypeRegistry>();
        var partition = (await node.ReadLogAsync(Ct)).Where(r => r.Envelope.P == Partitioning.Of(input)).OrderBy(r => r.Sequence).ToList();
        var inputs = partition.Select((r, i) => (r, i)).Where(x => x.r.Envelope.Kind == RecordKinds.Property && x.r.Envelope.Dev == input).Select(x => x.i).ToList();
        inputs.Count.ShouldBe(values.Length, string.Join(", ", partition.Select(r => r.Envelope.Kind)));
        var alarms = partition.Select((r, i) => (r, i)).Where(x => x.r.Envelope.Kind.StartsWith("alarm.", StringComparison.Ordinal)).ToList();
        alarms.ShouldNotBeEmpty();
        alarms.ShouldAllBe(x => x.r.Envelope.Dev == input, "a device alarm's records are in its device's partition");

        // Between two inputs there are only the follow-ups of the first: raised after "on", resolved after "off".
        string[] Between(int from, int to) => [.. partition.Skip(from + 1).Take(to - from - 1).Select(r => r.Envelope.Kind)];
        Between(inputs[0], inputs[1]).ShouldContain("alarm.raised");
        Between(inputs[1], inputs[2]).ShouldContain("alarm.resolved");
        for (var i = 0; i < inputs.Count; i++)
        {
            var next = i + 1 < inputs.Count ? inputs[i + 1] : partition.Count;
            Between(inputs[i], next).ShouldAllBe(k => k.StartsWith("alarm.", StringComparison.Ordinal),
                $"only follow-ups after input {i} ({values[i]}): {string.Join(", ", partition.Select(r => r.Envelope.Kind))}");
        }

    }

    [Fact]
    public async Task X_ALM_STA_C_001_State_rule_templates_are_evaluated_on_real_STA_values()
    {
        await using var node = await ContractNode.StartAsync(postgres, nameof(X_ALM_STA_C_001_State_rule_templates_are_evaluated_on_real_STA_values), Ct,
            new ContractNodeOptions { Seed = false });

        // One device of each type a state template is for: MOD's defaultAlarmRules install the templates as site rules (ALM §4.4).
        var (connection, devices) = await DevicesAsync(node,
            ("ac.door", null),
            ("generic.analog-input", new Dictionary<string, WpValue> { ["alarmAbove"] = WpValue.Decimal(80m) }),
            ("intrusion.zone", null));
        var (door, analog, zone) = (devices[0], devices[1], devices[2]);
        var cases = new (string Template, DeviceId Device, PropertyPath Path, WpValue Normal, WpValue Triggering)[]
        {
            ("std.ac.door.heldOpen", door, PropertyPath.FromTrusted("doorPosition.position"), WpValue.Enum("closed"), WpValue.Enum("heldOpen")),
            ("std.analog.threshold", analog, PropertyPath.FromTrusted("measurement.value"), WpValue.Decimal(50m), WpValue.Decimal(95m)),
            ("std.intrusion.tamper", zone, PropertyPath.FromTrusted("tamper.tampered"), WpValue.Bool(false), WpValue.Bool(true)),
        };
        var rules = node.Get<AlarmRuleService>();
        var installed = await Eventually.UntilAsync(
            () => cases.Select(c => rules.List().FirstOrDefault(r => r.TemplateKey == c.Template)).ToList() is var found && found.All(r => r is not null) ? found : null,
            TestTimeouts.Container, "the state templates installed as rules", ct: Ct);
        installed.ShouldAllBe(r => r!.Trigger is RuleTrigger.OnState);

        // Normal values: STA holds them, no alarm.
        await IngestAsync(node, [.. cases.Select(c => Observe(c.Device, connection, c.Path, c.Normal))]);
        await WaitAppliedAsync(node);
        var states = node.Get<IStateReader>();
        cases.ShouldAllBe(c => states.Get(c.Device.Value).Value.Properties[c.Path].Value == c.Normal);
        AlarmSteps.Active(node).ShouldBeEmpty();

        // Triggering values: each template's rule raises its alarm on its device, from the value STA holds.
        await IngestAsync(node, [.. cases.Select(c => Observe(c.Device, connection, c.Path, c.Triggering))]);
        for (var i = 0; i < cases.Length; i++)
        {
            var (template, device, path, _, triggering) = cases[i];
            var alarm = await AlarmSteps.UntilAsync(node, a => a.RuleId == installed[i]!.Id && a.Source.Device == device, $"{template} raised on its device (summary {states.Get(device.Value).Value.Summary}, value {states.Get(device.Value).Value.Properties[path].Value})");
            alarm.ConditionActive.ShouldBeTrue();
            states.Get(device.Value).Value.Properties[path].Value.ShouldBe(triggering);
        }

        // Back to normal: the conditions end on the new STA values.
        await IngestAsync(node, [.. cases.Select(c => Observe(c.Device, connection, c.Path, c.Normal))]);
        for (var i = 0; i < cases.Length; i++)
        {
            var (template, device, _, _, _) = cases[i];
            await AlarmSteps.UntilAsync(node, a => a.RuleId == installed[i]!.Id && a.Source.Device == device && !a.ConditionActive && a.ResolvedAt is not null,
                $"{template} resolved");
        }
    }

    [Fact]
    public async Task X_ALM_CMD_C_001_Alarm_action_command_creates_a_CMD_command_with_the_alarm_action_issuer_and_correlation()
    {
        await using var sim = await Simulators.Wpsim.StartAsync(new SimulatorSettings(Doors: 3, Areas: 0, Inputs: 0, Outputs: 0, Analogs: 0,
            Scenario: """{ "loop": false, "steps": [] }"""));
        await using var node = await ContractNode.StartAsync(postgres, nameof(X_ALM_CMD_C_001_Alarm_action_command_creates_a_CMD_command_with_the_alarm_action_issuer_and_correlation), Ct);
        var door = Simulators.DoorId(node, await Simulators.ConnectRemoteAsync(node, sim));

        // The alarm-actions identity (ALM §15) acts under the rights the administrator grants it.
        var identity = await node.Get<IAlarmActionIdentity>().GetAsync(Ct);
        using (var admin = await node.AdminAsync(Ct))
        {
            using var granted = await admin.PutAsJsonAsync($"api/v1/users/{identity.Value}/grants",
                new { grants = new[] { new { permission = "commands.openable.open", scope = new { everything = true } } } }, Ct);
            granted.IsSuccessStatusCode.ShouldBeTrue(await granted.Content.ReadAsStringAsync(Ct));
        }

        var rule = await AlarmSteps.SaveAsync(node, AlarmSteps.Rule("contract.forced.open", new RuleScope(Devices: [door]),
            new RuleTrigger.OnEvent(["doorPosition.forced"], null, new EndMode.Immediate())) with
        {
            Actions = [new AlarmActionSpec(AlarmActionOn.Raised, AlarmActionKind.Command, AlarmSteps.Json("""{"target":"source","command":"openable.open"}"""))],
        });

        await sim.InjectEventAsync(Simulators.Door, "doorPosition.forced");
        var alarm = await AlarmSteps.UntilAsync(node, a => a.RuleId == rule.Id, "the forced door raised the alarm");

        // CMD holds a command to the source door, issued by the alarm action under the identity, correlated with the alarm.
        var commands = node.Get<ICommandService>();
        var command = await Eventually.UntilAsync(() => commands.List(new CommandListQuery(Device: door), new Kernel.Paging.PageRequest(50)).Value.Items is [var first, ..] ? first : null,
            TestTimeouts.Container, "the action's command", ct: Ct);
        command.Path.Value.ShouldBe("openable.open");
        var issuer = command.Issuer.ShouldBeOfType<CommandIssuer.AlarmAction>();
        issuer.AlarmId.ShouldBe(alarm.Id);
        issuer.RuleId.ShouldBe(rule.Id);
        issuer.IdentityId.ShouldBe(identity);
        command.Correlation.Alarm.ShouldBe(alarm.Id);

        // It runs like any other command (verified on the simulator door), every record correlated with the alarm and the command.
        (await Commands.CommandSteps.UntilAsync(node, command.Id, Commands.CommandSteps.IsFinal, "the action's command finished")).State.ShouldBe(CommandState.Verified);
        var records = (await node.ReadLogAsync(Ct)).Where(r => r.Envelope.Corr.Command == command.Id).ToList();
        records.Select(r => r.Envelope.Kind).ShouldContain(CommandRecordKinds.Requested);
        records.ShouldAllBe(r => r.Envelope.Corr.Alarm == alarm.Id);
    }

    /// <summary>A server on an unknown connection (observations are ingested in its name) with one device per type.</summary>
    private static async Task<(ConnectionId Connection, List<DeviceId> Devices)> DevicesAsync(ContractNode node, params (string Type, IReadOnlyDictionary<string, WpValue>? Attributes)[] types)
    {
        var connection = ConnectionId.New();
        var root = node.Get<IRegistryReader>().Root();
        var server = Builders.Server(root, connection);
        var devices = types.Select((t, i) => Builders.Device(server.Id, root, t.Type, nativeId: $"dev-{i}", attributes: t.Attributes)).ToList();
        await node.ApplyAsync([new RegistryChange.UpsertServer(server), .. devices.Select(d => new RegistryChange.UpsertDevice(d))]);
        return (connection, [.. devices.Select(d => d.Id)]);
    }
}
