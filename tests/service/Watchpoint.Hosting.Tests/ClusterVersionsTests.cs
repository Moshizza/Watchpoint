using Shouldly;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Host.Modules;
using Watchpoint.Kernel.Ids;
using Xunit;

namespace Watchpoint.Hosting.Tests;

[Trait("layer", "U")]
[Trait("spec", "HLT")]
public sealed class ClusterVersionsTests
{
    [Fact]
    public void HLT_U_109_Health_names_the_nodes_while_their_versions_differ()
    {
        var (a, b) = (Node("a", "1.0.0.0"), Node("b", "1.1.0.0"));

        HealthModule.ClusterSource.MixedVersions([b, a]).ShouldBe(["a (1.0.0.0)", "b (1.1.0.0)"]);
        HealthModule.ClusterSource.MixedVersions([a, b with { State = NodeState.Unreachable }]).Count.ShouldBe(2, "it may be in the middle of its update");
        HealthModule.ClusterSource.MixedVersions([a, b with { State = NodeState.Left }]).ShouldBeEmpty();
        HealthModule.ClusterSource.MixedVersions([a, a with { Name = "c" }]).ShouldBeEmpty();
    }

    private static NodeInfo Node(string name, string version) =>
        new(NodeId.New(), name, new HashSet<NodeRole>(), NodeState.Active, version, [], "linux", DateTimeOffset.UnixEpoch, NodeLoad.Empty);
}
