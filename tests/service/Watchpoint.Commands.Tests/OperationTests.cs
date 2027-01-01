using Shouldly;
using Watchpoint.Commands.Contracts;
using Watchpoint.Commands.Internal;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.Commands.Tests;

/// <summary>What people ask for on a node that does not run the partition of the device (spec CMD §6.2, PIP §8.3).</summary>
[Trait("layer", "U")]
[Trait("spec", "CMD")]
public sealed class OperationTests : IAsyncDisposable
{
    /// <summary>The person is signed in on A; B runs the partitions.</summary>
    private readonly CommandsHarness _a = new();
    private readonly CommandsHarness _b = new();
    private bool _follows = true;

    public OperationTests()
    {
        _a.Operations.Owner = _ => _b;
        _b.Partitions.Appended += records =>
        {
            if (_follows)
            {
                _a.Follow(records);
            }
        };
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        await _a.DisposeAsync();
        await _b.DisposeAsync();
    }

    [Fact]
    public async Task CMD_U_104_Requests_cancels_and_decisions_are_done_by_the_owner_and_shown_here_with_the_answer()
    {
        var accepted = await _a.AcceptAsync(_a.Request());
        accepted.State.ShouldBe(CommandState.Queued);
        _a.Command(accepted.Id).State.ShouldBe(CommandState.Queued);
        (await _a.Service.CancelAsync(accepted.Id, _a.User(), Ct)).ShouldBeSuccess();
        _a.Command(accepted.Id).State.ShouldBe(CommandState.Cancelled);
        (await _a.Service.CancelAsync(accepted.Id, _a.User(), Ct)).ShouldFailWith("commands.cancel.too_late").Args["state"].ShouldBe("Cancelled");

        _a.Authorizer.Allowed[_a.Operator] = new CommandConstraints(ApprovalRequired: true);
        var first = await _a.AcceptAsync(_a.Request());
        var second = await _a.AcceptAsync(_a.Request());
        first.State.ShouldBe(CommandState.AwaitingApproval);
        (await _a.Service.ApproveAsync(first.Id, _a.Operator, _a.Session, Ct)).ShouldFailWith("commands.approval.self_forbidden");
        (await _a.Service.ApproveAsync(first.Id, _a.Supervisor, _a.Session, Ct)).ShouldBeSuccess();
        (_a.Command(first.Id).State, _a.Command(first.Id).Approval!.ApprovedBy).ShouldBe((CommandState.Queued, _a.Supervisor));
        (await _a.Service.RejectAsync(second.Id, _a.Supervisor, "door under repair", Ct)).ShouldBeSuccess();
        _a.Command(second.Id).Failure!.Args!["reason"].ShouldBe("door under repair");

        // A refused request is recorded by the owner too, with who made it.
        var refused = (await _a.Service.RequestAsync(_a.Request(CommandsHarness.UnlockFor, """{"duration":0}"""), Ct)).ShouldFailWith("model.document.invalid");
        var record = _b.RecordsOf(CommandId.From((Guid)refused.Args["commandId"]!)).ShouldHaveSingleItem();
        _b.Codec.Body<CommandRejectedBody>(record).Issuer!.Identity.ShouldBe(_a.Operator);

        _a.Log.ShouldBeEmpty("only the owner writes");
    }

    [Fact]
    public async Task CMD_U_105_The_rights_are_those_of_the_node_of_the_person()
    {
        // The owner has not heard of these people.
        _b.Authorizer.Allowed.Clear();
        _b.Authorizer.Approvers.Clear();
        _a.Authorizer.Allowed[_a.Operator] = new CommandConstraints(ApprovalRequired: true);
        var first = await _a.AcceptAsync(_a.Request());
        var second = await _a.AcceptAsync(_a.Request());
        var stranger = TestIds.User(9);

        (await _a.Service.ApproveAsync(first.Id, stranger, _a.Session, Ct)).ShouldFailWith("common.forbidden");
        (await _a.Service.ApproveAsync(first.Id, _a.Supervisor, _a.Session, Ct)).ShouldBeSuccess();

        // The requester lost the right: the command ends, and that is in the audit once.
        _a.Authorizer.Allowed.Remove(_a.Operator);
        (await _a.Service.ApproveAsync(second.Id, _a.Supervisor, _a.Session, Ct)).ShouldFailWith("commands.requester_right_lost");
        _a.Command(second.Id).State.ShouldBe(CommandState.Rejected);
        (await _a.Service.ApproveAsync(second.Id, _a.Supervisor, _a.Session, Ct)).ShouldFailWith("commands.approval.not_pending");
        await Eventually.UntilAsync(() => _b.Audit.Records.Count == 4, ct: Ct);
        _b.Audit.Records.Select(r => r.Action.Value).ShouldBe(["commands.requested", "commands.requested", "commands.approved", "commands.rejected"]);
        _a.Audit.Records.ShouldBeEmpty();
    }

    [Fact]
    public async Task CMD_U_106_What_was_not_confirmed_and_is_asked_again_is_done_once()
    {
        _follows = false;
        _a.Operations.LosesAnswer = _ => true;
        (await _a.Service.RequestAsync(_a.Request(key: "k"), Ct)).ShouldFailWith(PipelineErrors.OperationNotConfirmedCode);
        _a.Operations.LosesAnswer = _ => false;

        // This node has not read it yet: the owner knows the key.
        var again = await _a.AcceptAsync(_a.Request(key: "k"));
        _b.Log.Select(r => r.Envelope.Kind).ShouldBe([CommandRecordKinds.Requested, CommandRecordKinds.Queued]);
        _b.RecordsOf(again.Id).Count.ShouldBe(2);
        (await _a.Service.RequestAsync(_a.Request(CommandsHarness.TamperTest, key: "k"), Ct)).ShouldFailWith("commands.key_reused");

        _a.Follow(_b.Log);
        _follows = true;
        var operation = Guid.NewGuid();
        _a.Operations.LosesAnswer = _ => true;
        (await _a.Service.CancelAsync(again.Id, _a.User(), Ct, operation)).ShouldFailWith(PipelineErrors.OperationNotConfirmedCode);
        _a.Operations.LosesAnswer = _ => false;
        (await _a.Service.CancelAsync(again.Id, _a.User(), Ct, operation)).ShouldBeSuccess();
        _b.RecordsOf(again.Id).Count(r => r.Envelope.Kind == CommandRecordKinds.Cancelled).ShouldBe(1);
        (await _a.Service.CancelAsync(again.Id, _a.User(), Ct, Guid.NewGuid())).ShouldFailWith("commands.cancel.too_late");
    }

    [Fact]
    public async Task CMD_U_107_The_answer_waits_until_this_node_shows_it_but_not_longer_than_two_seconds()
    {
        _follows = false;
        var call = _a.Service.RequestAsync(_a.Request(), Ct);
        await Eventually.UntilAsync(() => _b.Log.Count == 2, ct: Ct);
        call.IsCompleted.ShouldBeFalse();
        _a.Follow(_b.Log);
        var first = (await call).ShouldBeSuccess();

        var cancel = _a.Service.CancelAsync(first.Id, _a.User(), Ct);
        await Eventually.UntilAsync(() => _b.Log.Count == 3, ct: Ct);
        _a.Time.Advance(CommandService.ShownWithin - TimeSpan.FromMilliseconds(1));
        cancel.IsCompleted.ShouldBeFalse();
        await Eventually.UntilAsync(() =>
        {
            _a.Time.Advance(TimeSpan.FromMilliseconds(1));
            return cancel.IsCompleted;
        }, ct: Ct);
        (await cancel).ShouldBeSuccess();
    }

    [Fact]
    public async Task CMD_U_108_The_same_key_on_two_nodes_at_once_gives_one_command()
    {
        _follows = false;
        var gate = new TaskCompletionSource();
        _b.Partitions.BetweenWorkAndAppend = () => gate.Task;
        var here = _a.Service.RequestAsync(_a.Request(key: "k"), Ct);
        var there = _b.Service.RequestAsync(_b.Request(key: "k"), Ct);
        gate.SetResult();
        await Eventually.UntilAsync(() =>
        {
            _a.Time.Advance(TimeSpan.FromSeconds(1));
            return here.IsCompleted;
        }, ct: Ct);

        (await here).ShouldBeSuccess().Id.ShouldBe((await there).ShouldBeSuccess().Id);
        _b.Log.Count(r => r.Envelope.Kind == CommandRecordKinds.Requested).ShouldBe(1);
    }

    [Fact]
    public async Task CMD_U_109_The_children_of_a_group_whose_partition_has_no_owner_follow_when_it_has_one()
    {
        DeviceId[] doors = [.. Enumerable.Range(1, 40).Select(i => TestIds.Device(i))];
        foreach (var door in doors)
        {
            _a.AddDoor(door);
        }

        var partitions = doors.GroupBy(Partitioning.Of).ToList();
        var dead = partitions[0].Key;
        _a.Operations.Unowned = p => p == dead;

        // The owner of another one does it and is gone before it answers.
        var silent = partitions[1].Key;
        _a.Operations.LosesAnswer = p => p == silent;

        var group = await _a.AcceptAsync(_a.Request(reason: "r") with { Target = new CommandTargetSpec.Devices(doors) });
        (group.State, group.TargetCount).ShouldBe((CommandState.Queued, 40));
        _a.Operations.Asked.Where(o => o.Partition != dead).Select(o => o.Id).Distinct().Count().ShouldBe(partitions.Count - 1, "one operation per partition");
        _b.Log.Count(r => r.Envelope.Kind == CommandRecordKinds.Requested).ShouldBe(40 - partitions[0].Count());
        _a.Service.GetGroup(group.Id).ShouldBeSuccess().Children.Count(c => c.CommandId is null).ShouldBe(partitions[0].Count());

        _a.Operations.Unowned = _ => false;
        _a.Operations.LosesAnswer = _ => false;
        await Eventually.UntilAsync(() =>
        {
            _a.Time.Advance(TimeSpan.FromSeconds(1));
            return _a.Service.GetGroup(group.Id).ShouldBeSuccess().Children.All(c => c.CommandId is not null)
                && _a.Operations.Asked.Count(o => o.Partition == silent) > 1;
        }, ct: Ct);
        _b.Log.Where(r => r.Envelope.Kind == CommandRecordKinds.Requested).Select(r => r.Envelope.Dev!.Value).ShouldBe(doors, ignoreOrder: true);
        _a.Operations.Asked.Where(o => o.Partition == dead).Select(o => o.Id).Distinct().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task CMD_U_110_The_children_of_a_partition_go_in_requests_of_bounded_size()
    {
        DeviceId[] doors = [.. Enumerable.Range(1, 20_000).Select(i => TestIds.Device(i)).Where(d => Partitioning.Of(d) == 0).Take(230)];
        doors.Length.ShouldBe(230);
        foreach (var door in doors)
        {
            _a.AddDoor(door);
        }

        await _a.AcceptAsync(_a.Request(reason: "r") with { Target = new CommandTargetSpec.Devices(doors) });
        _a.Operations.Asked.Count.ShouldBe(3);

        var large = "{\"duration\":5" + new string(' ', 20_000) + "}";
        await _a.AcceptAsync(_a.Request(CommandsHarness.UnlockFor, large, reason: "r") with { Target = new CommandTargetSpec.Devices(doors) });
        _a.Operations.Asked.Count.ShouldBe(3 + 10);
        _a.Operations.Asked.ShouldAllBe(o => o.Bytes <= 512 * 1024);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CMD_U_164_The_key_of_a_request_the_log_refused_does_not_say_accepted_and_the_next_press_is_done_once(bool elsewhere)
    {
        var node = elsewhere ? _a : _b;
        _b.Partitions.LogRefuses = _ => true;
        node.Operations.LosesAnswer = _ => true;
        (await node.Service.RequestAsync(node.Request(key: "k"), Ct)).ShouldFailWith(PipelineErrors.OperationNotConfirmedCode);
        _b.Log.ShouldBeEmpty();

        // Still refused: nobody is told that there is a command.
        (await node.Service.RequestAsync(node.Request(key: "k"), Ct)).ShouldFailWith(PipelineErrors.OperationNotConfirmedCode);

        _b.Partitions.LogRefuses = null;
        node.Operations.LosesAnswer = _ => false;
        var accepted = await node.AcceptAsync(node.Request(key: "k"));
        (await node.AcceptAsync(node.Request(key: "k"))).Id.ShouldBe(accepted.Id);
        _b.Log.Select(r => (r.Envelope.Kind, r.Envelope.Corr.Command)).ShouldBe([(CommandRecordKinds.Requested, accepted.Id), (CommandRecordKinds.Queued, accepted.Id)]);
        node.Command(accepted.Id).State.ShouldBe(CommandState.Queued);
    }
}
