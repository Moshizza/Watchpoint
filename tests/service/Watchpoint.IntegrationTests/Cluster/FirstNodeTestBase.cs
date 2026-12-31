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
using Watchpoint.Testing.Logging;
using Watchpoint.Testing.Net;
using Xunit;

namespace Watchpoint.IntegrationTests.Cluster;

/// <summary>Single nodes that become the first one of a cluster, with the start of the host and real servers, and what their event log holds.</summary>
public abstract class FirstNodeTestBase : IAsyncDisposable
{
    private protected readonly string _folder = Path.Combine(Path.GetTempPath(), "wp-first-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6)));
    private protected readonly ServiceProvider _meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
    private protected readonly LogCollector _logs = new();
    private protected readonly List<Node> _nodes = [];

    private protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        foreach (var node in _nodes)
        {
            await node.StopAsync();
        }

        await _meters.DisposeAsync();
        _logs.Dispose();
        Directory.Delete(_folder, recursive: true);
        GC.SuppressFinalize(this);
    }

    private protected string WhyNot() => string.Join("; ", _logs.Entries.Where(e => e.EventId is 1166 or 1172 or 1173).Select(e => e.RenderedMessage + " " + e.Exception));

    /// <summary>Records with holes, a front that is gone, a consumer in the middle, a bucket, and a stream with nothing in it.</summary>
    private protected static async Task FillAsync(Node node)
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

    private protected static async Task<Seen> ReadAsync(Node node)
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

    private protected async Task<Node> CreateAsync(int i, Node? first = null)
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

    private protected sealed record Seen(long Created, long Records, ulong First, ulong Last, ulong Acknowledged, ulong Delivered, long MaxBytes, string Hash, string Value, ulong Revision);

    /// <summary>A node as the host starts its event log; everything is new at each start.</summary>
    private protected sealed class Node(NodeSettings settings, NodePaths paths, BootstrapSecretStore bootstrap, SiteCertificateService certificates, LogCollector logs) : IAsyncDisposable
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

    private protected sealed class Notifier : ISystemdNotifier
    {
        public List<string> Sent { get; } = [];

        public bool IsEnabled => true;

        public void Notify(ServiceState state) => Sent.Add(state.ToString());
    }
}
