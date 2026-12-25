using System.Net;
using Shouldly;
using Watchpoint.Audit.Contracts;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Cluster.Internal.Kv;
using Watchpoint.Cluster.Internal.Membership;
using Watchpoint.Cluster.Tests.Support;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Logging;
using Watchpoint.Testing.Time;
using Xunit;

namespace Watchpoint.Cluster.Tests;

/// <summary>The known nodes of the cluster and the removal of one (spec CLU §4.2).</summary>
[Trait("layer", "U")]
[Trait("spec", "CLU")]
public sealed class KnownNodesTests : IDisposable
{
    private readonly TestClock _clock = new();
    private readonly InMemoryKv _kv = new();
    private readonly LogCollector _logs = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _logs.Dispose();

    [Fact]
    public async Task CLU_U_093_A_node_is_shut_out_only_when_the_bucket_says_that_it_was_removed()
    {
        var (a, b, c) = (Peer("a"), Peer("b"), Peer("c"));
        var link = new FakeLink(a, [a, b]);
        var directory = Directory(link);
        directory.Peers.ShouldBe([a, b], ignoreOrder: true);

        // An empty bucket, one of another node, a marker of the bucket, rubbish: nobody is cut off.
        await directory.ApplyToServerAsync(Ct);
        directory.Apply(new KvEntry(b.Id.ToString("D"), ReadOnlyMemory<byte>.Empty, 1, Deleted: true)).ShouldBeFalse();
        directory.Apply(new KvEntry(b.Id.ToString("D"), "{"u8.ToArray(), 2, Deleted: false)).ShouldBeFalse();
        (await directory.AddAsync(c, Ct)).ShouldBeSuccess();
        link.Known.ShouldBe([a, b, c], ignoreOrder: true);

        (await directory.RemoveAsync(b.Id, "b", Guid.CreateVersion7(), Ct)).ShouldBeSuccess();
        link.Known.ShouldBe([a, c], ignoreOrder: true);
        directory.Removed.Single().Name.ShouldBe("b");

        // Another node reads it all from the bucket; b itself is told, and changes nothing.
        var other = new FakeLink(b, [a, b]);
        var second = Directory(other);
        foreach (var entry in _kv.Entries.Values)
        {
            second.Apply(entry);
        }

        await second.ApplyToServerAsync(Ct);
        await second.ApplyToServerAsync(Ct);
        other.Known.ShouldBe([a, b]);
        _logs.WithEventId(3554).ShouldHaveSingleItem();

        // It joins again, with another key.
        (await directory.AddAsync(b with { Key = new string('9', 64) }, Ct)).ShouldBeSuccess();
        directory.Removed.ShouldBeEmpty();
        link.Known.Single(p => p.Id == b.Id).Key.ShouldBe(new string('9', 64));
        _kv.Unavailable = true;
        (await directory.AddAsync(c, Ct)).ShouldFailWith(ClusterErrors.NoQuorumCode);
    }

    [Fact]
    public async Task CLU_U_094_Two_nodes_that_change_the_list_at_once_lose_nothing()
    {
        var self = Peer("a");
        for (var round = 0; round < 20; round++)
        {
            var (x, y) = (Directory(new FakeLink(self, [self])), Directory(new FakeLink(self, [self])));
            var (added, both) = (Peer("new"), Peer("both"));
            await x.AddAsync(both, Ct);
            var results = await Task.WhenAll(
                Task.Run(() => x.AddAsync(added, Ct), Ct), Task.Run(() => y.RemoveAsync(both.Id, "both", Guid.CreateVersion7(), Ct), Ct),
                Task.Run(() => x.RemoveAsync(both.Id, "both", Guid.CreateVersion7(), Ct), Ct));
            results.ShouldAllBe(r => r.IsSuccess);
            var all = Directory(new FakeLink(self, [self]));
            foreach (var entry in _kv.Entries.Values)
            {
                all.Apply(entry);
            }

            all.Peers.ShouldContain(added);
            all.Removed.ShouldContain(r => r.Id == both.Id);
        }

        // Acknowledged on two nodes: once.
        var (one, two) = (Directory(null), Directory(null));
        foreach (var entry in _kv.Entries.Values)
        {
            one.Apply(entry);
            two.Apply(entry);
        }

        var node = one.Unacknowledged[0].Id;
        (await one.AcknowledgeAsync(node, Ct)).ShouldBeSuccess();
        var at = one.Removed.Single(r => r.Id == node).AcknowledgedAt;
        _clock.Advance(TimeSpan.FromHours(1));
        (await two.AcknowledgeAsync(node, Ct)).ShouldBeSuccess();
        _clock.GetUtcNow().ShouldBeGreaterThan(at!.Value);
        one.Unacknowledged.ShouldNotContain(r => r.Id == node);
        (await one.AcknowledgeAsync(node, Ct)).ShouldFailWith(ClusterErrors.NodeNotFoundCode);
    }

    [Fact]
    public async Task CLU_U_095_A_server_that_refuses_the_list_is_asked_again_and_it_is_said_once()
    {
        var (a, b) = (Peer("a"), Peer("b"));
        var link = new FakeLink(a, [a]) { Refuses = 3 };
        var directory = Directory(link);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var retry = directory.RetryAsync(stop.Token);

        (await directory.AddAsync(b, Ct)).ShouldBeSuccess();
        link.Known.ShouldBe([a]);
        await Eventually.UntilAsync(
            () =>
            {
                _clock.Advance(TimeSpan.FromSeconds(2));
                return link.Known.Count == 2;
            },
            ct: Ct);

        _logs.WithEventId(3553).Count().ShouldBeLessThanOrEqualTo(2);
        await stop.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => retry);
    }

    [Fact]
    public async Task CLU_U_098_The_certificate_is_looked_at_every_day_also_when_the_list_never_changes()
    {
        var a = Peer("a");
        var link = new FakeLink(a, [a]);
        var directory = Directory(link);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var renew = directory.RenewAsync(stop.Token);
        for (var day = 1; day <= 3; day++)
        {
            _clock.Advance(PeerDirectory.RenewInterval);
            var expected = day;
            await Eventually.UntilAsync(() => link.Applied == expected, ct: Ct);
        }

        await stop.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => renew);
    }

    [Fact]
    public async Task CLU_U_096_A_node_is_removed_when_it_has_left_and_a_majority_remains()
    {
        var cluster = new TestCluster();
        var (a, b, c) = (new TestNode(cluster, _clock), new TestNode(cluster, _clock), new TestNode(cluster, _clock));
        await TestNodes.RunAsync(_clock, [a, b, c], rounds: 4, TimeSpan.FromSeconds(2), Ct);
        ClusterPeer Of(TestNode n) => new(n.Id.Value, n.Identity.Name, new string('a', 64), n.Id.Value.ToString("D"));
        var link = new FakeLink(Of(a), [Of(a), Of(b), Of(c)]) { Answering = [Of(a).Server, Of(b).Server, Of(c).Server] };
        var directory = Directory(link);
        var audit = new List<AuditRecord>();
        var removal = new NodeRemoval(directory, link, a.Membership, cluster.Members, new ListAudit(audit), _logs.CreateLogger("cluster"));
        var admin = Guid.CreateVersion7();

        (await removal.RemoveAsync(NodeId.New(), admin, Ct)).ShouldFailWith(ClusterErrors.NodeNotFoundCode);
        (await removal.RemoveAsync(a.Id, admin, Ct)).ShouldFailWith(ClusterErrors.NodeNotDrainedCode);
        (await removal.RemoveAsync(c.Id, admin, Ct)).ShouldFailWith(ClusterErrors.NodeNotDrainedCode);

        // It has left; b does not answer now: without c, one of two is no majority.
        await c.Membership.LeaveAsync(Ct);
        a.Sync();
        link.Answering = [Of(a).Server, Of(c).Server];
        var refused = await removal.RemoveAsync(c.Id, admin, Ct);
        refused.ShouldFailWith(ClusterErrors.NoMajorityWithoutCode);
        (refused.Error.Args["answering"], refused.Error.Args["needed"]).ShouldBe((1, 2));
        link.Known.Count.ShouldBe(3, "nothing was changed");
        audit.ShouldBeEmpty();

        link.Answering = [Of(a).Server, Of(b).Server];
        (await removal.RemoveAsync(c.Id, admin, Ct)).ShouldBeSuccess().ShouldBeTrue();
        link.Known.Select(p => p.Id).ShouldBe([a.Id.Value, b.Id.Value], ignoreOrder: true);
        link.Servers.ShouldBe(2);
        a.Sync();
        a.Membership.Members.ShouldNotContain(m => m.Id == c.Id);
        audit.Single().Action.Value.ShouldBe("cluster.nodeRemoved");
        _logs.WithEventId(3555).ShouldHaveSingleItem();

        directory.Unacknowledged.Single().Id.ShouldBe(c.Id.Value);
        (await removal.AcknowledgeAsync(c.Id, admin, "disk destroyed", Ct)).ShouldBeSuccess();
        directory.Unacknowledged.ShouldBeEmpty();
        (audit[^1].Action.Value, audit[^1].Reason).ShouldBe(("cluster.removedNodeAcknowledged", "disk destroyed"));
    }

    [Theory]
    [InlineData("10.1.2.3", "10.1.2.3")]
    [InlineData("::ffff:10.1.2.3", "10.1.2.3")]
    [InlineData("2001:db8:1:2:aaaa::1", "2001:db8:1:2::/64")]
    [InlineData("2001:db8:1:2:bbbb::9", "2001:db8:1:2::/64")]
    public void CLU_U_097_A_subscriber_counts_as_one(string address, string counted) => ClusterJoin.ClientOf(IPAddress.Parse(address)).ShouldBe(counted);

    private static ClusterPeer Peer(string name)
    {
        var id = Guid.CreateVersion7();
        return new ClusterPeer(id, name, new string('0', 64), id.ToString("D"));
    }

    private PeerDirectory Directory(FakeLink? link) => new(
        _kv, link, new ClusterNodeIdentity(NodeId.New(), "a", new HashSet<NodeRole>(), "1", [], "linux", Guid.CreateVersion7()), new ClusterSettings(), _clock, _logs.CreateLogger("cluster"));

    private sealed class ListAudit(List<AuditRecord> records) : IAuditSink
    {
        public ValueTask WriteAsync(AuditRecord record, CancellationToken ct = default)
        {
            records.Add(record);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeLink(ClusterPeer self, IReadOnlyList<ClusterPeer> known) : IClusterPeers
    {
        public int Refuses { get; set; }

        public int Applied { get; private set; }

        public HashSet<string> Answering { get; set; } = [];

        public int Servers { get; private set; } = 3;

        public ClusterPeer? Self => self;

        public IReadOnlyList<ClusterPeer> Known { get; private set; } = known;

        public Task ApplyAsync(IReadOnlyList<ClusterPeer> peers, CancellationToken ct)
        {
            if (Refuses-- > 0)
            {
                throw new InvalidOperationException("refused");
            }

            Known = peers;
            Applied++;
            return Task.CompletedTask;
        }

        public Task<int?> CountServersAsync(CancellationToken ct) => Task.FromResult<int?>(Servers);

        public Task<IReadOnlySet<string>?> ServersAnsweringAsync(CancellationToken ct) => Task.FromResult<IReadOnlySet<string>?>(Answering);

        public Task<bool> RemoveServerAsync(string server, CancellationToken ct)
        {
            Servers--;
            return Task.FromResult(true);
        }
    }
}
