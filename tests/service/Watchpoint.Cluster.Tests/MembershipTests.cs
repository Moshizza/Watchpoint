using System.Security.Cryptography;
using Shouldly;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Cluster.Internal.Membership;
using Watchpoint.Cluster.Tests.Support;
using Watchpoint.Kernel.Testing;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Time;
using Xunit;

namespace Watchpoint.Cluster.Tests;

/// <summary>Membership, join tokens, secrets bundle and quorum (spec CLU §4, CLU-U-001…012, CLU-U-081).</summary>
public sealed class MembershipTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CLU_U_001_Heartbeats_are_written_every_interval_with_roles_state_version_and_load()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        var node = new TestNode(cluster, clock);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var loop = node.Membership.RunAsync(cts.Token);

        await Eventually.UntilAsync(() => cluster.Members.Entries.Count == 1, ct: Ct);
        var first = cluster.Members.Entries.Values.Single();
        for (var i = 1; i <= 3; i++)
        {
            await clock.WaitForTimersAsync(1, Ct);
            clock.Advance(node.Settings.HeartbeatInterval);
            var expected = first.Revision + (ulong)i;
            await Eventually.UntilAsync(() => cluster.Members.Entries.Values.Single().Revision >= expected, ct: Ct);
        }

        var stored = MembershipService.Decode(cluster.Members.Entries[MembershipService.Key(node.Id)]).ShouldNotBeNull();
        stored.Id.ShouldBe(node.Id);
        stored.Roles.ShouldBe(Enum.GetValues<NodeRole>().ToHashSet());
        stored.State.ShouldBe(NodeState.Active);
        stored.Version.ShouldBe("1.2.3");
        stored.LastHeartbeat.ShouldBe(clock.GetUtcNow());
        stored.Load.ShouldBe(NodeLoad.Empty);
        stored.SiteId.ShouldBe(cluster.SiteId);
        await cts.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(loop);
    }

    [Fact]
    public async Task CLU_U_002_A_member_not_seen_for_10_s_is_shown_unreachable_and_comes_back_with_its_next_heartbeat()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        var a = new TestNode(cluster, clock);
        var b = new TestNode(cluster, clock);
        var changes = new List<MembershipChange>();
        a.Membership.Changed += changes.Add;
        await b.TickAsync(Ct);
        await b.TickAsync(Ct); // the first heartbeat says Joining, the second Active
        await a.TickAsync(Ct);
        changes.ShouldContain(c => c.Node.Id == b.Id && c.Kind == MembershipChangeKind.Joined);

        clock.Advance(TimeSpan.FromSeconds(9));
        await a.TickAsync(Ct);
        a.Membership.Members.Single(m => m.Id == b.Id).State.ShouldBe(NodeState.Active);

        clock.Advance(TimeSpan.FromSeconds(1));
        await a.TickAsync(Ct);
        a.Membership.Members.Single(m => m.Id == b.Id).State.ShouldBe(NodeState.Unreachable);
        changes.Count(c => c.Node.Id == b.Id && c.Kind == MembershipChangeKind.Unreachable).ShouldBe(1);

        await b.TickAsync(Ct);
        await a.TickAsync(Ct);
        a.Membership.Members.Single(m => m.Id == b.Id).State.ShouldBe(NodeState.Active);
        changes.Last(c => c.Node.Id == b.Id).Kind.ShouldBe(MembershipChangeKind.Updated);
    }

    [Fact]
    public async Task CLU_U_003_Roles_decide_which_work_a_member_can_take()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        var front = new TestNode(cluster, clock, roles: new HashSet<NodeRole> { NodeRole.Front });
        var pipeline = new TestNode(cluster, clock, roles: new HashSet<NodeRole> { NodeRole.Pipeline, NodeRole.History });

        await TestNodes.RunAsync(clock, [front, pipeline], rounds: 6, TimeSpan.FromSeconds(2), Ct);

        var members = front.Membership.Members;
        members.Single(m => m.Id == front.Id).CanWork(NodeRole.Pipeline).ShouldBeFalse();
        members.Single(m => m.Id == pipeline.Id).CanWork(NodeRole.Pipeline).ShouldBeTrue();
        members.Single(m => m.Id == pipeline.Id).CanWork(NodeRole.Integration).ShouldBeFalse();
        front.Ownership.OwnedPartitions.ShouldBeEmpty();
        pipeline.Ownership.OwnedPartitions.Count.ShouldBe(64);
    }

    [Fact]
    public async Task CLU_U_004_A_node_is_joining_until_its_first_heartbeat_is_stored_then_active_and_left_after_leaving()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        var a = new TestNode(cluster, clock);
        var b = new TestNode(cluster, clock);
        cluster.Unavailable = true;
        (await a.Membership.HeartbeatAsync(Ct)).ShouldBeFalse();
        a.Membership.State.ShouldBe(NodeState.Joining);

        cluster.Unavailable = false;
        (await a.Membership.HeartbeatAsync(Ct)).ShouldBeTrue();
        a.Membership.State.ShouldBe(NodeState.Active);
        MembershipService.Decode(cluster.Members.Entries[MembershipService.Key(a.Id)])!.State.ShouldBe(NodeState.Joining);
        await a.Membership.HeartbeatAsync(Ct);
        MembershipService.Decode(cluster.Members.Entries[MembershipService.Key(a.Id)])!.State.ShouldBe(NodeState.Active);

        var changes = new List<MembershipChange>();
        b.Membership.Changed += changes.Add;
        b.Sync();
        await a.Membership.LeaveAsync(Ct);
        b.Sync();
        changes.Select(c => c.Kind).ShouldBe([MembershipChangeKind.Joined, MembershipChangeKind.Left]);
        b.Membership.Members.Single(m => m.Id == a.Id).State.ShouldBe(NodeState.Left);
    }

    [Fact]
    public async Task CLU_U_005_A_join_token_is_valid_15_minutes_and_single_use()
    {
        var kv = new InMemoryKv();
        var clock = new TestClock();
        var join = new JoinService(kv, clock);
        var admin = Guid.CreateVersion7();

        var token = (await join.CreateAsync(admin, Ct)).ShouldBeSuccess();
        token.ExpiresAt.ShouldBe(clock.GetUtcNow() + TimeSpan.FromMinutes(15));
        kv.Entries.Values.Single().Value.ToArray().ShouldNotContain((byte)'.'); // only the hash is stored

        var record = (await join.RedeemAsync(token.Value, Ct)).ShouldBeSuccess();
        record.Id.ShouldBe(token.Id);
        record.CreatedBy.ShouldBe(admin);
        (await join.RedeemAsync(token.Value, Ct)).ShouldFailWith(ClusterErrors.JoinTokenInvalidCode);

        var late = (await join.CreateAsync(null, Ct)).ShouldBeSuccess();
        clock.Advance(TimeSpan.FromMinutes(15));
        (await join.RedeemAsync(late.Value, Ct)).ShouldFailWith(ClusterErrors.JoinTokenInvalidCode);

        var other = (await join.CreateAsync(null, Ct)).ShouldBeSuccess();
        var forged = other.Value[..33] + new string('A', other.Value.Length - 33);
        (await join.RedeemAsync(forged, Ct)).ShouldFailWith(ClusterErrors.JoinTokenInvalidCode);
        (await join.RedeemAsync("not-a-token", Ct)).ShouldFailWith(ClusterErrors.JoinTokenInvalidCode);
        (await join.RedeemAsync(other.Value, Ct)).ShouldBeSuccess();
    }

    [Fact]
    public async Task CLU_U_006_Two_concurrent_joins_with_one_token_cannot_both_succeed()
    {
        var kv = new InMemoryKv();
        var join = new JoinService(kv, new TestClock());
        for (var round = 0; round < 20; round++)
        {
            var token = (await join.CreateAsync(null, Ct)).ShouldBeSuccess();
            var results = await Task.WhenAll(
                Enumerable.Range(0, 4).Select(_ => Task.Run(() => join.RedeemAsync(token.Value, Ct), Ct)));
            results.Count(r => r.IsSuccess).ShouldBe(1);
        }

        var down = new InMemoryKv { Unavailable = true };
        (await new JoinService(down, new TestClock()).CreateAsync(null, Ct)).ShouldFailWith(ClusterErrors.NoQuorumCode);
    }

    [Fact]
    public void CLU_U_007_The_secrets_bundle_is_wrapped_for_the_joining_node_through_ECDH()
    {
        using var joining = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var tokenId = Guid.CreateVersion7();
        var bundle = RandomNumberGenerator.GetBytes(300);

        var wrapped = SecretsBundleCrypto.Wrap(bundle, joining.ExportSubjectPublicKeyInfo(), tokenId);

        wrapped.Ciphertext.ShouldNotBe(bundle);
        SecretsBundleCrypto.Unwrap(wrapped, joining, tokenId).ShouldBe(bundle);
        SecretsBundleCrypto.Wrap(bundle, joining.ExportSubjectPublicKeyInfo(), tokenId).EphemeralPublicKey.ShouldNotBe(wrapped.EphemeralPublicKey);
    }

    [Fact]
    public void CLU_U_008_A_wrapped_bundle_opens_only_with_the_joining_key_and_token_and_unaltered()
    {
        using var joining = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        using var intruder = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var tokenId = Guid.CreateVersion7();
        var wrapped = SecretsBundleCrypto.Wrap(RandomNumberGenerator.GetBytes(64), joining.ExportSubjectPublicKeyInfo(), tokenId);

        Should.Throw<CryptographicException>(() => SecretsBundleCrypto.Unwrap(wrapped, intruder, tokenId));
        Should.Throw<CryptographicException>(() => SecretsBundleCrypto.Unwrap(wrapped, joining, Guid.CreateVersion7()));
        var altered = wrapped with { Ciphertext = [.. wrapped.Ciphertext] };
        altered.Ciphertext[0] ^= 1;
        Should.Throw<CryptographicException>(() => SecretsBundleCrypto.Unwrap(altered, joining, tokenId));
    }

    [Fact]
    public async Task CLU_U_009_Without_a_successful_write_for_10_s_the_node_is_isolated()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        var node = new TestNode(cluster, clock);
        var quorum = new List<bool>();
        node.Membership.QuorumChanged += quorum.Add;
        await node.TickAsync(Ct);
        node.Membership.State.ShouldBe(NodeState.Active);

        cluster.Unavailable = true;
        await TestNodes.RunAsync(clock, [node], rounds: 4, TimeSpan.FromSeconds(2), Ct);
        node.Membership.HasQuorum.ShouldBeTrue(); // 8 s: a leader failover (≤ 7.5 s, ADR-001) does not isolate

        await TestNodes.RunAsync(clock, [node], rounds: 1, TimeSpan.FromSeconds(2), Ct);
        node.Membership.HasQuorum.ShouldBeFalse();
        node.Membership.State.ShouldBe(NodeState.Isolated);
        node.Membership.Members.Single(m => m.Id == node.Id).State.ShouldBe(NodeState.Isolated);
        quorum.ShouldBe([false]);
    }

    [Fact]
    public async Task CLU_U_010_Isolation_stops_all_owned_work()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        var node = new TestNode(cluster, clock);
        await TestNodes.RunAsync(clock, [node], rounds: 3, TimeSpan.FromSeconds(2), Ct);
        node.Ownership.OwnedPartitions.Count.ShouldBe(64);
        var singleton = await node.Gate.WaitUntilHeldAsync("scheduler", Ct);
        var lost = new List<OwnershipChange>();
        node.Ownership.Changed += lost.Add;

        cluster.Unavailable = true;
        await TestNodes.RunAsync(clock, [node], rounds: 5, TimeSpan.FromSeconds(2), Ct);

        node.Membership.HasQuorum.ShouldBeFalse();
        node.Ownership.OwnedPartitions.ShouldBeEmpty();
        node.Ownership.IsSingletonOwner("scheduler").ShouldBeFalse();
        singleton.IsCancellationRequested.ShouldBeTrue();
        lost.Count(c => !c.Gained).ShouldBe(65);

        // An isolated node acquires nothing, and its leases are still in the store: they expire for the others.
        await TestNodes.RunAsync(clock, [node], rounds: 2, TimeSpan.FromSeconds(2), Ct);
        node.Ownership.OwnedPartitions.ShouldBeEmpty();
    }

    [Fact]
    public async Task CLU_U_012_The_node_recovers_by_itself_when_writes_succeed_again()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        var node = new TestNode(cluster, clock);
        await TestNodes.RunAsync(clock, [node], rounds: 3, TimeSpan.FromSeconds(2), Ct);
        cluster.Unavailable = true;
        await TestNodes.RunAsync(clock, [node], rounds: 6, TimeSpan.FromSeconds(2), Ct);
        node.Membership.State.ShouldBe(NodeState.Isolated);
        var quorum = new List<bool>();
        node.Membership.QuorumChanged += quorum.Add;

        cluster.Unavailable = false;
        await TestNodes.RunAsync(clock, [node], rounds: 1, TimeSpan.FromSeconds(2), Ct);

        quorum.ShouldBe([true]);
        node.Membership.State.ShouldBe(NodeState.Active);
        node.Ownership.OwnedPartitions.Count.ShouldBe(64); // its own old leases are taken over with new tokens
    }

    [Fact]
    public async Task CLU_U_081_A_node_with_a_foreign_site_id_does_not_join()
    {
        var cluster = new TestCluster();
        var clock = new TestClock();
        var good = new TestNode(cluster, clock);
        var mismatched = new TestNode(cluster, clock, joinBlocked: () => "siteId");
        var foreign = new TestNode(cluster, clock, siteId: Guid.CreateVersion7());

        await TestNodes.RunAsync(clock, [good, mismatched], rounds: 4, TimeSpan.FromSeconds(2), Ct);
        (await foreign.Membership.HeartbeatAsync(Ct)).ShouldBeTrue();
        good.Sync();

        mismatched.Membership.BlockedReason.ShouldBe("siteId");
        mismatched.Membership.State.ShouldBe(NodeState.Joining);
        cluster.Members.Entries.ShouldNotContainKey(MembershipService.Key(mismatched.Id));
        mismatched.Ownership.OwnedPartitions.ShouldBeEmpty();
        good.Membership.Members.Select(m => m.Id).ShouldBe([good.Id]); // the other site's heartbeat is ignored
        good.Ownership.OwnedPartitions.Count.ShouldBe(64);
    }
}
