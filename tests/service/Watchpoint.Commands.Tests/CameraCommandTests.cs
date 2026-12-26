using Shouldly;
using Watchpoint.Commands.Contracts;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Testing;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.Commands.Tests;

/// <summary>Commands that move a camera pass its lock (spec VID §7).</summary>
[Trait("layer", "U")]
[Trait("spec", "CMD")]
public sealed class CameraCommandTests
{
    private static readonly CommandPath _home = CommandPath.FromTrusted("ptz.home");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CMD_U_127_A_command_moves_a_camera_with_the_priority_of_who_sent_it()
    {
        await using var h = new CommandsHarness(dispatch: true);
        h.Channel.Handler = _ => ConnectorCommandResult.Succeeded();
        h.Authorizer.PtzPriorities[h.Operator] = 7;
        var camera = AddCamera(h, 1);
        var run = TestIds.Of<AutomationRunId>(1);
        CommandIssuer[] issuers =
        [
            h.User(),
            new CommandIssuer.Automation(TestIds.Of<AutomationId>(1), run, h.Operator),
            new CommandIssuer.Automation(TestIds.Of<AutomationId>(2), run, h.Operator, LifeSafety: true),
            new CommandIssuer.AlarmAction(TestIds.Of<AlarmId>(1), TestIds.Of<AlarmRuleId>(1), h.Operator),
            new CommandIssuer.Script(TestIds.Of<ScriptId>(1), h.Operator),
        ];
        foreach (var issuer in issuers)
        {
            await SucceedsAsync(h, h.Request(_home, issuer: issuer, target: camera));
        }

        var movers = h.Channel.Movers.ToList();
        movers.Select(m => m.Priority).ShouldBe([7, 8, 10, 8, 8]);
        movers.Select(m => m.Id).ShouldBe([h.Operator.Value, TestIds.Of<AutomationId>(1).Value, TestIds.Of<AutomationId>(2).Value, TestIds.Of<AlarmRuleId>(1).Value, TestIds.Of<ScriptId>(1).Value]);
        movers.ShouldAllBe(m => m.Name == "Olga Operator");

        await SucceedsAsync(h, h.Request(CommandsHarness.Open));
        h.Channel.Movers.Count.ShouldBe(5, "a door has no such lock");
    }

    [Fact]
    public async Task CMD_U_128_A_camera_somebody_else_has_refuses_the_command_and_no_batch_goes_past_the_lock()
    {
        await using var h = new CommandsHarness(o => o.BatchSize = 3, dispatch: true);
        h.Channel.Batches = true;
        h.Channel.CameraRefusal = Error.Conflict(PtzErrors.Locked, ("by", "Alice"), ("until", "2026-01-01T00:00:30Z"));
        var cameras = Enumerable.Range(1, 3).Select(n => AddCamera(h, n)).ToList();

        var group = await h.AcceptAsync(h.Request(_home) with { Target = new CommandTargetSpec.Devices(cameras) });

        await Eventually.UntilAsync(() => h.Service.GetGroup(group.Id).Value.Counters.Failed == 3, ct: Ct);
        h.Channel.Movers.Count.ShouldBe(3);
        h.Channel.BatchCalls.ShouldBeEmpty();
        var failure = h.Command(h.Service.GetGroup(group.Id).Value.Children[0].CommandId!.Value).Failure!;
        (failure.Category, failure.MessageKey).ShouldBe((FailureCategory.Conflict, "errors.video.ptz.locked"));
        failure.Args["by"].ShouldBe("Alice");
    }

    /// <summary>A type of its own: the doors have no such command.</summary>
    private static DeviceId AddCamera(CommandsHarness h, int number)
    {
        var door = CommandsHarness.DoorType;
        var type = door with
        {
            Ref = new TypeRef(TypeId.FromTrusted("video.camera"), new SemVersion(1, 0, 0)),
            Commands = new Dictionary<CommandPath, CommandDefinition> { [_home] = door.Commands[CommandsHarness.Open] with { Path = _home, ExpectedEffect = null } },
            Capabilities = new Dictionary<CapabilityId, CapabilityUseDefinition> { [_home.Capability] = new(_home.Capability, new SemVersion(1, 0, 0), true) },
        };
        h.Types.Types[type.Ref] = type;
        var id = h.AddDoor(TestIds.Device(300 + number));
        h.Registry.Devices[id] = h.Registry.Devices[id] with { Type = type.Ref };
        return id;
    }

    private static async Task SucceedsAsync(CommandsHarness h, CommandRequest request)
    {
        var id = (await h.AcceptAsync(request)).Id;
        await Eventually.UntilAsync(() => h.Log.Any(r => r.Envelope.Corr.Command == id && r.Envelope.Kind == CommandRecordKinds.Succeeded), ct: Ct);
    }
}
