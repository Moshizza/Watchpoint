using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using Shouldly;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Host.Nats;
using Watchpoint.Hosting;
using Watchpoint.Hosting.Supervision;
using Watchpoint.IntegrationTests.Host;
using Watchpoint.Secrets.Contracts;
using Watchpoint.Secrets.Internal;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Net;
using Xunit;

namespace Watchpoint.IntegrationTests.Cluster;

/// <summary>The event log servers of a cluster let in the known nodes only (spec CLU §4.2), with the configuration the host writes and real servers.</summary>
[Trait("layer", "I")]
[Trait("spec", "CLU")]
public sealed class KnownNodesTests : IAsyncDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "wp-known-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6)));
    private readonly ServiceProvider _meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
    private readonly List<Node> _nodes = [];
    private readonly int[] _ports = [.. Enumerable.Range(0, 10).Select(_ => TestPorts.Free())];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        foreach (var node in _nodes)
        {
            await node.StopAsync();
        }

        await _meters.DisposeAsync();
        Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public async Task CLU_I_022_A_node_is_let_in_and_shut_out_without_a_restart_and_a_foreign_certificate_of_the_site_never()
    {
        var binary = await NatsServerBinary.GetAsync(Ct);
        var (a, b, c, d) = (Create(0, binary), Create(1, binary), Create(2, binary), Create(3, binary));
        Node[] three = [a, b, c];
        foreach (var node in three)
        {
            node.Factory.WritePeers([.. three.Select(n => n.Peer)]);
            node.Start();
        }

        await AnsweringAsync(a, a, b, c);

        // A cluster forms with two servers, and counts the third one a moment later.
        await Eventually.UntilAsync(async () => await a.Peers.CountServersAsync(Ct) == 3, TimeSpan.FromSeconds(30), "three count at first", ct: Ct);
        await using var client = new NatsConnection(NatsOpts.Default with { Url = a.Factory.Endpoint().Url, AuthOpts = NatsClientCheck.AuthOf(a.Factory.Endpoint()) });
        var js = new NatsJSContext(client);
        await js.CreateStreamAsync(new StreamConfig("KEPT", ["kept.>"]) { NumReplicas = 3 }, Ct);
        (await js.PublishAsync("kept.1", "x", cancellationToken: Ct)).EnsureSuccess();

        // A certificate of the site CA is not enough: a remote integration host has one.
        var stranger = Create(4, binary);
        stranger.Factory.WritePeers([.. three.Select(n => n.Peer), stranger.Peer]);
        stranger.Start();
        await Task.Delay(TimeSpan.FromSeconds(4), TimeProvider.System, Ct);
        (await a.Peers.ServersAnsweringAsync(Ct)).ShouldBe(three.Select(n => n.Name), ignoreOrder: true);
        await stranger.StopAsync();

        // A fourth node, while the others run.
        var pids = three.Select(n => n.Pid).ToList();
        foreach (var node in three)
        {
            await node.Peers.ApplyAsync([.. three.Select(n => n.Peer), d.Peer], Ct);
        }

        d.Factory.WritePeers([.. three.Select(n => n.Peer), d.Peer]);
        d.Start();
        await AnsweringAsync(a, a, b, c, d);
        await Eventually.UntilAsync(async () => await b.Peers.CountServersAsync(Ct) == 4, TimeSpan.FromSeconds(30), "four count", ct: Ct);

        // What a server refuses is not left behind for its next start.
        var config = await File.ReadAllTextAsync(a.Factory.ConfigPath, Ct);
        a.Settings.Nats.ClusterPort++;
        (await Should.ThrowAsync<InvalidOperationException>(() => a.Peers.ApplyAsync([.. three.Select(n => n.Peer)], Ct))).Message.ShouldContain("refused");
        (await File.ReadAllTextAsync(a.Factory.ConfigPath, Ct)).ShouldBe(config);
        a.Peers.Known.Count.ShouldBe(4);
        a.Settings.Nats.ClusterPort--;

        // A renewed certificate is shown without a restart; the list is the same.
        var shown = await ShownAsync(a);
        await a.Peers.ApplyAsync(a.Peers.Known, Ct);
        (await ShownAsync(a)).ShouldBe(shown);
        File.Delete(a.Certificates.LinkPath);
        await a.Peers.ApplyAsync(a.Peers.Known, Ct);
        var renewed = await ShownAsync(a);
        renewed.ShouldNotBe(shown);
        renewed.ShouldBe(X509Certificate2.CreateFromPem(a.Certificates.GetNodeLink().Certificate).Thumbprint);
        await AnsweringAsync(b, a, b, c, d);

        // Its server is gone; then it is out, also of the majority, and stays out when it comes back.
        await d.StopAsync();
        foreach (var node in three)
        {
            await node.Peers.ApplyAsync([.. three.Select(n => n.Peer)], Ct);
        }

        (await a.Peers.CountServersAsync(Ct)).ShouldBe(4, "it still counts");
        await Eventually.UntilAsync(async () => await a.Peers.RemoveServerAsync(d.Name, Ct), TimeSpan.FromSeconds(30), "removed", ct: Ct);
        await Eventually.UntilAsync(async () => await a.Peers.CountServersAsync(Ct) == 3, TimeSpan.FromSeconds(30), "three count", ct: Ct);
        d.Start();
        await Task.Delay(TimeSpan.FromSeconds(4), TimeProvider.System, Ct);
        (await a.Peers.ServersAnsweringAsync(Ct)).ShouldBe(three.Select(n => n.Name), ignoreOrder: true);
        (await b.Peers.CountServersAsync(Ct)).ShouldBe(3);

        three.Select(n => n.Pid).ShouldBe(pids, "nobody was restarted");
        (await js.GetStreamAsync("KEPT", cancellationToken: Ct)).Info.State.Messages.ShouldBe(1);
    }

    /// <summary>The certificate a server shows on its port for routes.</summary>
    private static async Task<string> ShownAsync(Node node)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", node.Settings.Nats.ClusterPort, Ct);
        string? thumbprint = null;
        await using var tls = new SslStream(tcp.GetStream(), false, (_, certificate, _, _) =>
        {
            thumbprint = certificate?.GetCertHashString();
            return false; // Only looked at: nothing is sent.
        });
        try
        {
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "127.0.0.1" }, Ct);
        }
        catch (Exception ex) when (ex is IOException or AuthenticationException)
        {
            // As wanted.
        }

        return thumbprint.ShouldNotBeNull("no certificate was shown");
    }

    private static Task AnsweringAsync(Node from, params Node[] nodes) => Eventually.UntilAsync(
        async () => await from.Peers.ServersAnsweringAsync(Ct) is { } names && names.SetEquals(nodes.Select(n => n.Name)), TimeSpan.FromSeconds(60), "servers answer", ct: Ct);

    private Node Create(int i, string binary)
    {
        var data = Path.Combine(_folder, "n" + i);
        var bin = Path.Combine(_folder, "bin");
        Directory.CreateDirectory(bin);
        if (!File.Exists(Path.Combine(bin, NatsServerBinary.FileName)))
        {
            File.Copy(binary, Path.Combine(bin, NatsServerBinary.FileName));
        }

        var settings = new NodeSettings { Node = { Id = Guid.CreateVersion7(), Name = "node-" + i }, Site = { Id = Guid.Parse("01937b5e-8c00-7000-8000-0000000000aa") } };
        settings.Nats.Port = _ports[2 * i];
        settings.Nats.ClusterPort = _ports[(2 * i) + 1];
        settings.Nats.Routes = [.. Enumerable.Range(0, 3).Where(n => n != i).Select(n => $"nats-route://127.0.0.1:{_ports[(2 * n) + 1]}")];
        var options = new SecretsOptions { DataDirectory = data, NodeId = settings.Node.Id.ToString(), SiteName = "Test", MasterKeyProvider = FileMasterKeyProvider.ProviderName };
        var keys = new MasterKeyAccessor(options, _ => null, NullLogger<MasterKeyAccessor>.Instance);
        var bootstrap = new BootstrapSecretStore(options, keys, NullLogger<BootstrapSecretStore>.Instance);
        var certificates = new SiteCertificateService(options, bootstrap, new SecretsMetrics(_meters.GetRequiredService<IMeterFactory>()), TimeProvider.System,
            NullLogger<SiteCertificateService>.Instance);
        if (_nodes.FirstOrDefault() is { } first)
        {
            // As after a join: the same CA.
            using var ca = first.Bootstrap.Read(SiteCertificateService.CaKeyName).Value;
            ca.Use(k => bootstrap.Write(SiteCertificateService.CaKeyName, k)).IsSuccess.ShouldBeTrue();
            Directory.CreateDirectory(options.CertificatesDirectory);
            File.Copy(first.Certificates.CaPath, certificates.CaPath);
        }

        certificates.Initialize();
        var factory = new NatsProcessSpecFactory(settings, new NodePaths(data, Path.Combine(data, "logs"), Path.Combine(data, "integrations"), bin), certificates: certificates);
        var node = new Node(settings, factory, bootstrap, certificates);
        _nodes.Add(node);
        return node;
    }

    private sealed class Node(NodeSettings settings, NatsProcessSpecFactory factory, BootstrapSecretStore bootstrap, SiteCertificateService certificates)
    {
        private Process? _process;

        public NodeSettings Settings => settings;

        public NatsProcessSpecFactory Factory => factory;

        public BootstrapSecretStore Bootstrap => bootstrap;

        public SiteCertificateService Certificates => certificates;

        public NatsPeers Peers { get; } = new(factory, settings, new Supervisor(new SupervisorOptions { RunDirectory = Path.Combine(factory.StorePath, "run") }, NullLoggerFactory.Instance));

        public string Name => factory.ServerName;

        public int Pid => _process!.Id;

        public ClusterPeer Peer => new(settings.Node.Id, settings.Node.Name, factory.OwnKey(), factory.ServerName);

        public void Start()
        {
            var spec = factory.Create();
            var start = new ProcessStartInfo(spec.Executable) { UseShellExecute = false, RedirectStandardError = true };
            foreach (var argument in spec.Arguments)
            {
                start.ArgumentList.Add(argument);
            }

            _process = Process.Start(start)!;
            _process.ErrorDataReceived += (_, _) => { };
            _process.BeginErrorReadLine();
        }

        public async Task StopAsync()
        {
            if (_process is { HasExited: false })
            {
                _process.Kill();
                await _process.WaitForExitAsync(CancellationToken.None);
            }

            _process?.Dispose();
            _process = null;
        }
    }
}
