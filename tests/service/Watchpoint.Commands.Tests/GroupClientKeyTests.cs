using System.Text.Json;
using Shouldly;
using Watchpoint.Commands.Contracts;
using Watchpoint.Commands.Internal;
using Watchpoint.Commands.Internal.Groups;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Xunit;

namespace Watchpoint.Commands.Tests;

/// <summary>The client key of group requests over restarts and nodes (spec CMD §10; #450 point 3).</summary>
[Trait("layer", "U")]
[Trait("spec", "CMD")]
public sealed class GroupClientKeyTests : IAsyncDisposable
{
    private readonly FakeSys _sys = new();
    private readonly CommandsHarness _a;
    private readonly CommandsHarness _b;
    private readonly DeviceId[] _doors = [TestIds.Device(1), TestIds.Device(2), TestIds.Device(3)];

    public GroupClientKeyTests()
    {
        // The second harness is the node after its restart, or another node after a failover: only the log is shared.
        _a = Node();
        _b = Node();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        await _a.DisposeAsync();
        await _b.DisposeAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CMD_U_072_A_group_request_sent_again_after_a_restart_or_failover_gives_the_same_group(bool selector)
    {
        CommandTargetSpec target = selector ? new CommandTargetSpec.Selector(new DeviceQuery()) : new CommandTargetSpec.Devices(_doors);
        var first = await _a.AcceptAsync(Group(target));
        _a.Log.Count(r => r.Envelope.Kind == CommandRecordKinds.Requested).ShouldBe(3);
        _b.AddDoor(TestIds.Device(4)); // the selector would select one more now

        var again = await _b.AcceptAsync(Group(target));

        again.Id.ShouldBe(first.Id);
        again.IsGroup.ShouldBeTrue();
        again.TargetCount.ShouldBe(3);
        _b.Log.ShouldBeEmpty();
        _sys.Records.Count.ShouldBe(1);

        // After 24 h, for another user, or without a key it is a new request.
        (await _b.AcceptAsync(Group(target) with { Issuer = _b.User(_b.Supervisor) })).Id.ShouldNotBe(first.Id);
        (await _b.AcceptAsync(Group(target) with { ClientCommandId = null })).Id.ShouldNotBe(first.Id);
        _b.Time.Advance(TimeSpan.FromHours(24));
        (await _b.AcceptAsync(Group(target))).Id.ShouldNotBe(first.Id);
    }

    [Fact]
    public async Task CMD_U_073_A_key_with_another_content_is_refused()
    {
        var target = new CommandTargetSpec.Devices(_doors);
        await _a.AcceptAsync(Group(target));
        await _b.AcceptAsync(_b.Request(key: "single"));
        var written = _b.Log.Count;
        CommandRequest[] others =
        [
            Group(new CommandTargetSpec.Devices(_doors[..2])),
            Group(new CommandTargetSpec.Selector(new DeviceQuery())),
            Group(target) with { Path = CommandsHarness.TamperTest },
            Group(target) with { Arguments = CommandsHarness.Json("""{"a":1}""") },
            Group(target) with { Reason = "other" },
            Group(target) with { Priority = CommandPriority.High },
            Group(target) with { NotBefore = TestTime.Start.AddHours(1) },
            Group(target) with { Timeout = TimeSpan.FromSeconds(7) },
            Group(target) with { ClientCommandId = "single" },
        ];

        foreach (var node in new[] { _a, _b })
        {
            foreach (var other in others.Take(node == _b ? others.Length : others.Length - 1))
            {
                (await node.Service.RequestAsync(other, Ct)).ShouldFailWith("commands.group.key_reused");
            }
        }

        _b.Log.Count.ShouldBe(written);
        _sys.Records.Count.ShouldBe(1);

        // The order of the devices and a new step-up proof are no other content.
        (await _b.AcceptAsync(Group(new CommandTargetSpec.Devices([.. _doors.Reverse()])) with { StepUpToken = "new" })).TargetCount.ShouldBe(3);
        GroupClientKeys.ContentOf(Group(new CommandTargetSpec.Selector(new DeviceQuery(Text: "a"))))
            .ShouldNotBe(GroupClientKeys.ContentOf(Group(new CommandTargetSpec.Selector(new DeviceQuery(Text: "b")))));
    }

    [Fact]
    public async Task CMD_U_074_The_same_request_twice_at_the_same_moment_creates_one_group()
    {
        var target = new CommandTargetSpec.Devices(_doors);

        // On one node.
        var same = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => _a.AcceptAsync(Group(target)), Ct)));
        same.Select(s => s.Id).Distinct().Count().ShouldBe(1);
        _a.Log.Count(r => r.Envelope.Kind == CommandRecordKinds.Requested).ShouldBe(3);

        // On two nodes: the other one's record gets into the log just before this one's.
        CommandId? winner = null;
        _sys.Appending = record =>
        {
            _sys.Appending = null;
            var body = Body(record);
            winner = CommandId.New();
            _sys.Store(record with { Id = Guid.CreateVersion7(), Body = CommandsHarness.Records.SerializeBody(record.Kind, body with { GroupId = winner.Value }) });
        };
        var late = await _b.AcceptAsync(Group(target) with { ClientCommandId = "race" });
        late.Id.ShouldBe(winner!.Value);
        _b.Log.ShouldBeEmpty();
    }

    [Fact]
    public async Task CMD_U_075_A_group_request_with_a_key_needs_the_log()
    {
        var request = Group(new CommandTargetSpec.Devices(_doors));
        _sys.Unavailable = true;
        (await _b.Service.RequestAsync(request, Ct)).ShouldFailWith("pipeline.log.unavailable");
        _sys.Records.ShouldBeEmpty();

        // The log goes away right after the group was recorded: nothing was requested, the repeat goes on with the same group.
        _sys.Unavailable = false;
        _sys.Appending = _ => _sys.Unavailable = true;
        (await _b.Service.RequestAsync(request, Ct)).ShouldFailWith("pipeline.log.unavailable");
        _b.Log.ShouldBeEmpty();
        _sys.Appending = null;
        _sys.Unavailable = false;
        var accepted = await _b.AcceptAsync(request);
        accepted.Id.ShouldBe(Body(_sys.Records.Single()).GroupId);
        _b.Log.Count(r => r.Envelope.Kind == CommandRecordKinds.Requested).ShouldBe(3);
        (await _b.AcceptAsync(request)).ShouldBe(accepted);
        _b.Log.Count(r => r.Envelope.Kind == CommandRecordKinds.Requested).ShouldBe(3);
    }

    [Fact]
    public async Task CMD_U_076_A_repeat_on_another_node_checks_the_rights_and_the_step_up_again()
    {
        _a.StepUp.Valid.Add(("proof-1", _a.Session));
        _b.StepUp.Valid.Add(("proof-2", _b.Session));
        var request = Group(new CommandTargetSpec.Devices(_doors)) with { Path = CommandsHarness.Reset, StepUpToken = "proof-1" };
        var first = await _a.AcceptAsync(request);
        _sys.Records.Single().Body.GetRawText().ShouldNotContain("proof-1");
        (await _a.AcceptAsync(request)).ShouldBe(first, "this node took it: the same answer, as for a single command");

        (await _b.Service.RequestAsync(request with { StepUpToken = null }, Ct)).ShouldFailWith("identity.stepup.required");
        (await _b.Service.RequestAsync(request, Ct)).ShouldFailWith("identity.stepup.required");
        (await _b.AcceptAsync(request with { StepUpToken = "proof-2" })).Id.ShouldBe(first.Id);

        _b.Authorizer.Denial = CommandErrors.OutsideSchedule();
        _b.StepUp.Valid.Add(("proof-3", _b.Session));
        (await _b.Service.RequestAsync(request with { StepUpToken = "proof-3" }, Ct)).ShouldFailWith("commands.outside_schedule");
        _b.Log.ShouldBeEmpty();
        _sys.Records.Count.ShouldBe(1);
    }

    private static CommandGroupRequestedBody Body(LogEnvelope record) =>
        JsonSerializer.Deserialize<CommandGroupRequestedBody>(record.Body, CommandRecordCodec.Json)!;

    private CommandsHarness Node()
    {
        var node = new CommandsHarness(sys: _sys);
        node.AddDoor(_doors[1]);
        node.AddDoor(_doors[2]);
        return node;
    }

    private CommandRequest Group(CommandTargetSpec target) => _a.Request(reason: "r", key: "key-1") with { Target = target };
}
