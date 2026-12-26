using System.Runtime.CompilerServices;
using System.Text.Json;
using Shouldly;
using Watchpoint.Commands.Contracts;
using Watchpoint.Commands.Internal;
using Watchpoint.Commands.Internal.Groups;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Testing.Async;
using Xunit;
using CommandPriority = Watchpoint.Commands.Contracts.CommandPriority;

namespace Watchpoint.Commands.Tests;

/// <summary>Groups on the nodes that did not take the request, and after a restart (spec CMD §8.1, §10; #450 point 3).</summary>
[Trait("layer", "U")]
[Trait("spec", "CMD")]
public sealed class GroupsOnEveryNodeTests : IAsyncDisposable
{
    private readonly FakeSys _sys = new();
    private readonly List<CommandsHarness> _nodes = [];
    private readonly CommandsHarness _a;

    public GroupsOnEveryNodeTests() => _a = Node();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        foreach (var node in _nodes)
        {
            await node.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CMD_U_131_Another_node_shows_the_same_group_whichever_of_its_records_comes_first(bool childrenFirst)
    {
        var b = Node(writes: false);
        var told = new List<CommandId>();
        b.Groups.Progressed += told.Add;
        var group = await RequestAsync(refused: 1);
        await SettleAsync(_a, Children(_a, group)[0], CommandRecordKinds.Succeeded);
        await WrittenAsync(g => g.Counters is { Succeeded: 1, Rejected: 1 });

        if (childrenFirst)
        {
            b.Follow(_a.Log);
            b.Service.GetGroup(group).ShouldFailWith("commands.command.not_found");
            b.ReadGroups();
        }
        else
        {
            b.ReadGroups();
            b.Follow(_a.Log);
        }

        SameView(b, group);
        View(b, group).Counters.ShouldBe(new CommandGroupCounters(4, 1, 0, 0, 0, 0, 1, 2));
        told.ShouldContain(group, "the live topic of this node");

        // Its last children end: shown here as there, and written by the one that writes.
        await SettleAsync(_a, Children(_a, group)[1], CommandRecordKinds.Failed);
        await SettleAsync(_a, Children(_a, group)[2], CommandRecordKinds.TimedOut);
        await WrittenAsync(g => g.Counters.Pending == 0);
        b.Follow(_a.Log);
        SameView(b, group);
        View(b, group).CompletedAt.ShouldNotBeNull();
        Written(CommandGroupRecordKinds.Completed).Count.ShouldBe(1);
        b.ReadGroups();
        SameView(b, group);
        _sys.Records.Count(r => r.Kind == CommandGroupRecordKinds.Completed).ShouldBe(1);
    }

    [Fact]
    public async Task CMD_U_132_After_a_restart_a_group_has_the_children_that_ended_long_before()
    {
        var group = await RequestAsync(refused: 1);
        await SettleAsync(_a, Children(_a, group)[0], CommandRecordKinds.Succeeded);
        await WrittenAsync(g => g.Counters is { Succeeded: 1, Rejected: 1 });
        var before = View(_a, group);

        // The commands of the snapshot: the ended ones left it.
        var pending = Children(_a, group).Skip(1).Select(_a.Command).ToList();
        var restarted = Node(writes: false);
        restarted.Time.Advance(TimeSpan.FromTicks(1_234)); // the log keeps milliseconds
        foreach (var command in pending)
        {
            restarted.Processor.Restore(Partitioning.Of(command.Target), [command], restarted.Time.GetUtcNow());
        }

        restarted.ReadGroups();
        View(restarted, group).ShouldBeEquivalentTo(before);

        // It goes on with the group and writes its end, once.
        restarted.Groups.Write(true);
        await SettleAsync(restarted, pending[0].Id, CommandRecordKinds.Failed);
        await SettleAsync(restarted, pending[1].Id, CommandRecordKinds.Succeeded);
        var completed = await WrittenAsync(g => g.Counters.Pending == 0);
        completed.Counters.ShouldBe(new CommandGroupCounters(4, 2, 1, 0, 0, 0, 1, 0));

        // A group that is over is there after the next restart too, with every child.
        var again = Node(writes: false);
        again.ReadGroups();
        View(again, group).ShouldBeEquivalentTo(View(restarted, group));
        again.Groups.Write(true);
        Written(CommandGroupRecordKinds.Completed).Count.ShouldBe(1);

        // A day after its end nobody keeps it.
        again.Groups.Prune(View(again, group).CompletedAt!.Value);
        again.Service.GetGroup(group).ShouldFailWith("commands.command.not_found");
    }

    [Fact]
    public async Task CMD_U_133_The_next_writer_writes_what_the_one_before_left_out()
    {
        var b = Node(writes: false);
        var group = await RequestAsync();
        b.ReadGroups();
        b.Follow(_a.Log);
        _a.Groups.Write(false);
        foreach (var child in Children(_a, group))
        {
            await SettleAsync(_a, child, CommandRecordKinds.Succeeded);
        }

        b.Follow(_a.Log);
        View(b, group).Counters.Pending.ShouldBe(0);
        _sys.Records.Count.ShouldBe(1, "nobody writes: only the request");

        b.Groups.Write(true);
        var completed = await WrittenAsync(g => g.Counters.Pending == 0);
        completed.Ended!.Select(e => e.Id).ShouldBe(Children(_a, group));
        completed.Ended!.ShouldAllBe(e => e.State == CommandState.Succeeded);

        // The one before still writes its end at that moment: it is the same record for the log.
        _a.Groups.Write(true);
        await Eventually.UntilAsync(() => _sys.Records.Count(r => r.Kind == CommandGroupRecordKinds.Completed) == 2, ct: Ct);
        _sys.Records.Where(r => r.Kind == CommandGroupRecordKinds.Completed).Select(r => r.Id).Distinct().Count().ShouldBe(1);
    }

    [Fact]
    public async Task CMD_U_134_A_record_the_log_did_not_take_is_written_later_with_its_children()
    {
        var group = await RequestAsync();
        var failures = 0;
        _sys.Appending = _ =>
        {
            Interlocked.Increment(ref failures);
            throw new PipelineException(PipelineErrors.LogUnavailable("test"));
        };
        foreach (var child in Children(_a, group))
        {
            await SettleAsync(_a, child, CommandRecordKinds.Succeeded);
        }

        await Eventually.UntilAsync(() => _a.Logs.Entries.Any(e => e.EventId == 2441), ct: Ct);
        _sys.Appending = null;
        await Eventually.UntilAsync(
            () =>
            {
                _a.Time.Advance(TimeSpan.FromSeconds(1));
                return Written(CommandGroupRecordKinds.Completed).Count == 1;
            },
            ct: Ct);

        failures.ShouldBeGreaterThan(0);
        var next = Node(writes: false);
        next.ReadGroups();
        View(next, group).ShouldBeEquivalentTo(View(_a, group));
    }

    [Fact]
    public async Task CMD_U_135_A_large_group_names_its_children_in_several_records()
    {
        // Devices nobody knows: every child is refused at once.
        var targets = Enumerable.Range(1_000, 5_000).Select(i => TestIds.Device(i)).ToList();
        var group = (await _a.AcceptAsync(_a.Request(reason: "r") with { Target = new CommandTargetSpec.Devices(targets) })).Id;

        // The numbers are those of the group from the first record on; the names of the children follow.
        await Eventually.UntilAsync(() => Written(CommandGroupRecordKinds.Completed).Count == 1, ct: Ct);

        _sys.Records.ShouldAllBe(r => r.Body.GetRawText().Length < 512 * 1024);
        var bodies = Written(CommandGroupRecordKinds.Progress).Concat(Written(CommandGroupRecordKinds.Completed)).ToList();
        bodies.ShouldAllBe(b => b.Ended!.Count <= GroupCommandCoordinator.MaxEndedPerRecord);
        bodies.SelectMany(b => b.Ended!).Select(e => e.Target).ShouldBe(Enumerable.Range(0, 5_000), ignoreOrder: true);
        var next = Node(writes: false);
        next.ReadGroups();
        View(next, group).Counters.Rejected.ShouldBe(5_000);
    }

    [Fact]
    public async Task CMD_U_136_The_same_request_recorded_by_two_nodes_is_one_group_everywhere()
    {
        CommandId? first = null;
        _sys.Appending = record =>
        {
            _sys.Appending = null;
            var body = JsonSerializer.Deserialize<CommandGroupRequestedBody>(record.Body, CommandRecordCodec.Json)!;
            first = CommandId.New();
            _sys.Store(record with { Id = Guid.CreateVersion7(), Body = CommandsHarness.Records.SerializeBody(record.Kind, body with { GroupId = first.Value }) });
        };
        (await _a.AcceptAsync(Request("race"))).Id.ShouldBe(first!.Value);
        var second = _sys.Records.Where(r => r.Kind == CommandGroupRecordKinds.Requested)
            .Select(r => JsonSerializer.Deserialize<CommandGroupRequestedBody>(r.Body, CommandRecordCodec.Json)!.GroupId).Last();
        second.ShouldNotBe(first.Value);
        var b = Node(writes: false);

        foreach (var node in new[] { _a, b })
        {
            node.ReadGroups();
            View(node, first.Value).Counters.Pending.ShouldBe(4);
            node.Service.GetGroup(second).ShouldFailWith("commands.command.not_found");
        }
    }

    [Fact]
    public async Task CMD_U_137_The_failed_children_are_retried_from_another_node_as_they_were_requested()
    {
        var group = await RequestAsync();
        await SettleAsync(_a, Children(_a, group)[1], CommandRecordKinds.Failed);
        var b = Node(writes: false);
        b.ReadGroups();
        b.Follow(_a.Log);

        var retry = (await b.Service.RetryFailedAsync(group, b.User(), null, null, Ct)).ShouldBeSuccess();

        var child = b.Command(View(b, retry.Id).Children.ShouldHaveSingleItem().CommandId!.Value);
        var failed = _a.Command(Children(_a, group)[1]);
        (child.Target, child.Path, child.Reason, child.Priority, child.Timeout).ShouldBe((failed.Target, failed.Path, "drill", CommandPriority.High, TimeSpan.FromSeconds(7)));
        View(b, retry.Id).RetryOf.ShouldBe(group);
    }

    [Fact]
    public async Task CMD_U_138_The_owner_of_partition_0_writes_once_it_has_read_the_log_also_after_a_record_nobody_can_read()
    {
        var group = await RequestAsync();
        _a.Groups.Write(false);
        foreach (var child in Children(_a, group))
        {
            await SettleAsync(_a, child, CommandRecordKinds.Succeeded);
        }

        _sys.Store(_sys.Records[0] with { Id = Guid.CreateVersion7(), Body = JsonSerializer.SerializeToElement("not a group") });
        var ownership = new TestWorkOwnership();
        var b = Node(writes: false);
        b.Follow(_a.Log);
        var log = new GroupLog(_sys) { Unavailable = true };
        using var follower = new GroupFollower(b.Groups, b.Processor, log, log, CommandsHarness.Records, b.Time, b.LoggerOf<GroupFollower>(), ownership);
        await follower.StartAsync(Ct);

        // The log does not answer at first: asked again.
        await Eventually.UntilAsync(() => b.Logs.WithEventId(2445).Any(), ct: Ct);
        log.Unavailable = false;
        await Eventually.UntilAsync(
            () =>
            {
                b.Time.Advance(GroupFollower.RetryDelay);
                return b.Service.GetGroup(group).IsSuccess && b.Logs.WithEventId(2446).Any();
            },
            ct: Ct);
        _sys.Records.Count.ShouldBe(2, "it only follows");

        ownership.Gain(0, 1);
        (await WrittenAsync(g => g.Counters.Pending == 0)).Counters.Succeeded.ShouldBe(4);
        ownership.Lose(0);
        var other = await RequestAsync();
        await Eventually.UntilAsync(() => b.Service.GetGroup(other).IsSuccess, because: "it follows again", ct: Ct);
        await follower.StopAsync(Ct);
        b.Logs.WithEventId(2445).ShouldHaveSingleItem();
        Written(CommandGroupRecordKinds.Completed).Count.ShouldBe(1);
    }

    private CommandsHarness Node(bool writes = true)
    {
        var node = new CommandsHarness(sys: _sys);
        node.Groups.Write(writes);
        for (var i = 1; i <= 4; i++)
        {
            node.AddDoor(TestIds.Device(i));
        }

        _nodes.Add(node);
        return node;
    }

    private CommandRequest Request(string? key = null) =>
        _a.Request(reason: "drill", key: key, priority: CommandPriority.High, timeout: TimeSpan.FromSeconds(7), path: CommandsHarness.TamperTest) with
        {
            Target = new CommandTargetSpec.Devices([.. Enumerable.Range(1, 4).Select(i => TestIds.Device(i))]),
        };

    /// <summary>Requests a group of four doors on the first node; the last ones are out of use and refused.</summary>
    private async Task<CommandId> RequestAsync(int refused = 0)
    {
        for (var i = 0; i < refused; i++)
        {
            _a.AddDoor(TestIds.Device(4 - i), enabled: false);
        }

        return (await _a.AcceptAsync(Request())).Id;
    }

    private static CommandGroup View(CommandsHarness node, CommandId group) => node.Service.GetGroup(group).ShouldBeSuccess();

    private void SameView(CommandsHarness node, CommandId group) => View(node, group).ShouldBeEquivalentTo(View(_a, group));

    /// <summary>The children that were not refused.</summary>
    private static List<CommandId> Children(CommandsHarness node, CommandId group) =>
        [.. View(node, group).Children.Where(c => c.State != CommandState.Rejected).Select(c => c.CommandId!.Value)];

    private static async Task SettleAsync(CommandsHarness node, CommandId id, string kind)
    {
        await node.DeliverAsync(id, CommandRecordKinds.Dispatched, new CommandDispatchedBody(id, 1, null));
        await (kind == CommandRecordKinds.Failed
            ? node.DeliverAsync(id, kind, new CommandFailedBody(id, new CommandFailure(FailureCategory.Conflict, "errors.test", new Dictionary<string, string?>(), null)))
            : kind == CommandRecordKinds.Succeeded ? node.DeliverAsync(id, kind, new CommandSucceededBody(id, 10))
            : node.DeliverAsync(id, kind, new CommandIdBody(id)));
        node.Time.Advance(GroupCommandCoordinator.ProgressInterval);
    }

    private List<CommandGroupProgressBody> Written(string kind) =>
        [.. _sys.Records.Where(r => r.Kind == kind).Select(r => JsonSerializer.Deserialize<CommandGroupProgressBody>(r.Body, CommandRecordCodec.Json)!)];

    private Task<CommandGroupProgressBody> WrittenAsync(Func<CommandGroupProgressBody, bool> wanted) =>
        Eventually.UntilAsync(() => Written(CommandGroupRecordKinds.Progress).Concat(Written(CommandGroupRecordKinds.Completed)).LastOrDefault(wanted), ct: Ct)!;
}

/// <summary>The stream of <see cref="FakeSys"/> as the followers read it.</summary>
internal sealed class GroupLog(FakeSys sys) : ILogConsumerFactory, IEventLogReader
{
    /// <summary>The log does not answer.</summary>
    public bool Unavailable { get; set; }

    public async IAsyncEnumerable<LogFollowerBatch> FollowAsync(
        LogStream stream, IReadOnlyList<string> kindFilter, long? fromSequence, int maxBatch, TimeSpan pollInterval, [EnumeratorCancellation] CancellationToken ct)
    {
        Answer();
        var next = (int)(fromSequence ?? (sys.Records.Count + 1));
        yield return new LogFollowerBatch([], next - 1);
        while (true)
        {
            var all = sys.Records;
            if (all.Count >= next)
            {
                yield return new LogFollowerBatch([.. all.Select((r, i) => new LogRecord(i + 1, r)).Skip(next - 1).Where(r => kindFilter.Contains(r.Envelope.Kind))], all.Count);
                next = all.Count + 1;
            }

            ct.ThrowIfCancellationRequested();
            await Task.Yield();
        }
    }

    public ValueTask<LogStreamEnd?> GetEndAsync(LogStream stream, CancellationToken ct)
    {
        Answer();
        return new(new LogStreamEnd(1, sys.Records.Count));
    }

    public ILogConsumer CreateDurable(string name, LogStream stream, IReadOnlyList<string> kindFilter, LogConsumerOptions options) => throw new NotSupportedException();

    public IAsyncEnumerable<LogRecord> ReadPartitionAsync(int partition, long fromSequence, CancellationToken ct) => throw new NotSupportedException();

    public IAsyncEnumerable<LogRecord> ReadPartitionsAsync(IReadOnlySet<int> partitions, long fromSequence, CancellationToken ct) => throw new NotSupportedException();

    public IAsyncEnumerable<LogRecord> ReadGlobalAsync(LogStream stream, long fromSequence, CancellationToken ct) => throw new NotSupportedException();

    public ValueTask<long> GetLastSequenceAsync(CancellationToken ct) => throw new NotSupportedException();

    public ValueTask<long> GetFirstAvailableSequenceAsync(CancellationToken ct) => throw new NotSupportedException();

    private void Answer()
    {
        if (Unavailable)
        {
            throw new PipelineException(PipelineErrors.LogUnavailable("test"));
        }
    }
}
