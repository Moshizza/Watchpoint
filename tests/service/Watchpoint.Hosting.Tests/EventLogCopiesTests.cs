using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Host.Modules;
using Watchpoint.Host.Nats;
using Watchpoint.Kernel.Ids;
using Xunit;

namespace Watchpoint.Hosting.Tests;

/// <summary>What was counted of the event log's copies, how long it holds, and what health says of a node that is drained (spec CLU §4.4, §10).</summary>
[Trait("layer", "U")]
[Trait("spec", "CLU")]
public sealed class EventLogCopiesTests
{
    private static readonly LogCopies _copies = new(3, ["a", "b", "c"], new Dictionary<Guid, string>(), []);

    [Fact]
    public void CLU_U_119_A_count_that_is_missing_old_or_from_before_a_change_of_the_members_is_none()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var snapshot = new LogCopiesSnapshot(time);
        snapshot.Latest.ShouldBeNull("never counted");

        snapshot.Keep(snapshot.Begin(), _copies);
        snapshot.Latest.ShouldBe(_copies);
        time.Advance(TimeSpan.FromSeconds(15));
        snapshot.Latest.ShouldBe(_copies);
        time.Advance(TimeSpan.FromMilliseconds(1));
        snapshot.Latest.ShouldBeNull("older than 15 s");

        // As old as its beginning, not as its end.
        var slow = snapshot.Begin();
        time.Advance(TimeSpan.FromSeconds(16));
        snapshot.Keep(slow, _copies);
        snapshot.Latest.ShouldBeNull("it took too long");

        snapshot.Keep(snapshot.Begin(), _copies);
        snapshot.Keep(snapshot.Begin(), null);
        snapshot.Latest.ShouldBeNull("a count that failed leaves nothing of the one before");

        // A node left, came back or is drained: what was counted before, or while it happened, is of a state that is over.
        snapshot.Keep(snapshot.Begin(), _copies);
        snapshot.Outdate();
        snapshot.Latest.ShouldBeNull();
        var during = snapshot.Begin();
        snapshot.Outdate();
        snapshot.Keep(during, _copies);
        snapshot.Latest.ShouldBeNull();
        snapshot.Keep(snapshot.Begin(), _copies);
        snapshot.Latest.ShouldBe(_copies);
    }

    [Fact]
    public void CLU_U_120_Health_names_the_nodes_that_are_drained_and_must_not_be_stopped_yet()
    {
        var (active, draining, drained) = (Node("a", NodeState.Active), Node("b", NodeState.Draining), Node("c", NodeState.Drained));
        var copies = new LogCopies(3, ["a", "b", "c"], new Dictionary<Guid, string> { [active.Id.Value] = "a", [draining.Id.Value] = "b", [drained.Id.Value] = "c" },
            [new LogCopy("LOG", 3, ["a", "b"])]);

        HealthModule.ClusterSource.NotToStop([active, draining, drained], copies)
            .ShouldHaveSingleItem().ShouldBe(new(draining.Id.Value, "b", NodeStop.CopiesIncomplete), "the active one is not asked about, the third holds no copy yet");
        HealthModule.ClusterSource.NotToStop([active, draining, drained], null).Select(n => (n.Name, n.Reason)).ShouldBe([("b", NodeStop.Unknown), ("c", NodeStop.Unknown)]);
        HealthModule.ClusterSource.NotToStop([active, draining, drained], copies with { Copies = [new LogCopy("LOG", 3, ["a", "b", "c"])] }).ShouldBeEmpty();
    }

    [Fact]
    public void CLU_U_127_Health_names_the_node_that_alone_has_the_event_log()
    {
        var (first, second) = (Node("a", NodeState.Active), Node("b", NodeState.Unreachable));
        var copies = new LogCopies(1, ["a"], new Dictionary<Guid, string> { [first.Id.Value] = "a", [second.Id.Value] = "b" }, [new LogCopy("LOG", 1, ["a"])]);
        HealthModule.ClusterSource.OnlyLog([first, second], copies).ShouldBe("a", "also while the other one is away");
        HealthModule.ClusterSource.OnlyLog([first], copies).ShouldBeNull("there is no other node");
        HealthModule.ClusterSource.OnlyLog([first, second with { State = NodeState.Left }], copies).ShouldBeNull();
        HealthModule.ClusterSource.OnlyLog([first, second], copies with { Servers = 3, Answering = ["a", "b", "c"] }).ShouldBeNull();
        HealthModule.ClusterSource.OnlyLog([first, second], null).ShouldBeNull();
    }

    private static NodeInfo Node(string name, NodeState state) =>
        new(NodeId.New(), name, new HashSet<NodeRole>(), state, "1.0.0.0", [], "linux", DateTimeOffset.UnixEpoch, NodeLoad.Empty);
}
