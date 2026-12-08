using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Watchpoint.Integration.Abstractions;
using Watchpoint.Integration.Testing.Fakes;
using Watchpoint.IntegrationHost;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Integrations.Hosting.Internal.Isolated;
using Watchpoint.Integrations.Hosting.Internal.Protocol;
using Watchpoint.Integrations.HostProtocol;

namespace Watchpoint.Integrations.Hosting.Tests.Harness;

/// <summary>What a launched host is given (IHO §3): its id, the node's endpoint and the one-time token.</summary>
internal sealed record HostLaunch(string HostId, string Endpoint, string Token)
{
    /// <summary>Gets the limits and build the host was started with.</summary>
    public HostStart Start { get; init; } = HostStart.Default;

    /// <summary>Gets the lines a fake host "writes on stderr" (its <see cref="IHostProcess.StderrTail"/>).</summary>
    public ConcurrentQueue<string> Stderr { get; } = new();
}

/// <summary>
/// A node's host link server on a real local endpoint (Unix socket or pipe) with hosts that run inside the test process: by
/// default a real <see cref="HostSession"/> whose connectors come from <see cref="ConnectorFactory"/>, or any fake host.
/// </summary>
internal sealed class HostHarness : IAsyncDisposable
{
    private readonly HostLinkServer _server;
    private readonly bool _fakeHosts;

    public HostHarness(Func<Initialize, IConnector?>? connectorFactory = null, HostingOptions? options = null, TimeProvider? time = null,
        Func<HostLaunch, CancellationToken, Task<int>>? host = null, IHostLauncher? launcher = null, IEnumerable<IHostObserver>? observers = null)
    {
        Options = options ?? new HostingOptions { ReadyTimeout = TimeSpan.FromSeconds(10), ShutdownGrace = TimeSpan.FromSeconds(2) };
        Time = time ?? TimeProvider.System;
        ConnectorFactory = connectorFactory;
        Endpoint = new HostLinkEndpoint(OperatingSystem.IsWindows()
            ? $"wp-iho-test-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6))}"
            : Path.Combine(Path.GetTempPath(), $"wp-iho-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6))}.sock"));
        _fakeHosts = host is not null;
        Launcher = new InProcessLauncher(host ?? RunHostSessionAsync);
        Manager = new IsolatedHostManager(Options, launcher ?? Launcher, Endpoint, Time, Loggers, observers);
        _server = new HostLinkServer(Manager, Endpoint, Loggers);
    }

    public HostingOptions Options { get; }

    public TimeProvider Time { get; }

    public ILoggerFactory Loggers { get; } = NullLoggerFactory.Instance;

    public HostLinkEndpoint Endpoint { get; }

    public InProcessLauncher Launcher { get; }

    public IsolatedHostManager Manager { get; }

    /// <summary>Gets or sets how the in-process host creates connectors (instead of loading packages).</summary>
    public Func<Initialize, IConnector?>? ConnectorFactory { get; set; }

    /// <summary>Gets the host sessions started, in order.</summary>
    public ConcurrentQueue<HostSession> Sessions { get; } = new();

    /// <summary>Gets the options of the in-process host sessions.</summary>
    public Func<HostLaunch, HostOptions> HostOptionsOf { get; set; } = launch => new HostOptions { HostId = launch.HostId, Endpoint = launch.Endpoint, SessionToken = launch.Token };

    public static async Task<HostHarness> StartAsync(Func<Initialize, IConnector?>? connectorFactory = null, HostingOptions? options = null, TimeProvider? time = null,
        Func<HostLaunch, CancellationToken, Task<int>>? host = null, IHostLauncher? launcher = null, IEnumerable<IHostObserver>? observers = null)
    {
        var harness = new HostHarness(connectorFactory, options, time, host, launcher, observers);
        await harness._server.StartAsync(CancellationToken.None);
        return harness;
    }

    /// <summary>Creates a node-side connector (the proxy) for a connection.</summary>
    public RemoteConnector Connector(IsolatedConnectorSpec? spec = null) => (RemoteConnector)Manager.CreateConnector(spec ?? Spec());

    /// <summary>A spec of a connection of <c>vendor.test@1.0.0</c>.</summary>
    public static IsolatedConnectorSpec Spec(Guid? connection = null, string package = "vendor.test", JsonElement? settings = null, IReadOnlyList<string>? secretFields = null) =>
        new(connection ?? Guid.NewGuid(), package, "1.0.0", "/nonexistent", "Vendor.Test::Vendor.Test.Connector", settings ?? JsonSerializer.SerializeToElement(new { }),
            secretFields ?? [], new HashSet<string>(StringComparer.Ordinal));

    /// <summary>A node-side context with fake services.</summary>
    public static TestConnectorContext Context(JsonElement? settings = null, IReadOnlyDictionary<string, string>? secrets = null, FakeTimeProvider? time = null) =>
        new(settings ?? JsonSerializer.SerializeToElement(new { }), time ?? new FakeTimeProvider(DateTimeOffset.UtcNow), secrets);

    /// <summary>Stops the host link server as the service does when it stops (hosts are shut down first).</summary>
    public Task StopServerAsync(CancellationToken ct) => _server.StopAsync(ct);

    /// <summary>Opens a raw host link call (a fake host speaking the protocol by hand).</summary>
    public RawHostLink Open() => new(HostLinkChannel.Create(Endpoint.Address));

    public async ValueTask DisposeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        if (_fakeHosts)
        {
            // Fake hosts do not answer Shutdown.
            Launcher.Dispose();
        }

        await _server.StopAsync(timeout.Token);
        await _server.DisposeAsync();
        Launcher.Dispose();
    }

    private async Task<int> RunHostSessionAsync(HostLaunch launch, CancellationToken ct)
    {
        await using var session = new HostSession(HostOptionsOf(launch), Time, Loggers) { ConnectorFactory = init => ConnectorFactory?.Invoke(init) };
        Sessions.Enqueue(session);
        return await session.RunAsync(token => HostLinkChannel.Open(launch.Endpoint, token), ct);
    }
}

/// <summary>Runs hosts as tasks of the test process.</summary>
internal sealed class InProcessLauncher(Func<HostLaunch, CancellationToken, Task<int>> run) : IHostLauncher, IDisposable
{
    private readonly ConcurrentQueue<InProcessHost> _hosts = new();

    public IReadOnlyCollection<InProcessHost> Hosts => _hosts;

    public ConcurrentQueue<HostLaunch> Launches { get; } = new();

    public IHostProcess Launch(string hostId, string endpoint, string token, HostStart start)
    {
        var launch = new HostLaunch(hostId, endpoint, token) { Start = start };
        Launches.Enqueue(launch);
        var host = new InProcessHost(launch, run);
        _hosts.Enqueue(host);
        return host;
    }

    public void Dispose()
    {
        foreach (var host in _hosts)
        {
            host.Kill();
        }
    }
}

/// <summary>A host running as a task; killing it cancels the task (the link drops).</summary>
internal sealed class InProcessHost : IHostProcess
{
    private readonly CancellationTokenSource _kill = new();

    public InProcessHost(HostLaunch launch, Func<HostLaunch, CancellationToken, Task<int>> run)
    {
        Launch = launch;
        Exited = Task.Run(async () =>
        {
            try
            {
                return await run(launch, _kill.Token);
            }
            catch (OperationCanceledException)
            {
                return -1;
            }
            catch (Grpc.Core.RpcException)
            {
                return -1;
            }
        });
    }

    public HostLaunch Launch { get; }

    public Task<int> Exited { get; }

    public IReadOnlyList<string> StderrTail => [.. Launch.Stderr];

    /// <summary>Gets whether the node killed the host.</summary>
    public bool Killed { get; private set; }

    public void Kill()
    {
        Killed = true;
        _kill.Cancel();
    }

    public void Dispose()
    {
        // The task ends by itself once killed; the token source stays valid for it.
    }
}

/// <summary>A host link call driven by the test (fake host).</summary>
internal sealed class RawHostLink : IDisposable
{
    private readonly Grpc.Net.Client.GrpcChannel _channel;
    private readonly Grpc.Core.AsyncDuplexStreamingCall<HostToNode, NodeToHost> _call;
    private ulong _seq;

    public RawHostLink(Grpc.Net.Client.GrpcChannel channel)
    {
        _channel = channel;
        _call = new HostLink.HostLinkClient(channel).Session();
    }

    public Task SendAsync(HostToNode message)
    {
        message.Seq = ++_seq;
        return _call.RequestStream.WriteAsync(message);
    }

    public Task SendHelloAsync(HostLaunch launch, uint min = 1, uint max = 1, string? token = null) =>
        SendAsync(new HostToNode
        {
            Hello = new Hello { HostId = launch.HostId, SessionToken = token ?? launch.Token, MinProtocol = min, MaxProtocol = max, Kind = HostKind.Isolated, HostVersion = "test" },
        });

    /// <summary>The next message from the node, or <see langword="null"/> when the node ended the call.</summary>
    public async Task<NodeToHost?> ReadAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            return await _call.ResponseStream.MoveNext(timeout.Token) ? _call.ResponseStream.Current : null;
        }
        catch (Grpc.Core.RpcException)
        {
            return null;
        }
    }

    /// <summary>Reads until a message matches.</summary>
    public async Task<NodeToHost> ReadUntilAsync(Func<NodeToHost, bool> match, CancellationToken ct)
    {
        while (await ReadAsync(ct) is { } message)
        {
            if (match(message))
            {
                return message;
            }
        }

        throw new InvalidOperationException("The node ended the call.");
    }

    public void Dispose()
    {
        _call.Dispose();
        _channel.Dispose();
    }
}
