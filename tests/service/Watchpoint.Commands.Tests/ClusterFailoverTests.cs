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
using CommandPriority = Watchpoint.Commands.Contracts.CommandPriority;

namespace Watchpoint.Commands.Tests;

/// <summary>
/// Commands when partitions and connections move (spec CLU §6–§7, CMD §7.2, §8): a gained partition's commands are dispatched with this
/// node's tokens, a lost partition's commands wait for its next owner (CLU-U-042…044, CLU-U-052).
/// </summary>
[Trait("layer", "U")]
[Trait("spec", "CLU")]
public sealed class ClusterFailoverTests : IAsyncDisposable
{
    private readonly TestWorkOwnership _ownership = new();
    private readonly HashSet<int> _owned = [];
    private readonly CommandsHarness _h;

    public ClusterFailoverTests()
    {
        _h = new CommandsHarness(dispatch: true, ownership: _ownership);
        _h.Partitions.Owns = p =>
        {
            lock (_owned)
            {
                return _owned.Contains(p);
            }
        };
    }

    public ValueTask DisposeAsync() => _h.DisposeAsync();

    [Fact]
    public async Task CLU_U_042_Commands_queued_on_the_lost_owner_are_dispatched_by_the_new_owner_with_its_tokens()
    {
        var p = Partitioning.Of(_h.Door);
        Own(p);
        _h.Processor.Sink = null; // the previous owner queued them and died before dispatching
        var first = await QueueAsync(_h.Door, CommandPriority.Normal);
        var urgent = await QueueAsync(_h.Door, CommandPriority.Critical, _h.Supervisor);
        _h.Processor.Sink = _h.Dispatch;

        // This node gains the partition (PIP replays it) and holds the connection's lease with token 88.
        _ownership.Gain(p, 12);
        _ownership.Gain(_h.Connection, 88);
        _h.Dispatch!.Recovered(p);

        await UntilCallsAsync(1);
        _h.Channel.Calls[0].CommandId.ShouldBe(urgent.Value, "priority order is kept");
        _h.Channel.Complete(urgent.Value, ConnectorCommandResult.Succeeded());
        await UntilCallsAsync(2);
        _h.Channel.Complete(first.Value, ConnectorCommandResult.Succeeded());
        await UntilStateAsync(first, CommandState.Succeeded);
        _h.Channel.Fences.ShouldBe([88UL, 88UL]);
        _h.Channel.Calls.ShouldAllBe(c => c.Attempt == 1);
    }

    [Fact]
    public async Task CLU_U_043_A_command_dispatched_by_the_lost_owner_is_never_sent_again_blindly()
    {
        var p = Partitioning.Of(_h.Door);
        Own(p);
        _h.Processor.Sink = null;
        var idempotent = await QueueAsync(_h.Door);
        await _h.DeliverAsync(idempotent, CommandRecordKinds.Dispatched, new CommandDispatchedBody(idempotent, 1, NodeId.New()));
        var retried = await QueueAsync(_h.Door);
        await _h.DeliverAsync(retried, CommandRecordKinds.Dispatched, new CommandDispatchedBody(retried, 1, null));
        await _h.DeliverAsync(retried, CommandRecordKinds.Queued, new CommandQueuedBody(retried, CommandPriority.Normal, 2));
        await _h.DeliverAsync(retried, CommandRecordKinds.Dispatched, new CommandDispatchedBody(retried, 2, NodeId.New()));
        _h.Processor.Sink = _h.Dispatch;

        _ownership.Gain(p, 13);
        _ownership.Gain(_h.Connection, 90);
        _h.Dispatch!.Recovered(p);

        // CMD §8: an idempotent first attempt goes again as attempt 2 (with this node's token); a second attempt is not
        // re-sent, its outcome is unknown.
        await UntilCallsAsync(1);
        _h.Channel.Calls.ShouldHaveSingleItem().CommandId.ShouldBe(idempotent.Value);
        _h.Channel.Calls[0].Attempt.ShouldBe(2);
        _h.Channel.Fences.ShouldBe([90UL]);
        (await UntilStateAsync(retried, CommandState.Failed)).Failure!.MessageKey.ShouldBe("errors.commands.outcome_unknown");
        _h.Channel.Complete(idempotent.Value, ConnectorCommandResult.Succeeded());
        await UntilStateAsync(idempotent, CommandState.Succeeded);
        _h.Channel.Calls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task CLU_U_044_The_queued_commands_of_a_lost_partition_wait_at_their_connection_for_its_next_owner()
    {
        _h.Options.MaxInFlightPerConnection = 1;
        var p = Partitioning.Of(_h.Door);
        var other = OtherDoor(p);
        var q = Partitioning.Of(other);
        Own(p);
        Own(q);
        _ownership.Gain(p, 1);
        _ownership.Gain(q, 2);
        _ownership.Gain(_h.Connection, 5);
        var blocker = await QueueAsync(_h.Door);
        await UntilCallsAsync(1);
        var waiting = await QueueAsync(other);
        await Eventually.UntilAsync(() => QueuedHere() == 1, ct: TestContext.Current.CancellationToken);

        // q moves to another node while its command waits behind the blocker.
        Disown(q);
        _ownership.Lose(q);
        _h.Channel.Complete(blocker.Value, ConnectorCommandResult.Succeeded());
        await UntilStateAsync(blocker, CommandState.Succeeded);
        await Eventually.UntilAsync(() => _h.Logs.WithEventId(2442).Any(), ct: TestContext.Current.CancellationToken);
        QueuedHere().ShouldBe(1);
        _h.Channel.Calls.Count.ShouldBe(1, "nothing is sent that its owner has not written down");
        _h.Command(waiting).State.ShouldBe(CommandState.Queued);
        _h.Logs.WithEventId(2440).ShouldBeEmpty();

        Own(q);
        _h.Time.Advance(ConnectionDispatcher.AskAgain);
        await UntilCallsAsync(2);
        _h.Channel.Calls[1].CommandId.ShouldBe(waiting.Value);
    }

    /// <summary>The dispatch is made when it is first needed. A node that never ran a partition can get a connection: it follows records, or only the time.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CMD_U_126_A_node_that_only_follows_partitions_sends_the_commands_of_its_connection(bool records)
    {
        await using var follows = new CommandsHarness();
        var asked = new List<Type>();
        var subscriber = new CommandSubscriber(follows.Processor, new Asked(asked));
        var context = new PartitionContext(1, null) { IsRecovering = true, Now = follows.Time.GetUtcNow() };
        if (records)
        {
            subscriber.OnFollowed(context, []);
        }
        else
        {
            subscriber.OnFollowedTick(context);
        }

        asked.ShouldBe([typeof(CommandDispatch)], "it takes part in the changes of ownership from then on");
    }

    [Fact]
    public async Task CMD_U_130_A_command_written_down_as_sent_when_its_connection_moved_is_sent_by_the_next_node()
    {
        var p = Partitioning.Of(_h.Door);
        Own(p);
        _ownership.Gain(p, 1);
        _ownership.Gain(_h.Connection, 5);
        var id = await QueueAsync(_h.Door);
        await UntilCallsAsync(1);

        // The runtime refuses it: the connection is on the way to another node.
        _ownership.Lose(_h.Connection);
        _h.Channel.Complete(id.Value, ConnectorCommandResult.Failed(Watchpoint.Integration.Abstractions.Model.FailureCategory.ConnectionDown, ConnectorMessage.Of(CommandNotDone.NotGiven)));
        await UntilStateAsync(id, CommandState.Queued);
        _h.Command(id).Attempt.ShouldBe(2);
        _h.Channel.Calls.Count.ShouldBe(1);

        _ownership.Gain(_h.Connection, 9);
        await UntilCallsAsync(2);
        _h.Channel.Complete(id.Value, ConnectorCommandResult.Succeeded());
        await UntilStateAsync(id, CommandState.Succeeded);
    }

    [Fact]
    public async Task CLU_U_052_A_dispatch_racing_with_the_loss_of_its_partition_is_handed_over_without_reaching_the_connector()
    {
        _h.Options.MaxInFlightPerConnection = 1;
        var p = Partitioning.Of(_h.Door);
        var other = OtherDoor(p);
        var q = Partitioning.Of(other);
        Own(p);
        Own(q);
        _ownership.Gain(_h.Connection, 5);
        var blocker = await QueueAsync(_h.Door);
        await UntilCallsAsync(1);
        var waiting = await QueueAsync(other);

        // The lease of q is gone but the ownership event has not arrived yet: the dispatch is refused on the partition.
        Disown(q);
        _h.Channel.Complete(blocker.Value, ConnectorCommandResult.Succeeded());
        await UntilStateAsync(blocker, CommandState.Succeeded);
        await Eventually.UntilAsync(() => _h.Logs.WithEventId(2442).Any(), ct: TestContext.Current.CancellationToken);

        _h.Channel.Calls.Count.ShouldBe(1);
        _h.Command(waiting).State.ShouldBe(CommandState.Queued);
        _h.Logs.WithEventId(2440).ShouldBeEmpty("a hand-over is not a dispatch failure");
    }

    private int QueuedHere() => Enum.GetValues<CommandPriority>().Sum(p => _h.Dispatch!.Of(_h.Connection)!.Queued(p));

    private void Own(int partition)
    {
        lock (_owned)
        {
            _owned.Add(partition);
        }
    }

    private void Disown(int partition)
    {
        lock (_owned)
        {
            _owned.Remove(partition);
        }
    }

    private DeviceId OtherDoor(int partition)
    {
        for (var n = 2; ; n++)
        {
            var id = TestIds.Device(n);
            if (Partitioning.Of(id) != partition)
            {
                return _h.Registry.Devices.ContainsKey(id) ? id : _h.AddDoor(id);
            }
        }
    }

    private async Task<CommandId> QueueAsync(DeviceId door, CommandPriority? priority = null, UserId? user = null)
    {
        var accepted = await _h.AcceptAsync(_h.Request(target: door, priority: priority, issuer: _h.User(user)));
        return accepted.Id;
    }

    private Task UntilCallsAsync(int count) =>
        Eventually.UntilAsync(() => _h.Channel.Calls.Count >= count, because: $"{count} connector calls expected, saw {_h.Channel.Calls.Count}",
            ct: TestContext.Current.CancellationToken);

    private async Task<Command> UntilStateAsync(CommandId id, CommandState state)
    {
        await Eventually.UntilAsync(() => _h.Command(id).State == state, because: $"{id} should reach {state}, is {_h.Command(id).State}",
            ct: TestContext.Current.CancellationToken);
        return _h.Command(id);
    }

    private sealed class Asked(List<Type> types) : IServiceProvider
    {
        public object? GetService(Type serviceType)
        {
            types.Add(serviceType);
            return null;
        }
    }
}
