using System.Security.Cryptography;
using NATS.Client.Core;
using NATS.Client.JetStream;
using Shouldly;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Host.Nats;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.IntegrationTests.Cluster;

/// <summary>A single node becomes the first one of a cluster and keeps its event log (spec CLU §4.3), with the start of the host and real servers.</summary>
[Trait("layer", "I")]
[Trait("spec", "CLU")]
public sealed class FirstNodeLogTests : FirstNodeTestBase
{
    [Fact]
    public async Task CLU_I_027_The_event_log_of_a_single_node_goes_on_in_the_cluster_it_founds()
    {
        var a = await CreateAsync(0);
        await a.StartAsync(cluster: false);
        await FillAsync(a);
        var before = await ReadAsync(a);
        await a.StopAsync();

        // What a start left behind that was cut off in the middle of the copy.
        Directory.CreateDirectory(Path.Combine(a.Factory.StorePath, "store-new", "jetstream", "half"));

        await a.StartAsync(cluster: true);
        (await ReadAsync(a)).ShouldBe(before);
        a.First.Problem.ShouldBeNull(WhyNot());
        a.First.OldLogBytes!.Value.ShouldBeGreaterThan(0);
        a.Systemd.Sent.ShouldContain(s => s.StartsWith("EXTEND_TIMEOUT_USEC=", StringComparison.Ordinal));
        (await a.Peers.CountServersAsync(Ct)).ShouldBe(1);
        (await a.Copies.CountAsync(Ct)).ShouldBe(1);

        // The same stream for whoever keeps a position in it, and only this one.
        var (was, now) = (before.Created, (await a.InfoAsync("LOG")).Created.UtcTicks);
        now.ShouldNotBe(was);
        a.First.IsSameStream("LOG", was, now).ShouldBeTrue();
        a.First.IsSameStream("LOG", was, now + 1).ShouldBeFalse();
        a.First.IsSameStream("OTHER", was, now).ShouldBeFalse();
        (await a.Js.PublishAsync("log.new", "x", cancellationToken: Ct)).EnsureSuccess();

        // It starts alone again: the copy is not made twice, and the log of before goes.
        await a.StopAsync();
        await a.StartAsync(cluster: true);
        (await a.InfoAsync("LOG")).Created.UtcTicks.ShouldBe(now, "positions are held against it");
        (await a.InfoAsync("LOG")).State.LastSeq.ShouldBe(before.Last + 1);
        a.First.OldLogBytes.ShouldBeNull();
        Directory.Exists(Path.Combine(a.Factory.StorePath, "store-single")).ShouldBeFalse();
        _logs.WithEventId(1164).ShouldHaveSingleItem();
        _logs.WithEventId(1168).ShouldHaveSingleItem();
        (await a.Copies.ReadAsync(Ct)).ShouldNotBeNull().Fewest.ShouldBe(1);

        // Two more servers: with two nothing changes, with three every stream and bucket gets three copies.
        var (b, c) = (await CreateAsync(1, a), await CreateAsync(2, a));
        ClusterPeer[] all = [a.Peer, b.Peer, c.Peer];
        await a.Peers.ApplyAsync(all, Ct);
        b.Factory.WritePeers(all);
        c.Factory.WritePeers(all);
        await b.StartAsync(cluster: true);
        await Eventually.UntilAsync(async () => await a.Peers.CountServersAsync(Ct) == 2, TimeSpan.FromSeconds(30), "two count", ct: Ct);
        (await a.Copies.RaiseAsync(Ct)).ShouldBeTrue();
        (await a.InfoAsync("LOG")).Config.NumReplicas.ShouldBe(1);
        await c.StartAsync(cluster: true);
        await Eventually.UntilAsync(async () => await a.Copies.RaiseAsync(Ct) && (await a.Copies.ReadAsync(Ct))?.Fewest == 3, TimeSpan.FromSeconds(60), "three copies", ct: Ct);

        // The first one is gone: nothing is lost, and nobody lowers the copies.
        await a.StopAsync();
        var expected = before with { Created = now, Last = before.Last + 1, Records = before.Records + 1 };
        await Eventually.UntilAsync(async () => await ReadOrNullAsync(b) is not null, TimeSpan.FromSeconds(30), "the others answer", ct: Ct);
        (await ReadAsync(b)).ShouldBe(expected);
        (await b.Copies.RaiseAsync(Ct)).ShouldBeTrue();
        (await b.InfoAsync("LOG")).Config.NumReplicas.ShouldBe(3);
    }

    [Fact]
    public async Task CLU_I_025_Without_room_or_when_the_copy_fails_the_node_goes_on_alone_with_its_log()
    {
        var a = await CreateAsync(0);
        await a.StartAsync(cluster: false);
        await FillAsync(a);
        var before = await ReadAsync(a);
        await a.StopAsync();

        a.Free = 100_000_000;
        await a.StartAsync(cluster: true);
        (await ReadAsync(a)).ShouldBe(before);
        a.First.Problem.ShouldNotBeNull().NeededBytes!.Value.ShouldBeGreaterThan(a.Free);
        a.First.Problem!.FreeBytes.ShouldBe(a.Free);
        _logs.WithEventId(1165).ShouldHaveSingleItem();
        a.Factory.ChecksPeers.ShouldBeFalse();
        (await a.Copies.CountAsync(Ct)).ShouldBe(1);
        await a.StopAsync();

        // Something is in the way of the renames.
        a.Free = long.MaxValue;
        var single = Path.Combine(a.Factory.StorePath, "store-single");
        await File.WriteAllTextAsync(single, "x", Ct);
        await a.StartAsync(cluster: true);
        (await ReadAsync(a)).ShouldBe(before);
        a.First.Problem.ShouldBe(new FirstNodeProblem(null, null));
        _logs.WithEventId(1166).ShouldHaveSingleItem();
        Directory.Exists(Path.Combine(a.Factory.StorePath, "store-new")).ShouldBeFalse();
        await a.StopAsync();

        // Another host is at it.
        File.Delete(single);
        await using (new FileStream(Path.Combine(a.Factory.StorePath, "first-node.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            await Should.ThrowAsync<IOException>(() => a.StartAsync(cluster: true));
        }

        await a.StopAsync();
        await a.StartAsync(cluster: true);
        (await ReadAsync(a)).ShouldBe(before);
        a.First.Problem.ShouldBeNull(WhyNot());
        a.Factory.ChecksPeers.ShouldBeTrue();
    }

    private static async Task<Seen?> ReadOrNullAsync(Node node)
    {
        try
        {
            return await ReadAsync(node);
        }
        catch (Exception ex) when (ex is NatsException)
        {
            return null;
        }
    }
}
