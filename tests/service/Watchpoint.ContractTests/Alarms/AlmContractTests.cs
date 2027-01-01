using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using NodaTime;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Actions;
using Watchpoint.Alarms.Internal.Rules;
using Watchpoint.Commands.Contracts;
using Watchpoint.ContractTests.Integrations;
using Watchpoint.Files.Contracts;
using Watchpoint.Hosting;
using Watchpoint.Integration.Simulator.Engine;
using Watchpoint.IntegrationTests.Pipeline;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Pipeline.Internal;
using Watchpoint.Scheduling;
using Watchpoint.State.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Watchpoint.Testing.Http;
using Xunit;
using static Watchpoint.ContractTests.Ingest;

namespace Watchpoint.ContractTests.Alarms;

/// <summary>ALM ↔ PIP, STA, SCH and CMD (integration matrix §3).</summary>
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
        var (connection, devices) = await AlarmSteps.DevicesAsync(node, ("generic.binary-input", null));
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
    public async Task X_ALM_PIP_C_002_On_one_server_an_action_says_done_only_when_its_record_is_kept()
    {
        StallingRelay? relay = null;
        await using var node = await ContractNode.StartAsync(postgres, nameof(X_ALM_PIP_C_002_On_one_server_an_action_says_done_only_when_its_record_is_kept), Ct, new ContractNodeOptions
        {
            After = services => services
                .AddSingleton(_ => relay!)
                .Decorate<NatsEndpoint>((server, sp) =>
                {
                    relay = new StallingRelay(server.Url);
                    return new NatsEndpoint(sp.GetRequiredService<StallingRelay>().Url, null); // made before its clients, so the node ends it after them
                })
                .Decorate<PipelineOptions>((options, _) =>
                {
                    options.MaxMessageSize = 64 * 1024;
                    return options;
                }),
        });
        using var admin = await node.AdminAsync(Ct);
        var (connection, devices) = await AlarmSteps.DevicesAsync(node, ("generic.binary-input", null));
        await AlarmSteps.SaveAsync(node, AlarmSteps.Rule("contract.input.kept", new RuleScope(Devices: [devices[0]]), new RuleTrigger.OnState("device.binaryValue.value")));
        await IngestAsync(node, [Observe(devices[0], connection, _binary, WpValue.Bool(true))]);
        var alarm = await AlarmSteps.UntilAsync(node, a => a.Source.Device == devices[0], "the alarm");
        Alarm Shown() => AlarmSteps.Active(node).Single(a => a.Id == alarm.Id);

        // The log refuses the record for good: a transition carries the whole alarm, and this comment makes it too large.
        var limit = node.Get<PipelineOptions>();
        limit.MaxMessageSize = 4 * 1024;
        (await PressAsync(admin, $"{alarm.Id.Value}/comment", new { text = new string('\u20ac', 2000) }, Guid.NewGuid())).ShouldBe(PipelineErrors.OperationNotConfirmedCode);
        Shown().ShouldBe(alarm, "the log does not have it, so it is not shown");
        limit.MaxMessageSize = 64 * 1024;

        // The log does not answer: nobody is told that it is done, and the same press again does not do it twice.
        var log = node.Get<StallingRelay>();
        log.Stall();
        var press = Guid.NewGuid();
        (await PressAsync(admin, $"{alarm.Id.Value}/acknowledge", new { }, press)).ShouldBe(PipelineErrors.OperationNotConfirmedCode);
        log.Resume();
        await Eventually.UntilAsync(async () => await PressAsync(admin, $"{alarm.Id.Value}/acknowledge", new { }, press) is null, TestTimeouts.Container, "the same press is done", ct: Ct);
        Shown().State.ShouldBe(AlarmState.Acknowledged);
        (await node.ReadLogAsync(Ct)).Where(r => r.Envelope.Corr.Alarm == alarm.Id).Select(r => r.Envelope.Kind).ShouldBe(["alarm.raised", "alarm.acknowledged"]);

        // An alarm that comes up does not wait for the log: it is shown, and its record follows.
        log.Stall();
        var failed = await node.Get<IAutomationAlarms>().RaiseAsync(
            new AutomationAlarm(AlarmId.New(), AutomationId.New(), AutomationRunId.New(), "Night check", 200, devices[0], Error: "aut.step.timed_out"), Ct);
        AlarmSteps.Active(node).ShouldContain(a => a.Id == failed.Value);
        log.Resume();
        await Eventually.UntilAsync(async () => (await node.ReadLogAsync(Ct)).Any(r => r.Envelope.Corr.Alarm == failed.Value), TestTimeouts.Container, "the record follows", ct: Ct);
    }

    /// <summary>One press on an alarm; returns the code of the refusal.</summary>
    private static async Task<string?> PressAsync(HttpClient user, string path, object body, Guid press)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("api/v1/alarms/" + path, UriKind.Relative)) { Content = JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", press.ToString());
        using var response = await user.SendAsync(request, Ct);
        return response.IsSuccessStatusCode ? null : JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!["code"]!.GetValue<string>();
    }

    [Fact]
    public async Task X_ALM_STA_C_001_State_rule_templates_are_evaluated_on_real_STA_values()
    {
        await using var node = await ContractNode.StartAsync(postgres, nameof(X_ALM_STA_C_001_State_rule_templates_are_evaluated_on_real_STA_values), Ct,
            new ContractNodeOptions { Seed = false });

        // One device of each type a state template is for: MOD's defaultAlarmRules install the templates as site rules (ALM §4.4).
        var (connection, devices) = await AlarmSteps.DevicesAsync(node,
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
    public async Task X_ALM_SCH_C_001_Rule_with_ActiveCalendar_switches_at_calendar_edges_with_real_SCH()
    {
        await using var node = await ContractNode.StartAsync(postgres, nameof(X_ALM_SCH_C_001_Rule_with_ActiveCalendar_switches_at_calendar_edges_with_real_SCH), Ct,
            new ContractNodeOptions { Seed = false });
        var (connection, devices) = await AlarmSteps.DevicesAsync(node, ("generic.binary-input", null));
        var input = devices[0];

        // A calendar open for a few seconds from now, in the real SCH service the host composes (ALM's ICalendarProbe is over it).
        var (open, close) = await WindowAsync(TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(8));
        var calendars = node.Get<ICalendarService>().ShouldBeOfType<CalendarService>();
        IReadOnlyList<TimeRange> range = [new TimeRange(LocalTime.FromTicksSinceMidnight(open.TimeOfDay.Ticks), LocalTime.FromTicksSinceMidnight(close.TimeOfDay.Ticks))];
        var weekly = Enum.GetValues<IsoDayOfWeek>().Where(d => d != IsoDayOfWeek.None).ToDictionary(d => d, _ => range);
        calendars.Upsert(new Calendar(CalendarId.New(), "contract-window", LocalizedName.Of("Contract window"), "Etc/UTC", weekly, [], [], null, null, 1))
            .IsSuccess.ShouldBeTrue();
        node.Get<ICalendarProbe>().Exists("contract-window").ShouldBeTrue("the host's ICalendarProbe is backed by SCH");

        var gated = AlarmSteps.Rule("contract.input.window", new RuleScope(Types: [TypeId.FromTrusted("generic.binary-input")]),
            new RuleTrigger.OnState("device.binaryValue.value"));
        var rule = await AlarmSteps.SaveAsync(node, gated with { ActiveCalendar = "contract-window" });

        // The condition holds before the calendar opens: nothing is raised until the opening edge.
        await IngestAsync(node, [Observe(input, connection, _binary, WpValue.Bool(true))]);
        TimeProvider.System.GetUtcNow().ShouldBeLessThan(open, "the input was ingested before the window opened");
        AlarmSteps.Active(node).ShouldNotContain(a => a.RuleId == rule.Id, "the calendar is closed");

        // ALM re-evaluates gated rules on ticks (ALM §10): raised at the opening edge, resolved at the closing edge.
        var raised = await AlarmSteps.UntilAsync(node, a => a.RuleId == rule.Id, "raised when the calendar opens");
        raised.RaisedAt.ShouldBeGreaterThanOrEqualTo(open);
        raised.RaisedAt.ShouldBeLessThan(close);
        var resolved = await AlarmSteps.UntilAsync(node, a => a.RuleId == rule.Id && a.State == AlarmState.ActiveResolved, "resolved when the calendar closes");
        resolved.Id.ShouldBe(raised.Id);
        resolved.ResolvedAt.ShouldNotBeNull().ShouldBeGreaterThanOrEqualTo(close);
        resolved.ResolvedAt.Value.ShouldBeLessThan(close + TimeSpan.FromSeconds(5));
    }

    /// <summary>
    /// A window [open, close) starting <paramref name="lead"/> from now, in UTC whole seconds, within one day (it waits past
    /// midnight rather than split the window over two days).
    /// </summary>
    private static async Task<(DateTimeOffset Open, DateTimeOffset Close)> WindowAsync(TimeSpan lead, TimeSpan length)
    {
        while (true)
        {
            var now = TimeProvider.System.GetUtcNow();
            var open = new DateTimeOffset(now.Ticks - (now.Ticks % TimeSpan.TicksPerSecond), TimeSpan.Zero) + lead;
            var close = open + length;
            if (close.Date == open.Date)
            {
                return (open, close);
            }

            await Task.Delay(lead + length, TimeProvider.System, Ct);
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
            using var granted = await admin.PutVersionedAsync($"api/v1/users/{identity.Value}/grants", 0,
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

    private static readonly string[] _seesCameras = ["operate.devices.view", "video.live", "video.playback"];

    [Fact]
    public async Task X_ALM_VID_C_001_Alarm_actions_take_a_picture_that_belongs_to_the_alarm_and_set_a_bookmark()
    {
        await using var sim = await Simulators.Wpsim.StartAsync(new SimulatorSettings(Doors: 3, Areas: 0, Inputs: 0, Outputs: 0, Analogs: 0, Cameras: 1,
            Scenario: """{ "loop": false, "steps": [] }"""));
        await using var node = await ContractNode.StartAsync(postgres, nameof(X_ALM_VID_C_001_Alarm_actions_take_a_picture_that_belongs_to_the_alarm_and_set_a_bookmark), Ct);
        var connection = await Simulators.ConnectRemoteAsync(node, sim);
        var (door, camera) = (Simulators.DoorId(node, connection), Simulators.DoorId(node, connection, "cam-0001"));
        using var admin = await node.AdminAsync(Ct);
        var identity = await node.Get<IAlarmActionIdentity>().GetAsync(Ct);
        using (var granted = await admin.PutVersionedAsync($"api/v1/users/{identity.Value}/grants", 0,
            new { grants = _seesCameras.Select(p => new { permission = p, scope = new { everything = true } }) }, Ct))
        {
            granted.IsSuccessStatusCode.ShouldBeTrue(await granted.Content.ReadAsStringAsync(Ct));
        }

        var rule = await AlarmSteps.SaveAsync(node, AlarmSteps.Rule("contract.forced.picture", new RuleScope(Devices: [door]),
            new RuleTrigger.OnEvent(["doorPosition.forced"], null, new EndMode.Immediate())) with
        {
            Actions =
            [
                new AlarmActionSpec(AlarmActionOn.Raised, AlarmActionKind.Snapshot, AlarmSteps.Json($$"""{"cameras":["{{camera.Value}}"]}""")),
                new AlarmActionSpec(AlarmActionOn.Raised, AlarmActionKind.Bookmark, AlarmSteps.Json($$"""{"cameras":["{{camera.Value}}"],"text":"Forced"}""")),
            ],
        });

        var from = DateTimeOffset.UtcNow.AddMinutes(-1);
        await sim.InjectEventAsync(Simulators.Door, "doorPosition.forced");
        var alarm = await AlarmSteps.UntilAsync(node, a => a.RuleId == rule.Id, "the forced door raised the alarm");

        var files = node.Get<IFileReferences>();
        await Eventually.UntilAsync(async () => (await files.FilesOfAsync("alarms", "alarm", alarm.Id.Value, Ct)).Count == 1, TestTimeouts.Container, "the picture of the alarm", ct: Ct);
        var picture = (await files.FilesOfAsync("alarms", "alarm", alarm.Id.Value, Ct)).Single();
        (picture.Category.Code, picture.CreatedBy, picture.ExpiresAt).ShouldBe(("video.snapshot", null, null));
        using var content = await admin.GetAsync(new Uri($"api/v1/files/{picture.Id.Value}/content", UriKind.Relative), Ct);
        content.IsSuccessStatusCode.ShouldBeTrue();
        content.Content.Headers.ContentType!.MediaType.ShouldBe(picture.ContentType);
        await Eventually.UntilAsync(async () => (await admin.GetStringAsync(new Uri(
            $"api/v1/video/cameras/{camera.Value}/timeline?from={from:yyyy-MM-ddTHH:mm:ssZ}&to={DateTimeOffset.UtcNow.AddMinutes(1):yyyy-MM-ddTHH:mm:ssZ}", UriKind.Relative), Ct)).Contains("Forced", StringComparison.Ordinal),
            TestTimeouts.Container, "the bookmark", ct: Ct);
    }
}
