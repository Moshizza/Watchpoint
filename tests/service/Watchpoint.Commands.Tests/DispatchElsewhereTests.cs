using Shouldly;
using Watchpoint.Commands.Contracts;
using Watchpoint.Commands.Internal;
using Watchpoint.Commands.Internal.Dispatch;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.Commands.Tests;

/// <summary>A connection on one node, the partitions of its devices on another (spec CMD §7.2, §8).</summary>
[Trait("layer", "U")]
[Trait("spec", "CMD")]
public sealed class DispatchElsewhereTests : IAsyncDisposable
{
    private readonly TestWorkOwnership _workOfA = new();
    private readonly TestWorkOwnership _workOfB = new();

    /// <summary>A runs the connection, B the partitions.</summary>
    private readonly CommandsHarness _a;
    private readonly CommandsHarness _b;
    private readonly DeviceId _other;

    public DispatchElsewhereTests()
    {
        _a = new CommandsHarness(dispatch: true, ownership: _workOfA);
        _b = new CommandsHarness(dispatch: true, ownership: _workOfB);
        _a.Partitions.Owns = _ => false;
        _a.Operations.Owner = _ => _b;
        _b.Partitions.Appended += _a.Follow;
        _other = Enumerable.Range(2, 100).Select(i => TestIds.Device(i)).First(d => Partitioning.Of(d) != Partitioning.Of(_a.Door));
        _a.AddDoor(_other);
        _b.AddDoor(_other);
        for (var p = 0; p < Partitioning.PartitionCount; p++)
        {
            _workOfB.Gain(p, 1);
        }

        _workOfA.Gain(_a.Connection, 7);
        _workOfB.HeldElsewhere(_a.Connection, 7);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        await _a.DisposeAsync();
        await _b.DisposeAsync();
    }

    [Fact]
    public async Task CMD_U_111_The_node_with_the_connection_sends_what_the_owner_has_written_down_and_the_owner_records_the_outcome()
    {
        var written = false;
        _a.Channel.Handler = call =>
        {
            written = Kinds(CommandId.From(call.CommandId)).Contains(CommandRecordKinds.Dispatched);
            return ConnectorCommandResult.Succeeded();
        };
        var id = await QueueAsync();
        await UntilAsync(id, CommandState.Succeeded);
        written.ShouldBeTrue();
        (_a.Channel.Calls.Count, _b.Channel.Calls.Count, _a.Log.Count).ShouldBe((1, 0, 0));
        _a.Channel.Fences.ShouldBe([7UL]);
        _b.Command(id).Fence.ShouldBe(7UL);

        // Rights are looked at where it is sent.
        _a.Authorizer.Allowed.Remove(_a.Operator);
        var refused = await QueueAsync();
        await UntilAsync(refused, CommandState.Rejected);
        _a.Channel.Calls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task CMD_U_112_Without_the_owners_answer_nothing_is_sent_and_a_late_answer_sends_it_once()
    {
        _a.Operations.LosesAnswer = _ => true;
        var id = await QueueAsync();
        await UntilAsync(id, CommandState.Dispatched);
        await Eventually.UntilAsync(() => _a.Logs.WithEventId(2442).Any(), ct: Ct);
        _a.Channel.Calls.ShouldBeEmpty();

        _a.Operations.LosesAnswer = _ => false;
        await AdvanceUntilAsync(() => _a.Channel.Calls.Count > 0);
        _a.Channel.Complete(id.Value, ConnectorCommandResult.Succeeded());
        await UntilAsync(id, CommandState.Succeeded);
        _a.Channel.Calls.Count.ShouldBe(1);
        Kinds(id).ShouldBe([CommandRecordKinds.Requested, CommandRecordKinds.Queued, CommandRecordKinds.Dispatched, CommandRecordKinds.Succeeded]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CMD_U_113_A_partition_without_an_owner_holds_up_only_its_own_commands(bool refusesAtOnce)
    {
        _a.Options.MaxInFlightPerConnection = 1;
        var silent = Partitioning.Of(_a.Door);
        var owned = new TaskCompletionSource();
        _a.Operations.OnTheWay = p => p == silent ? owned.Task : Task.CompletedTask;
        var first = await QueueAsync();
        var second = await QueueAsync();
        if (refusesAtOnce)
        {
            _a.Operations.Unowned = p => p == silent;
            owned.SetResult();
            await Eventually.UntilAsync(() => _a.Logs.WithEventId(2442).Any(), ct: Ct);
        }

        var elsewhere = await QueueAsync(_other);
        await AdvanceUntilAsync(() => _a.Channel.Calls.Count > 0);
        _a.Channel.Calls.ShouldHaveSingleItem().CommandId.ShouldBe(elsewhere.Value);

        // Its owner is there: one after the other, in their order, and not more at once than allowed.
        _a.Operations.Unowned = _ => false;
        owned.TrySetResult();
        await UntilAsync(first, CommandState.Dispatched, advance: true);
        _a.Channel.Calls.Count.ShouldBe(1);
        _a.Channel.Complete(elsewhere.Value, ConnectorCommandResult.Succeeded());
        await AdvanceUntilAsync(() => _a.Channel.Calls.Count > 1);
        _a.Channel.Complete(first.Value, ConnectorCommandResult.Succeeded());
        await AdvanceUntilAsync(() => _a.Channel.Calls.Count > 2);
        _a.Channel.Calls.Select(c => c.CommandId).ShouldBe([elsewhere.Value, first.Value, second.Value]);
        _a.Channel.MaxInFlight.ShouldBe(1);
    }

    [Fact]
    public async Task CMD_U_114_An_outcome_is_repeated_until_the_owner_has_it_and_the_next_command_does_not_wait()
    {
        _a.Options.MaxInFlightPerConnection = 1;
        var id = await QueueAsync();
        await AdvanceUntilAsync(() => _a.Channel.Calls.Count > 0);
        var silent = Partitioning.Of(_a.Door);
        _a.Operations.Unowned = p => p == silent;
        _a.Channel.Complete(id.Value, ConnectorCommandResult.Succeeded());
        var next = await QueueAsync(_other);
        await AdvanceUntilAsync(() => _a.Channel.Calls.Count > 1);
        _b.Command(id).State.ShouldBe(CommandState.Dispatched);

        _a.Operations.Unowned = _ => false;
        await UntilAsync(id, CommandState.Succeeded, advance: true);
        Kinds(id).Count(k => k == CommandRecordKinds.Succeeded).ShouldBe(1);
        _a.Channel.Complete(next.Value, ConnectorCommandResult.Succeeded());
    }

    [Fact]
    public async Task CMD_U_115_The_next_owner_leaves_a_sent_command_alone_while_its_connection_has_the_same_token()
    {
        var id = await QueueAsync();
        await AdvanceUntilAsync(() => _a.Channel.Calls.Count > 0);
        _b.Dispatch!.Recovered(Partitioning.Of(_a.Door));
        await _b.TickAsync();
        _a.Channel.Complete(id.Value, ConnectorCommandResult.Succeeded());
        await UntilAsync(id, CommandState.Succeeded);
        Kinds(id).ShouldBe([CommandRecordKinds.Requested, CommandRecordKinds.Queued, CommandRecordKinds.Dispatched, CommandRecordKinds.Succeeded]);

        // The node that sent it never says what came of it: unknown, and not sent again.
        var lost = await QueueAsync();
        await AdvanceUntilAsync(() => _a.Channel.Calls.Count > 1);
        _b.Time.Advance(_b.Command(lost).Timeout + TimeSpan.FromSeconds(59));
        await _b.TickAsync();
        _b.Command(lost).State.ShouldBe(CommandState.Dispatched);
        _b.Time.Advance(TimeSpan.FromSeconds(1));
        await _b.TickAsync();
        _b.Command(lost).Failure!.MessageKey.ShouldBe("errors.commands.outcome_unknown");
    }

    [Fact]
    public async Task CMD_U_116_The_queue_moves_with_the_connection_and_what_the_node_before_reports_later_does_not_count()
    {
        var sent = await QueueAsync();
        await AdvanceUntilAsync(() => _a.Channel.Calls.Count > 0);
        var waiting = await QueueAsync();
        _workOfA.Lose(_a.Connection);
        await Eventually.UntilAsync(() => Queued(_a) == 0, because: "the queue is emptied", ct: Ct);

        // B gets the connection, with a higher token.
        _workOfB.Gain(_a.Connection, 9);
        await _b.TickAsync();
        _b.Command(sent).Attempt.ShouldBe(2);
        await Eventually.UntilAsync(() => _b.Channel.Calls.Count > 0, ct: Ct);

        // Both go out here, one at a time, with the new token. The result of the first attempt comes while the second one is out.
        for (var i = 0; i < 2; i++)
        {
            await Eventually.UntilAsync(() => _b.Channel.Calls.Count > i, ct: Ct);
            if (_b.Channel.Calls[i].CommandId == sent.Value)
            {
                await UntilAsync(sent, CommandState.Dispatched);
                _a.Channel.Complete(sent.Value, ConnectorCommandResult.Failed(FailureCategory.InternalError, ConnectorMessage.Of("late")));
                await Eventually.UntilAsync(() => _b.Logs.WithEventId(2420).Any(), ct: Ct);
            }

            _b.Channel.Complete(_b.Channel.Calls[i].CommandId, ConnectorCommandResult.Succeeded());
        }

        await UntilAsync(sent, CommandState.Succeeded);
        await UntilAsync(waiting, CommandState.Succeeded);
        _a.Channel.Calls.Count.ShouldBe(1);
        _b.Channel.Fences.ShouldBe([9UL, 9UL]);
        Kinds(sent).ShouldNotContain(CommandRecordKinds.Failed);
    }

    [Fact]
    public async Task CMD_U_117_A_command_whose_connection_no_node_runs_ends_in_time()
    {
        var ownership = new TestWorkOwnership();
        await using var alone = new CommandsHarness(dispatch: true, ownership: ownership);
        alone.Connections.Set(alone.Connection, ConnectionState.Configured);
        var id = (await alone.AcceptAsync(alone.Request())).Id;
        await alone.TickAsync();
        alone.Command(id).State.ShouldBe(CommandState.Queued, "the next node may start it");
        alone.Time.Advance(alone.Command(id).ExpiresAt - alone.Time.GetUtcNow());
        await alone.TickAsync();
        alone.Command(id).State.ShouldBe(CommandState.Expired);

        // Switched off: a person hears it at once, an automation waits.
        alone.Connections.Set(alone.Connection, ConnectionState.Disabled);
        var person = (await alone.AcceptAsync(alone.Request())).Id;
        var automation = (await alone.AcceptAsync(alone.Request(issuer: new CommandIssuer.Automation(TestIds.Of<AutomationId>(1), TestIds.Of<AutomationRunId>(1), alone.Operator)))).Id;
        await alone.TickAsync();
        alone.Command(person).Failure!.MessageKey.ShouldBe("errors.commands.connection.down");
        alone.Command(automation).State.ShouldBe(CommandState.Queued);
    }

    [Fact]
    public async Task CMD_U_118_A_command_that_ends_while_the_connection_is_down_does_not_free_the_device_of_another()
    {
        var sent = await QueueAsync();
        await AdvanceUntilAsync(() => _a.Channel.Calls.Count > 0);
        _a.Connections.Set(_a.Connection, ConnectionState.Faulted);
        var refused = await QueueAsync();
        await UntilAsync(refused, CommandState.Failed);
        _a.Connections.Set(_a.Connection, ConnectionState.Connected);
        var next = await QueueAsync();
        var elsewhere = await QueueAsync(_other);
        await AdvanceUntilAsync(() => _a.Channel.Calls.Count > 1);
        _a.Channel.Calls.Select(c => c.CommandId).ShouldBe([sent.Value, elsewhere.Value]);
        _b.Command(next).State.ShouldBe(CommandState.Queued);

        _a.Channel.Complete(sent.Value, ConnectorCommandResult.Succeeded());
        await AdvanceUntilAsync(() => _a.Channel.Calls.Count > 2);
        _a.Channel.Calls[2].CommandId.ShouldBe(next.Value);
    }

    [Fact]
    public async Task CMD_U_119_A_new_attempt_takes_the_place_of_the_one_whose_answer_never_came()
    {
        _a.Operations.LosesAnswer = _ => true;
        var id = await QueueAsync();
        await UntilAsync(id, CommandState.Dispatched);
        await Eventually.UntilAsync(() => _a.Logs.WithEventId(2442).Any(), ct: Ct);

        // The connection was given up and taken again by the same node.
        _workOfA.Gain(_a.Connection, 9);
        _workOfB.HeldElsewhere(_a.Connection, 9);
        await _b.TickAsync();
        _b.Command(id).Attempt.ShouldBe(2);
        _a.Operations.LosesAnswer = _ => false;
        await AdvanceUntilAsync(() => _a.Channel.Calls.Count > 0);
        _a.Channel.Complete(id.Value, ConnectorCommandResult.Succeeded());
        await UntilAsync(id, CommandState.Succeeded);
        _a.Channel.Calls.ShouldHaveSingleItem().Attempt.ShouldBe(2);
        _a.Channel.Fences.ShouldBe([9UL]);
    }

    [Fact]
    public async Task CMD_U_124_On_a_single_node_a_slow_partition_takes_no_command_out_of_its_batch()
    {
        await using var h = new CommandsHarness(dispatch: true);
        h.AddDoor(_other);
        h.Channel.Batches = true;
        h.Channel.BatchHandler = _ => ConnectorCommandResult.Succeeded();
        h.Channel.Handler = h.Channel.BatchHandler;
        h.Connections.Set(h.Connection, ConnectionState.Starting);
        await h.AcceptAsync(h.Request() with { Target = new CommandTargetSpec.Devices([h.Door, _other]) });
        await Eventually.UntilAsync(() => Queued(h) == 2, ct: Ct);

        var written = new TaskCompletionSource();
        h.Operations.OnTheWay = p => p == Partitioning.Of(_other) ? written.Task : Task.CompletedTask;
        h.Connections.Set(h.Connection, ConnectionState.Connected);
        await Eventually.UntilAsync(() => h.Operations.Steps > 0, ct: Ct);
        h.Time.Advance(ConnectionDispatcher.AnswerWithin * 2);
        written.SetResult();
        await Eventually.UntilAsync(() => h.Channel.BatchCalls.Count + h.Channel.Calls.Count > 0, ct: Ct);
        h.Channel.BatchCalls.ShouldHaveSingleItem().Count.ShouldBe(2);
    }

    [Fact]
    public async Task CMD_U_122_A_node_that_starts_with_a_snapshot_queues_what_waits_for_its_connection()
    {
        _workOfA.Lose(_a.Connection);
        var id = await QueueAsync();
        var (items, _) = new PendingCommandSnapshot(_b.Processor, _b.Time).Collect(Partitioning.Of(_a.Door));
        var ownership = new TestWorkOwnership();
        ownership.Gain(_a.Connection, 7);
        await using var started = new CommandsHarness(dispatch: true, ownership: ownership);
        started.Operations.Owner = _ => _b;
        started.Channel.Handler = _ => ConnectorCommandResult.Succeeded();
        new PendingCommandSnapshot(started.Processor, started.Time).Restore(Partitioning.Of(_a.Door), items);
        await UntilAsync(id, CommandState.Succeeded);
        started.Channel.Calls.ShouldHaveSingleItem().CommandId.ShouldBe(id.Value);
    }

    [Fact]
    public async Task CMD_U_123_The_owner_ends_an_expired_command_only_when_the_node_with_its_queue_has_not_done_so()
    {
        _a.Operations.OnTheWay = _ => new TaskCompletionSource().Task;
        var id = await QueueAsync();
        _b.Time.Advance(_b.Command(id).ExpiresAt - _b.Time.GetUtcNow() + TimeSpan.FromSeconds(9));
        await _b.TickAsync();
        _b.Command(id).State.ShouldBe(CommandState.Queued);
        _b.Time.Advance(TimeSpan.FromSeconds(1));
        await _b.TickAsync();
        _b.Command(id).State.ShouldBe(CommandState.Expired);
    }

    [Fact]
    public async Task CMD_U_121_A_node_that_has_not_heard_yet_that_its_connection_moved_sends_nothing()
    {
        _workOfB.HeldElsewhere(_a.Connection, 9);
        var id = await QueueAsync();
        await Eventually.UntilAsync(() => _a.Operations.Steps > 0, because: "the owner has answered", ct: Ct);
        _workOfB.HeldElsewhere(_a.Connection, 7);
        var next = await QueueAsync();
        await AdvanceUntilAsync(() => _a.Channel.Calls.Count > 0);
        _a.Channel.Calls.ShouldHaveSingleItem().CommandId.ShouldBe(next.Value);
        _b.Command(id).State.ShouldBe(CommandState.Queued);
    }

    [Theory]
    [InlineData("late")]
    [InlineData("right lost")]
    [InlineData("given up")]
    public async Task CMD_U_120_A_command_written_down_as_sent_is_not_sent_too_late_or_without_the_right(string why)
    {
        _a.Operations.LosesAnswer = _ => true;
        var id = await QueueAsync();
        await UntilAsync(id, CommandState.Dispatched);
        await Eventually.UntilAsync(() => _a.Logs.WithEventId(2442).Any(), ct: Ct);
        if (why == "late")
        {
            _a.Time.Advance(ConnectionDispatcher.SendWithin);
        }
        else if (why == "right lost")
        {
            _a.Authorizer.Allowed.Remove(_a.Operator);
        }
        else
        {
            _b.Time.Advance(_b.Command(id).Timeout + TimeSpan.FromSeconds(60));
            await _b.TickAsync();
            _b.Command(id).State.ShouldBe(CommandState.Failed);
            _a.Operations.LosesAnswer = _ => false;
            var next = await QueueAsync();
            await AdvanceUntilAsync(() => _a.Channel.Calls.Count > 0);
            _a.Channel.Calls.ShouldHaveSingleItem().CommandId.ShouldBe(next.Value);
            return;
        }

        _a.Operations.LosesAnswer = _ => false;
        await UntilAsync(id, why == "late" ? CommandState.TimedOut : CommandState.Failed, advance: true);
        _a.Channel.Calls.ShouldBeEmpty();
    }

    private static int Queued(CommandsHarness h) => Enum.GetValues<Contracts.CommandPriority>().Sum(p => h.Dispatch!.Of(h.Connection)!.Queued(p));

    private async Task<CommandId> QueueAsync(DeviceId? door = null) => (await _b.AcceptAsync(_b.Request(target: door))).Id;

    private List<string> Kinds(CommandId id) => [.. _b.RecordsOf(id).Select(r => r.Envelope.Kind)];

    private Task UntilAsync(CommandId id, CommandState state, bool advance = false) => advance
        ? AdvanceUntilAsync(() => _b.Command(id).State == state)
        : Eventually.UntilAsync(() => _b.Command(id).State == state, because: $"{state} expected, is {_b.Command(id).State}", ct: Ct);

    /// <summary>Time passes on A until something is so.</summary>
    private Task AdvanceUntilAsync(Func<bool> condition) => Eventually.UntilAsync(() =>
    {
        if (condition())
        {
            return true;
        }

        _a.Time.Advance(TimeSpan.FromMilliseconds(100));
        return false;
    }, ct: Ct);
}
