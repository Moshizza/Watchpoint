using Shouldly;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.Health.Contracts;
using Watchpoint.Host.Modules;
using Watchpoint.Kernel.Ids;
using Xunit;

namespace Watchpoint.Hosting.Tests;

[Trait("layer", "U")]
[Trait("spec", "HLT")]
public sealed class FilesHealthTests
{
    [Fact]
    public async Task HLT_U_111_Health_names_the_nodes_that_still_have_deleted_files()
    {
        var (away, removed, looked) = (NodeId.New(), NodeId.New(), NodeId.New());
        var source = new HealthModule.FilesSource(new Statistics([new OpenPurges(away, 1), new OpenPurges(removed, 2), new OpenPurges(looked, 3)]),
            new Members([Node(away, "b", NodeState.Unreachable), Node(removed, "c", NodeState.Left), Node(looked, "d", NodeState.Left)]),
            new Removed([new RemovedNode(removed.Value, "c", DateTimeOffset.UnixEpoch, null)]));

        var sample = await source.SampleAsync(TestContext.Current.CancellationToken);

        sample.OpenPurges.ShouldBe([new OpenPurgesSample(away.Value, "b", 1, Removed: false), new OpenPurgesSample(removed.Value, "c", 2, Removed: true)]);
        (sample.CopiesAlone, sample.CopiesLeftOut, sample.Unknown, sample.UnknownUntil).ShouldBe((4, 5, 6, DateTimeOffset.UnixEpoch));
    }

    private static NodeInfo Node(NodeId id, string name, NodeState state) =>
        new(id, name, new HashSet<NodeRole>(), state, "1.0.0.0", [], "linux", DateTimeOffset.UnixEpoch, NodeLoad.Empty);

    private sealed class Statistics(IReadOnlyList<OpenPurges> open) : IFileStatistics
    {
        public FileCopyState? Copies => null;

        public Task<FilesStatistics> SampleAsync(CancellationToken ct) => Task.FromResult(new FilesStatistics([], 0)
        {
            CopiesAlone = 4,
            CopiesLeftOut = 5,
            Unknown = 6,
            UnknownUntil = DateTimeOffset.UnixEpoch,
            OpenPurges = open,
        });
    }

    private sealed class Members(IReadOnlyList<NodeInfo> all) : IClusterMembership
    {
        public event Action<MembershipChange>? Changed
        {
            add { }
            remove { }
        }

        public event Action<bool>? QuorumChanged
        {
            add { }
            remove { }
        }

        public NodeId Self => NodeId.New();

        public bool HasQuorum => true;

        IReadOnlyList<NodeInfo> IClusterMembership.Members => all;
    }

    private sealed class Removed(IReadOnlyList<RemovedNode> nodes) : IClusterNodesStatus
    {
        public IReadOnlyList<RemovedNode> Unacknowledged => nodes;

        public Task<int?> CountServersAsync(CancellationToken ct) => Task.FromResult<int?>(null);
    }
}
