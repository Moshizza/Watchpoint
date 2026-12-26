using System.Collections.Concurrent;
using Shouldly;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Cluster.Internal;
using Watchpoint.Cluster.Tests.Support;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Ids;
using Watchpoint.Testing.Time;
using Xunit;

namespace Watchpoint.Cluster.Tests;

/// <summary>A node the licence does not cover (spec CLU §4.6): it works only when no other node can, and then always.</summary>
[Trait("layer", "U")]
[Trait("spec", "CLU")]
public sealed class StandbyTests
{
    private static readonly TimeSpan _step = TimeSpan.FromSeconds(2);
    private readonly TestCluster _cluster = new();
    private readonly TestClock _clock = new();
    private DateTimeOffset? _until;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(14)]
    [InlineData(-1)]
    public async Task CLU_U_111_A_node_on_standby_takes_over_when_no_other_is_left_and_gives_the_work_back(int days)
    {
        _until = _clock.GetUtcNow().AddDays(days);
        var a = new TestNode(_cluster, _clock);
        var b = new TestNode(_cluster, _clock, standbyUntil: () => _until);
        var takeovers = new List<DateTimeOffset?>();
        b.Ownership.StandbyTookOver += takeovers.Add;
        var connection = ConnectionId.New();
        a.Ownership.DeclareConnections([connection]);
        b.Ownership.DeclareConnections([connection]);
        await TestNodes.RunAsync(_clock, [b, a], rounds: 8, _step, Ct);
        a.Membership.Members.Single(m => m.Id == b.Id).ShouldSatisfyAllConditions(m => m.State.ShouldBe(NodeState.Standby), m => m.StandbyUntil.ShouldBe(_until));
        (a.Ownership.OwnedPartitions.Count, b.Ownership.OwnedPartitions.Count, a.Ownership.OwnsConnection(connection), b.Ownership.OwnsConnection(connection)).ShouldBe((64, 0, true, false));
        var gate = b.Gate.WaitUntilHeldAsync("alarms", Ct).AsTask();
        await TestNodes.RunAsync(_clock, [a, b], rounds: 3, _step, Ct);
        gate.IsCompleted.ShouldBeFalse();
        takeovers.ShouldBeEmpty();

        // The licensed node is gone: the site must not lose its alarms.
        for (var i = 0; i < 20 && !(gate.IsCompleted && b.Ownership.OwnedPartitions.Count == 64 && b.Ownership.OwnsConnection(connection)); i++)
        {
            if (!gate.IsCompleted)
            {
                await _clock.WaitForTimersAsync(1, Ct);
            }

            await TestNodes.RunAsync(_clock, [b], rounds: 1, _step, Ct);
            await Task.Yield();
        }

        var alarms = await gate.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        (b.Ownership.OwnedPartitions.Count, b.Ownership.OwnsConnection(connection), alarms.IsCancellationRequested).ShouldBe((64, true, false));
        takeovers.ShouldBe([_until]);
        b.Logs.WithEventId(3559).ShouldHaveSingleItem();
        new ClusterClientNodeList(b.Membership).Nodes.Count.ShouldBe(1, "clients find it");

        // Another one with a licence comes: everything goes to it, also what runs once.
        var c = new TestNode(_cluster, _clock);
        c.Ownership.DeclareConnections([connection]);
        await TestNodes.RunAsync(_clock, [b, c], rounds: 8, _step, Ct);
        (b.Ownership.OwnedPartitions.Count, c.Ownership.OwnedPartitions.Count, c.Ownership.OwnsConnection(connection), alarms.IsCancellationRequested).ShouldBe((0, 64, true, true));
        b.Logs.WithEventId(3560).ShouldHaveSingleItem();

        // A licence names it: it is a node like the others again.
        _until = null;
        await TestNodes.RunAsync(_clock, [b, c], rounds: 2, _step, Ct);
        c.Membership.Members.Single(m => m.Id == b.Id).State.ShouldBe(NodeState.Active);
        b.Logs.WithEventId(3558).ShouldHaveSingleItem();
        takeovers.Count.ShouldBe(1);
    }

    [Fact]
    public async Task CLU_U_112_Work_that_only_the_node_on_standby_has_the_role_for_stays_with_it()
    {
        _until = _clock.GetUtcNow().AddDays(14);
        var a = new TestNode(_cluster, _clock, roles: new HashSet<NodeRole> { NodeRole.Pipeline, NodeRole.Front });
        var b = new TestNode(_cluster, _clock, standbyUntil: () => _until);
        var connection = ConnectionId.New();
        a.Ownership.DeclareConnections([connection]);
        b.Ownership.DeclareConnections([connection]);
        await TestNodes.RunAsync(_clock, [a, b], rounds: 10, _step, Ct);
        (a.Ownership.OwnedPartitions.Count, b.Ownership.OwnedPartitions.Count, b.Ownership.OwnsConnection(connection)).ShouldBe((64, 0, true));
    }

    [Fact]
    public async Task CLU_U_114_What_a_node_on_standby_gives_back_is_finished_first()
    {
        _until = _clock.GetUtcNow().AddDays(14);
        var b = new TestNode(_cluster, _clock, standbyUntil: () => _until);
        var connection = ConnectionId.New();
        b.Ownership.DeclareConnections([connection]);
        await TestNodes.RunAsync(_clock, [b], rounds: 6, _step, Ct);
        (b.Ownership.OwnedPartitions.Count, b.Ownership.OwnsConnection(connection)).ShouldBe((64, true));

        var c = new TestNode(_cluster, _clock);
        c.Ownership.DeclareConnections([connection]);
        // Several pieces of work finish at the same time.
        var finished = new ConcurrentDictionary<OwnedWork, byte>();
        ((IWorkOwnership)b.Ownership).OnHandover((work, _) =>
        {
            // A partition still writes what is queued; no command goes to the connection any more.
            (work.Connection != connection ? b.Ownership.OwnsPartition(work.Partition) : !b.Ownership.OwnsConnection(connection)).ShouldBeTrue();
            finished.TryAdd(work, 0).ShouldBeTrue("each once");
            return Task.CompletedTask;
        });
        var early = new List<OwnedWork>();
        ((IWorkOwnership)c.Ownership).Changed += change =>
        {
            if (change.Gained && !finished.ContainsKey(change.Work))
            {
                early.Add(change.Work);
            }
        };
        await TestNodes.RunAsync(_clock, [b, c], rounds: 8, _step, Ct);

        (b.Ownership.OwnedPartitions.Count, c.Ownership.OwnedPartitions.Count, c.Ownership.OwnsConnection(connection)).ShouldBe((0, 64, true));
        (finished.Count, early.Count).ShouldBe((65, 0));
        b.Logs.WithEventId(3533).ShouldBeEmpty();
    }
}
