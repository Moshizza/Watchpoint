using Shouldly;
using Watchpoint.Cluster.Contracts;
using Xunit;

namespace Watchpoint.Cluster.Tests;

/// <summary>Whether a node may be stopped without stopping the event log (spec CLU §10).</summary>
[Trait("layer", "U")]
[Trait("spec", "CLU")]
public sealed class NodeStopTests
{
    private static readonly Guid _a = Guid.Parse("01937b5e-8c00-7000-8000-00000000000a");
    private static readonly Guid _b = Guid.Parse("01937b5e-8c00-7000-8000-00000000000b");
    private static readonly Guid _c = Guid.Parse("01937b5e-8c00-7000-8000-00000000000c");
    private static readonly Dictionary<Guid, string> _servers = new() { [_a] = "a", [_b] = "b", [_c] = "c" };
    private static readonly NodeStop _safe = new(true, null);

    [Fact]
    public void CLU_U_117_A_node_may_be_stopped_when_every_stream_and_consumer_keeps_what_it_needs_without_it()
    {
        // Three copies of everything, all complete.
        var full = Copies(3, ["a", "b", "c"], new LogCopy("LOG", 3, ["a", "b", "c"]), new LogCopy("LOG history", 3, ["c", "a", "b"]));
        foreach (var node in _servers.Keys)
        {
            NodeStop.Of(full, node).ShouldBe(_safe);
        }

        // The third server has just come: the log has its one copy on the first.
        var joined = Copies(3, ["a", "b", "c"], new LogCopy("LOG", 1, ["a"]));
        NodeStop.Of(joined, _a).ShouldBe(Not(NodeStop.CopiesIncomplete));
        NodeStop.Of(joined, _b).ShouldBe(_safe, "it holds nothing that the others lack");

        // Raised, one copy still on its way: two of three must stay.
        var catching = Copies(3, ["a", "b", "c"], new LogCopy("LOG", 3, ["a", "b"]));
        NodeStop.Of(catching, _a).ShouldBe(Not(NodeStop.CopiesIncomplete));
        NodeStop.Of(catching, _c).ShouldBe(_safe);

        // The position of a consumer counts like the stream.
        var consumer = Copies(3, ["a", "b", "c"], new LogCopy("LOG", 3, ["a", "b", "c"]), new LogCopy("LOG history", 1, ["b"]));
        NodeStop.Of(consumer, _b).ShouldBe(Not(NodeStop.CopiesIncomplete));
        NodeStop.Of(consumer, _a).ShouldBe(_safe);

        // Five servers: two may be missing from five copies, one from a majority of three.
        var five = Copies(5, ["a", "b", "c", "d", "e"], new LogCopy("LOG", 5, ["a", "b", "c"]));
        NodeStop.Of(five, _a).ShouldBe(Not(NodeStop.CopiesIncomplete));
    }

    [Fact]
    public void CLU_U_117_Without_a_majority_of_the_servers_or_a_count_it_is_not_yet()
    {
        // One of three is down: a second one must not go.
        var down = Copies(3, ["a", "b"], new LogCopy("LOG", 3, ["a", "b"]));
        NodeStop.Of(down, _a).ShouldBe(Not(NodeStop.NoMajority));
        NodeStop.Of(down, _c).ShouldBe(_safe, "it is the one that is down already");

        // Two servers: never. What happens then depends on where the copies are, not on which node is the first.
        var two = Copies(2, ["a", "b"], new LogCopy("LOG", 1, ["a"]), new LogCopy("LOG history", 1, ["a"]));
        NodeStop.Of(two, _a).ShouldBe(Not(NodeStop.TwoServersStops));
        NodeStop.Of(two, _b).ShouldBe(Not(NodeStop.TwoServersDegraded));

        // Something of it on each: whichever stops, a part of the log stops.
        var spread = Copies(2, ["a", "b"], new LogCopy("LOG", 1, ["a"]), new LogCopy("KV_wp_things", 1, ["b"]));
        NodeStop.Of(spread, _a).ShouldBe(Not(NodeStop.TwoServersStops));
        NodeStop.Of(spread, _b).ShouldBe(Not(NodeStop.TwoServersStops));

        // A cluster of three that lost one for good still has three copies on the two: without one of them there is no majority of them.
        var left = Copies(2, ["a", "b"], new LogCopy("LOG", 3, ["a", "b"]));
        NodeStop.Of(left, _a).ShouldBe(Not(NodeStop.TwoServersStops));

        var one = Copies(1, ["a"], new LogCopy("LOG", 1, ["a"]));
        NodeStop.Of(one, _a).ShouldBe(Not(NodeStop.OneServer));
        NodeStop.Of(one, _b).ShouldBe(_safe);

        NodeStop.Of(null, _a).ShouldBe(Not(NodeStop.Unknown));
        NodeStop.Of(Copies(3, ["a", "b", "c"]), Guid.NewGuid()).ShouldBe(Not(NodeStop.Unknown), "nobody knows its server");

        // A node without a list of the known ones: its server has its id.
        var named = new LogCopies(3, [_a.ToString(), "b", "c"], new Dictionary<Guid, string>(), [new LogCopy("LOG", 1, [_a.ToString()])]);
        NodeStop.Of(named, _a).ShouldBe(Not(NodeStop.CopiesIncomplete));

        // The event log is not on the nodes: stopping one takes nothing from it.
        NodeStop.Of(new LogCopies(0, [], new Dictionary<Guid, string>(), []), _a).ShouldBe(_safe);
    }

    [Fact]
    public void CLU_U_127_Of_two_nodes_the_one_without_the_event_log_may_be_stopped()
    {
        // The other node's server answers too, but has no part of the log.
        var two = Copies(1, ["a"], new LogCopy("LOG", 1, ["a"]), new LogCopy("LOG history", 1, ["a"]));
        NodeStop.Of(two, _b).ShouldBe(_safe);
        NodeStop.Of(two, _a).ShouldBe(Not(NodeStop.OneServer));
    }

    private static NodeStop Not(string reason) => new(false, reason);

    private static LogCopies Copies(int servers, string[] answering, params LogCopy[] copies) => new(servers, answering, _servers, copies);
}
