using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting.Systemd;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using NATS.Client.KeyValueStore;
using Shouldly;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Host.Nats;
using Watchpoint.Hosting;
using Watchpoint.Hosting.Supervision;
using Watchpoint.IntegrationTests.Host;
using Watchpoint.Kernel.Time;
using Watchpoint.Secrets.Contracts;
using Watchpoint.Secrets.Internal;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Logging;
using Watchpoint.Testing.Net;
using Xunit;

namespace Watchpoint.IntegrationTests.Cluster;

/// <summary>A single node becomes the first one of a cluster and keeps its event log (spec CLU §4.3), with the start of the host and real servers.</summary>
[Trait("layer", "I")]
[Trait("spec", "CLU")]
public sealed class FirstNodeTests : IAsyncDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "wp-first-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6)));
    private readonly ServiceProvider _meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
    private readonly LogCollector _logs = new();
    private readonly List<Node> _nodes = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        foreach (var node in _nodes)
        {
            await node.StopAsync();
        }

        await _meters.DisposeAsync();
        _logs.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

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

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task CLU_I_024_A_start_that_is_cut_off_between_the_renames_is_finished(int done)
    {
        var (a, before) = await CutOffAsync(done);

        await a.StartAsync(cluster: true);
        (await ReadAsync(a)).ShouldBe(before);
        _logs.WithEventId(1162).ShouldHaveSingleItem("copied once");
        a.First.OldLogBytes.ShouldNotBeNull();
        (await a.Peers.CountServersAsync(Ct)).ShouldBe(1);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(4, false)]
    [InlineData(2, true)]
    public async Task CLU_I_024_A_start_that_is_cut_off_goes_back_when_the_node_founds_no_cluster_any_more(int done, bool routes)
    {
        var (a, before) = await CutOffAsync(done);
        a.Settings.Nats.Routes = routes ? [$"nats-route://127.0.0.1:{TestPorts.Free()}"] : [];
        if (routes)
        {
            // It is to join another cluster: alone its server does not begin, but the log of before is in its place.
            await Should.ThrowAsync<TimeoutException>(() => a.StartAsync(cluster: true));
            await a.StopAsync();
            a.Settings.Nats.Routes = [];
        }

        await a.StartAsync(cluster: false);
        (await ReadAsync(a)).ShouldBe(before);
        a.Factory.ChecksPeers.ShouldBeFalse();
        _logs.WithEventId(1174).ShouldHaveSingleItem();
        Directory.GetDirectories(a.Factory.StorePath).Select(Path.GetFileName).ShouldBe(["store"]);
        (await a.Js.PublishAsync("log.between", "x", cancellationToken: Ct)).EnsureSuccess();
        await a.StopAsync();

        // Enabled again: copied again, with the record of in between.
        await a.StartAsync(cluster: true);
        (await ReadAsync(a)).ShouldBe(before with { Last = before.Last + 1, Records = before.Records + 1 });
        a.Factory.ChecksPeers.ShouldBeTrue();
    }

    /// <summary>A node that was cut off after 0, 1 or 2 renames, or (4) after it wrote itself down as the only known node.</summary>
    private async Task<(Node Node, Seen Before)> CutOffAsync(int done)
    {
        var a = await CreateAsync(0);
        await a.StartAsync(cluster: false);
        await FillAsync(a);
        var before = await ReadAsync(a);
        await a.StopAsync();
        await a.StartAsync(cluster: true);
        a.First.Problem.ShouldBeNull(WhyNot());
        await a.StopAsync();

        var nats = a.Factory.StorePath;
        var state = Path.Combine(nats, "first-node.json");
        await File.WriteAllTextAsync(state, (await File.ReadAllTextAsync(state, Ct)).Replace("\"phase\":1", "\"phase\":0", StringComparison.Ordinal), Ct);
        if (done < 4)
        {
            File.Delete(a.Factory.PeersPath);
        }

        if (done < 3)
        {
            Directory.Move(Path.Combine(nats, "store"), Path.Combine(nats, "store-new"));
        }

        if (done < 2)
        {
            Directory.Move(Path.Combine(nats, "store-single"), Path.Combine(nats, "store"));
        }

        return (a, before);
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

    private string WhyNot() => string.Join("; ", _logs.Entries.Where(e => e.EventId is 1166 or 1172 or 1173).Select(e => e.RenderedMessage + " " + e.Exception));

    /// <summary>Records with holes, a front that is gone, a consumer in the middle, a bucket, and a stream with nothing in it.</summary>
    private static async Task FillAsync(Node node)
    {
        // The size of the real log: more than the server may reserve after the copy, when the disk holds both.
        await node.Js.CreateStreamAsync(new StreamConfig("LOG", ["log.>"]) { MaxBytes = 9L << 30, MaxAge = TimeSpan.FromDays(7), AllowDirect = true }, Ct);
        await node.Js.CreateStreamAsync(new StreamConfig("EMPTY", ["empty.>"]), Ct);
        for (var i = 0; i < 3000; i++)
        {
            (await node.Js.PublishAsync("log." + (i % 7), new string((char)('a' + (i % 26)), 900), cancellationToken: Ct)).EnsureSuccess();
        }

        var stream = await node.Js.GetStreamAsync("LOG", cancellationToken: Ct);
        await stream.PurgeAsync(new StreamPurgeRequest { Seq = 100 }, Ct);
        foreach (var hole in new ulong[] { 500, 501, 2000 })
        {
            (await stream.DeleteMessageAsync(new StreamMsgDeleteRequest { Seq = hole }, Ct)).Success.ShouldBeTrue();
        }

        var consumer = await node.Js.CreateOrUpdateConsumerAsync("LOG", new ConsumerConfig("history"), Ct);
        await node.Js.CreateOrUpdateConsumerAsync("LOG", new ConsumerConfig("unused"), Ct);
        await node.Js.CreateOrUpdateConsumerAsync("LOG", new ConsumerConfig("from-now-on") { DeliverPolicy = ConsumerConfigDeliverPolicy.New }, Ct);
        await node.Js.CreateOrUpdateConsumerAsync("EMPTY", new ConsumerConfig("nothing-to-read"), Ct);
        await foreach (var message in consumer.FetchAsync<string>(new NatsJSFetchOpts { MaxMsgs = 700 }, cancellationToken: Ct))
        {
            await message.AckAsync(new AckOpts { DoubleAck = true }, Ct);
        }

        var bucket = await new NatsKVContext(node.Js).CreateStoreAsync("wp_things", Ct);
        await bucket.PutAsync("one", "1", cancellationToken: Ct);
        await bucket.PutAsync("one", "2", cancellationToken: Ct);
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

    private static async Task<Seen> ReadAsync(Node node)
    {
        var log = await node.InfoAsync("LOG");
        var consumer = (await node.Js.GetConsumerAsync("LOG", "history", Ct)).Info;
        var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var sequence in new ulong[] { 100, 499, 502, 1999, 2001, 3000 })
        {
            hash.AppendData((await (await node.Js.GetStreamAsync("LOG", cancellationToken: Ct)).GetDirectAsync<byte[]>(new StreamMsgGetRequest { Seq = sequence }, cancellationToken: Ct)).Data!);
        }

        var one = await (await new NatsKVContext(node.Js).GetStoreAsync("wp_things", Ct)).GetEntryAsync<string>("one", cancellationToken: Ct);
        (await node.InfoAsync("EMPTY")).State.Messages.ShouldBe(0);
        return new Seen(node.Moved(log.Created.UtcTicks), log.State.Messages, log.State.FirstSeq, log.State.LastSeq, consumer.AckFloor.StreamSeq, consumer.Delivered.StreamSeq,
            log.Config.MaxBytes, Convert.ToHexStringLower(hash.GetHashAndReset()), one.Value!, one.Revision);
    }

    private async Task<Node> CreateAsync(int i, Node? first = null)
    {
        var data = Path.Combine(_folder, "n" + i);
        var bin = Path.Combine(_folder, "bin");
        Directory.CreateDirectory(bin);
        if (!File.Exists(Path.Combine(bin, NatsServerBinary.FileName)))
        {
            File.Copy(await NatsServerBinary.GetAsync(Ct), Path.Combine(bin, NatsServerBinary.FileName));
        }

        var settings = new NodeSettings { Node = { Id = Guid.CreateVersion7(), Name = "node-" + i }, Site = { Id = Guid.Parse("01937b5e-8c00-7000-8000-0000000000aa") } };
        (settings.Nats.Port, settings.Nats.ClusterPort) = (TestPorts.Free(), TestPorts.Free());
        var options = new SecretsOptions { DataDirectory = data, NodeId = settings.Node.Id.ToString(), SiteName = "Test", MasterKeyProvider = FileMasterKeyProvider.ProviderName };
        var keys = new MasterKeyAccessor(options, _ => null, NullLogger<MasterKeyAccessor>.Instance);
        var bootstrap = new BootstrapSecretStore(options, keys, NullLogger<BootstrapSecretStore>.Instance);
        var certificates = new SiteCertificateService(options, bootstrap, new SecretsMetrics(_meters.GetRequiredService<IMeterFactory>()), TimeProvider.System,
            NullLogger<SiteCertificateService>.Instance);
        if (first is not null)
        {
            // As after a join: the same CA, and a route to the first node.
            settings.Nats.Routes = [$"nats-route://127.0.0.1:{first.Settings.Nats.ClusterPort}"];
            using var ca = first.Bootstrap.Read(SiteCertificateService.CaKeyName).Value;
            ca.Use(k => bootstrap.Write(SiteCertificateService.CaKeyName, k)).IsSuccess.ShouldBeTrue();
            Directory.CreateDirectory(options.CertificatesDirectory);
            File.Copy(first.Certificates.CaPath, certificates.CaPath);
        }

        certificates.Initialize();
        var node = new Node(settings, new NodePaths(data, Path.Combine(data, "logs"), Path.Combine(data, "integrations"), bin), bootstrap, certificates, _logs);
        _nodes.Add(node);
        return node;
    }

    private sealed record Seen(long Created, long Records, ulong First, ulong Last, ulong Acknowledged, ulong Delivered, long MaxBytes, string Hash, string Value, ulong Revision);

    /// <summary>A node as the host starts its event log; everything is new at each start.</summary>
    private sealed class Node(NodeSettings settings, NodePaths paths, BootstrapSecretStore bootstrap, SiteCertificateService certificates, LogCollector logs) : IAsyncDisposable
    {
        private Supervisor? _supervisor;
        private NatsConnection? _connection;
        private EventLogDiskGuard? _guard;
        private long? _was;

        public long Free { get; set; } = 40L << 30;

        public NodeSettings Settings => settings;

        public BootstrapSecretStore Bootstrap => bootstrap;

        public SiteCertificateService Certificates => certificates;

        public Notifier Systemd { get; } = new();

        public NatsProcessSpecFactory Factory { get; private set; } = new(settings, paths, null, certificates);

        public FirstNodeConversion First { get; private set; } = null!;

        public NatsPeers Peers { get; private set; } = null!;

        public EventLogCopiesService Copies { get; private set; } = null!;

        public NatsJSContext Js { get; private set; } = null!;

        public ClusterPeer Peer => new(settings.Node.Id, settings.Node.Name, Factory.OwnKey(), Factory.ServerName);

        public async Task<StreamInfo> InfoAsync(string stream) => (await Js.GetStreamAsync(stream, cancellationToken: Ct)).Info;

        /// <summary>The creation time as positions know it.</summary>
        public long Moved(long now) => _was is null ? (_was = now).Value : First.IsSameStream("LOG", _was.Value, now) ? _was.Value : now;

        public async Task StartAsync(bool cluster)
        {
            var enabled = new ClusterSettings { Enabled = cluster };
            Factory = new NatsProcessSpecFactory(settings, paths, _ => Free, certificates, enabled);
            _supervisor = new Supervisor(new SupervisorOptions { RunDirectory = Path.Combine(paths.Data, "run") }, NullLoggerFactory.Instance);
            First = new FirstNodeConversion(Factory, settings, _supervisor, Systemd, TimeProvider.System, new LoggerFactory([logs]).CreateLogger<FirstNodeConversion>());
            Peers = new NatsPeers(Factory, settings, _supervisor);
            Copies = new EventLogCopiesService(Factory, settings, Peers, enabled, new ConfigurationBuilder().Build(), new AlwaysHeldLeaseGate(), TimeProvider.System,
                NullLogger<EventLogCopiesService>.Instance);
            settings.Nats.DiskMarginMb = 0;
            _guard = new EventLogDiskGuard(new EventLogDisk(Factory, settings, _supervisor, TimeProvider.System), TimeProvider.System, NullLogger<EventLogDiskGuard>.Instance);
            await new BundledNatsStartupTask(_supervisor, Factory, First, _guard, TimeProvider.System, NullLogger<BundledNatsStartupTask>.Instance).ExecuteAsync(Ct);
            _connection = new NatsConnection(NatsOpts.Default with { Url = Factory.Endpoint().Url, AuthOpts = NatsClientCheck.AuthOf(Factory.Endpoint()) });
            Js = new NatsJSContext(_connection);
        }

        public ValueTask DisposeAsync() => new(StopAsync());

        public async Task StopAsync()
        {
            if (_connection is not null)
            {
                await _connection.DisposeAsync();
                _connection = null;
            }

            if (_supervisor is not null)
            {
                // As at the end of the host: a server that is killed has not written the positions of its consumers yet.
                await _supervisor.StopAllAsync(CancellationToken.None);
                await _supervisor.DisposeAsync();
                _supervisor = null;
            }

            Copies?.Dispose();
            _guard?.Dispose();
        }
    }

    private sealed class Notifier : ISystemdNotifier
    {
        public List<string> Sent { get; } = [];

        public bool IsEnabled => true;

        public void Notify(ServiceState state) => Sent.Add(state.ToString());
    }
}
