using System.Security.Cryptography;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using Shouldly;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.IntegrationTests.Cluster;

/// <summary>The copies of the event log follow the servers that join the first node (spec CLU §4.3), with real servers.</summary>
[Trait("layer", "I")]
[Trait("spec", "CLU")]
public sealed class FirstNodeCopiesTests : FirstNodeTestBase
{
    [Fact]
    public async Task CLU_I_037_Whether_a_node_may_be_stopped_follows_the_copies_on_real_servers()
    {
        var a = await CreateAsync(0);
        await a.StartAsync(cluster: false);
        await FillAsync(a);
        await a.StopAsync();
        await a.StartAsync(cluster: true);
        a.Copies.Latest.ShouldBeNull("nothing was counted yet");
        (await StopsAsync(a, a)).ShouldBe([NodeStop.OneServer]);

        var (b, c) = (await CreateAsync(1, a), await CreateAsync(2, a));
        ClusterPeer[] all = [a.Peer, b.Peer, c.Peer];
        await a.Peers.ApplyAsync(all, Ct);
        b.Factory.WritePeers(all);
        c.Factory.WritePeers(all);
        await b.StartAsync(cluster: true);
        await Eventually.UntilAsync(async () => await a.Peers.CountServersAsync(Ct) == 2, TimeSpan.FromSeconds(30), "two count", ct: Ct);
        await UntilAsync(a, [a, b], [NodeStop.TwoServersStops, NodeStop.TwoServersDegraded], "two servers");

        // The third is there, the log still has its one copy on the first: the new one takes nothing with it.
        await c.StartAsync(cluster: true);
        await UntilAsync(a, [a, c], [NodeStop.CopiesIncomplete, null], "three servers, copies not raised");

        await Eventually.UntilAsync(async () => await a.Copies.RaiseAsync(Ct) && (await a.Copies.ReadAsync(Ct))?.Fewest == 3, TimeSpan.FromSeconds(60), "three copies", ct: Ct);
        await UntilAsync(a, [a, b, c], [null, null, null], "all copies complete");
        a.Copies.Latest!.Copies.ShouldContain(x => x.Name == "LOG history" && x.Complete.Count == 3, "the position of a durable consumer counts too");

        // One is down: a second one must not go, also while a stream that has its only copy there is out of reach.
        await a.Js.CreateStreamAsync(new StreamConfig("LONE", ["lone.>"]), Ct);
        var lone = (await a.InfoAsync("LONE")).Cluster!.Leader;
        var (down, kept) = lone == c.Peer.Server ? (c, a) : lone == b.Peer.Server ? (b, a) : (a, b);
        await down.StopAsync();
        await UntilAsync(kept, [kept], [NodeStop.NoMajority], "one server down");
        kept.Copies.Latest!.Copies.ShouldContain(x => x.Name == "LONE" && x.Complete.Count == 0, "it is listed, with no complete copy");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task CLU_I_038_The_event_log_gets_three_copies_with_the_third_server_and_loses_nothing(bool secondIsWitness, bool thirdIsWitness)
    {
        var a = await CreateAsync(0);
        await a.StartAsync(cluster: true);
        await a.Js.CreateStreamAsync(new StreamConfig("LOG", ["log.>"]) { AllowDirect = true }, Ct);
        using var over = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var writing = WriteAsync(a, over.Token);

        // As after a join: a node has the note, a witness has its part from the beginning.
        var (b, c) = (await CreateAsync(1, a), await CreateAsync(2, a));
        await JoinAsync(b, secondIsWitness, a);
        if (!secondIsWitness)
        {
            (await b.Peers.TakeLogAsync(Ct)).ShouldBeFalse("with two servers each would stop the other");
            (b.Factory.HoldsLog, await b.Peers.CountServersAsync(Ct), await a.Peers.CountServersAsync(Ct)).ShouldBe((false, 1, 1));
            (await StopsAsync(b, a, b)).ShouldBe([NodeStop.OneServer, null]);

            // The third goes as soon as the second has its part: the two go on, and it gets its own when it is back.
            await JoinAsync(c, thirdIsWitness, a, b);
            await Eventually.UntilAsync(() => TakeAsync(b), TimeSpan.FromSeconds(60), "the second has its part", ct: Ct);
            await c.StopAsync();
            await Eventually.UntilAsync(async () => await b.Peers.CountServersAsync(Ct) >= 2, TimeSpan.FromSeconds(30), "the second is in the majority", ct: Ct);
            await c.StartAsync(cluster: true);
        }
        else
        {
            await Eventually.UntilAsync(async () => await a.Peers.CountServersAsync(Ct) == 2, TimeSpan.FromSeconds(30), "the witness counts", ct: Ct);
            await JoinAsync(c, thirdIsWitness, a, b);
        }

        await Eventually.UntilAsync(async () => await TakeAsync(b) && await TakeAsync(c) && await a.Peers.CountServersAsync(Ct) == 3, TimeSpan.FromSeconds(60), "three servers", ct: Ct);
        await Eventually.UntilAsync(async () => await a.Copies.RaiseAsync(Ct) && (await a.Copies.ReadAsync(Ct))?.Fewest == 3, TimeSpan.FromSeconds(60), "three copies", ct: Ct);

        // What it once has it has at every start, also when nobody else is asked; and each server knows its own name, also when it leads.
        foreach (var node in new[] { b, c })
        {
            await node.StopAsync();
            await node.StartAsync(cluster: true);
            node.Factory.HoldsLog.ShouldBeTrue();
            await UntilAsync(a, [a, b, c], [null, null, null], "all copies complete");
        }

        await over.CancelAsync();
        var written = await writing;
        await a.StopAsync();
        await Eventually.UntilAsync(async () => (await b.Copies.ReadAsync(Ct))?.Copies is { Count: > 0 } copies && copies.All(x => x.Complete.Order().SequenceEqual(new[] { b.Peer.Server, c.Peer.Server }.Order())),
            TimeSpan.FromSeconds(60), "the others go on without the first, and both are named", ct: Ct);
        var recorded = new List<string>();
        for (var number = 1UL; number <= (ulong)(await b.InfoAsync("LOG")).State.LastSeq; number++)
        {
            recorded.Add((await (await b.Js.GetStreamAsync("LOG", cancellationToken: Ct)).GetDirectAsync<string>(new StreamMsgGetRequest { Seq = number }, cancellationToken: Ct)).Data!);
        }

        written.Count.ShouldBeGreaterThan(20);
        written.ShouldBeSubsetOf(recorded);
        recorded.ShouldBeUnique();
    }

    private static async Task JoinAsync(Node node, bool witness, params Node[] others)
    {
        var all = others.Append(node).Select(n => n.Peer).ToList();
        foreach (var other in others)
        {
            await other.Peers.ApplyAsync(all, Ct);
        }

        if (!witness)
        {
            Directory.CreateDirectory(node.Factory.StorePath);
            await File.WriteAllTextAsync(node.Factory.WithoutLogPath, string.Empty, Ct);
        }

        node.Factory.WritePeers(all);
        await node.StartAsync(cluster: true);
    }

    /// <summary>As every node does it every 10 s.</summary>
    private static async Task<bool> TakeAsync(Node node)
    {
        try
        {
            return await node.Peers.TakeLogAsync(Ct);
        }
        catch (Exception ex) when (ex is NatsException or TimeoutException)
        {
            return false;
        }
    }

    /// <summary>Writes without a pause.</summary>
    /// <returns>What was acknowledged.</returns>
    private static async Task<List<string>> WriteAsync(Node node, CancellationToken over)
    {
        var written = new List<string>();
        for (var i = 0; !over.IsCancellationRequested; i++)
        {
            try
            {
                (await node.Js.PublishAsync("log.x", "record " + i, cancellationToken: Ct)).EnsureSuccess();
                written.Add("record " + i);
                await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, Ct);
            }
            catch (Exception ex) when (ex is NatsException)
            {
                // Not acknowledged: nobody was told that it is recorded.
            }
        }

        return written;
    }

    private static async Task<string?[]> StopsAsync(Node asked, params Node[] nodes)
    {
        var copies = await asked.Copies.ReadAsync(Ct);
        asked.Copies.Latest.ShouldBe(copies, "what was read is kept");
        return [.. nodes.Select(n => NodeStop.Of(copies, n.Peer.Id).Reason)];
    }

    private static Task UntilAsync(Node asked, Node[] nodes, string?[] reasons, string what) =>
        Eventually.UntilAsync(async () => (await StopsAsync(asked, nodes)).SequenceEqual(reasons), TimeSpan.FromSeconds(60), what, ct: Ct);
}
