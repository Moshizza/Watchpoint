using Shouldly;
using Watchpoint.Commands.Contracts;
using Watchpoint.Commands.Internal;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Testing;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.Commands.Tests;

/// <summary>A command that was accepted is found on the node that accepted it, whatever that node has read of the event log (spec CMD §8.1, #912).</summary>
[Trait("layer", "U")]
[Trait("spec", "CMD")]
public sealed class AcceptedCommandTests : IAsyncDisposable
{
    /// <summary>The person is signed in on A; B runs the partitions, and A reads what B writes only when a test says so.</summary>
    private readonly CommandsHarness _a = new();
    private readonly CommandsHarness _b = new();

    public AcceptedCommandTests() => _a.Operations.Owner = _ => _b;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        await _a.DisposeAsync();
        await _b.DisposeAsync();
    }

    [Fact]
    public async Task CMD_U_145_An_accepted_command_is_found_and_can_be_cancelled_before_this_node_has_read_it()
    {
        var id = (await WithoutReadingAsync(_a.Service.RequestAsync(_a.Request(), Ct))).ShouldBeSuccess().Id;

        var known = _a.Command(id);
        (known.State, known.Target, known.Issuer.Identity).ShouldBe((CommandState.Queued, _a.Door, _a.Operator));
        known.QueuedAt.ShouldNotBeNull();
        Listed().ShouldBe([(id, CommandState.Queued)]);

        (await WithoutReadingAsync(_a.Service.CancelAsync(id, _a.User(), Ct))).ShouldBeSuccess();
        _b.Command(id).State.ShouldBe(CommandState.Cancelled);

        // What it reads counts from then on, once.
        _a.Follow(_b.Log);
        Listed().ShouldBe([(id, CommandState.Cancelled)]);
        _a.Command(id).ShouldBeEquivalentTo(_b.Command(id));
    }

    [Fact]
    public async Task CMD_U_146_The_command_that_a_repeated_request_is_answered_with_is_found_too()
    {
        _a.Operations.LosesAnswer = _ => true;
        (await _a.Service.RequestAsync(_a.Request(key: "k"), Ct)).ShouldFailWith(PipelineErrors.OperationNotConfirmedCode);
        _a.Operations.LosesAnswer = _ => false;
        var first = _b.Log[0].Envelope.Corr.Command!.Value;
        await _b.DeliverAsync(first, CommandRecordKinds.Dispatched, new CommandDispatchedBody(first, 1, null));

        var again = await _a.AcceptAsync(_a.Request(key: "k"));

        again.Id.ShouldBe(first);
        _a.Command(first).ShouldBeEquivalentTo(_b.Command(first));
        _a.Command(first).State.ShouldBe(CommandState.Dispatched);
    }

    [Fact]
    public async Task CMD_U_147_A_command_stays_readable_while_its_partition_comes_to_this_node()
    {
        var open = await _b.AcceptAsync(_b.Request());
        var done = await _b.AcceptAsync(_b.Request());
        await _b.Service.CancelAsync(done.Id, _b.User(), Ct);
        _a.Follow(_b.Log);
        var p = Partitioning.Of(_a.Door);
        var subscriber = new CommandSubscriber(_a.Processor, new Nothing());

        // What is stored is older than both, or newer than the end of one: neither is in it.
        subscriber.OnRecoveryStarting(p);
        _a.Processor.Restore(p, [], _a.Time.GetUtcNow());
        _a.Command(open.Id).State.ShouldBe(CommandState.Queued);
        _a.Command(done.Id).State.ShouldBe(CommandState.Cancelled);

        _a.Processor.OnRecords(p, _b.RecordsOf(open.Id), recovering: true);
        subscriber.OnRecoveryCompleted(p, _b.Log[^1].Sequence);
        _a.Command(open.Id).State.ShouldBe(CommandState.Queued);
        _a.Command(done.Id).State.ShouldBe(CommandState.Cancelled, "it ended: that stays readable for 24 h");
        _a.Time.Advance(CommandsOptions.ReadCacheRetention);
        _a.Service.Get(done.Id).ShouldFailWith("commands.command.not_found");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CMD_U_148_What_ended_elsewhere_without_this_node_knowing_how_is_not_shown_as_open(bool gained)
    {
        var open = await _b.AcceptAsync(_b.Request());
        _a.Follow(_b.Log);
        var p = Partitioning.Of(_a.Door);
        var subscriber = new CommandSubscriber(_a.Processor, new Nothing());
        _a.Processor.Restore(p, [], _a.Time.GetUtcNow());

        // Also when the recovery failed and the partition is followed again.
        if (gained)
        {
            subscriber.OnRecoveryCompleted(p, _b.Log[^1].Sequence);
        }
        else
        {
            ((IPartitionFollower)subscriber).OnFollowing([p]);
        }

        _a.Service.Get(open.Id).ShouldFailWith("commands.command.not_found");
        Listed().ShouldBeEmpty();
    }

    [Fact]
    public async Task CMD_U_149_An_accepted_command_this_node_never_read_goes_when_its_partition_comes_without_it()
    {
        var ended = (await WithoutReadingAsync(_a.Service.RequestAsync(_a.Request(), Ct))).ShouldBeSuccess().Id;
        var open = (await WithoutReadingAsync(_a.Service.RequestAsync(_a.Request(), Ct))).ShouldBeSuccess().Id;
        var elsewhere = _a.AddDoor(OtherDoor());
        var other = (await WithoutReadingAsync(_a.Service.RequestAsync(_a.Request(target: elsewhere), Ct))).ShouldBeSuccess().Id;
        var p = Partitioning.Of(_a.Door);
        var subscriber = new CommandSubscriber(_a.Processor, new Nothing());

        // Followed: this node may only begin to read.
        ((IPartitionFollower)subscriber).OnFollowing([p]);
        Listed().Select(c => c.Id).ShouldBe([ended, open, other], ignoreOrder: true);

        // The first ended on its owner and left the stored commands; the replay has the second.
        _a.Processor.Restore(p, [], _a.Time.GetUtcNow());
        _a.Processor.OnRecords(p, _b.RecordsOf(open), recovering: true);
        _a.Command(ended).State.ShouldBe(CommandState.Queued, "the replay is not complete");
        subscriber.OnRecoveryCompleted(p, _b.Log[^1].Sequence);

        _a.Service.Get(ended).ShouldFailWith("commands.command.not_found");
        Listed().Select(c => c.Id).ShouldBe([open, other], ignoreOrder: true, "the other partition is not touched");
    }

    private DeviceId OtherDoor() =>
        Enumerable.Range(2, 100).Select(n => TestIds.Device(n)).First(d => Partitioning.Of(d) != Partitioning.Of(_a.Door));

    private List<(CommandId Id, CommandState State)> Listed() =>
        [.. _a.Service.List(new CommandListQuery(), new PageRequest(50, null)).ShouldBeSuccess().Items.Select(c => (c.Id, c.State))];

    /// <summary>The answer when this node reads nothing for as long as it waits.</summary>
    private async Task<T> WithoutReadingAsync<T>(Task<T> call)
    {
        await Eventually.UntilAsync(() =>
        {
            _a.Time.Advance(TimeSpan.FromMilliseconds(100));
            return call.IsCompleted;
        }, ct: Ct);
        return await call;
    }

    private sealed class Nothing : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }
}
