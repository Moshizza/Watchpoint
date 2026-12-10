using System.Globalization;
using System.Net.Http.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;

namespace Watchpoint.Testing.Containers;

/// <summary>
/// A Toxiproxy server (<see cref="ContainerImages.Toxiproxy"/>) in front of ports of this machine, to cut and restore the
/// network between a client and a server of the test (spec IHO-I-011). The container reaches this machine through
/// Testcontainers' exposed host ports (<c>host.testcontainers.internal</c>), so the servers may listen on the loopback
/// address only. Not shared: each test starts and disposes its own.
/// </summary>
public sealed class ToxiproxyFixture : IAsyncDisposable
{
    /// <summary>The first port of the container that proxies listen on (one per proxy, in creation order).</summary>
    private const int FirstProxyPort = 8666;

    /// <summary>The number of proxies one fixture can hold.</summary>
    private const int MaxProxies = 8;

    private const int ApiPort = 8474;
    private readonly IContainer _container;
    private readonly HttpClient _api;
    private readonly HashSet<int> _exposed;
    private int _proxies;

    private ToxiproxyFixture(IContainer container, IReadOnlyCollection<int> exposed)
    {
        _container = container;
        _exposed = [.. exposed];
        _api = new HttpClient
        {
            BaseAddress = new Uri($"http://{container.Hostname}:{container.GetMappedPublicPort(ApiPort).ToString(CultureInfo.InvariantCulture)}/"),
        };
    }

    /// <summary>Gets the host name of the proxies' listening ports, as seen from this machine.</summary>
    public string Hostname => _container.Hostname;

    /// <summary>Starts a Toxiproxy server that can reach the given ports of this machine. Skips or fails the test when Docker is missing.</summary>
    /// <param name="hostPorts">The ports of this machine the proxies will forward to; they need not be listening yet.</param>
    /// <param name="options">The fixture options; the defaults when <see langword="null"/>.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The started fixture; the caller disposes it.</returns>
    public static async Task<ToxiproxyFixture> StartAsync(IReadOnlyCollection<int> hostPorts, ContainerFixtureOptions? options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(hostPorts);
        DockerAvailability.Ensure(options ?? new ContainerFixtureOptions());
        // Before the container is built: containers created afterwards resolve host.testcontainers.internal.
        await TestcontainersSettings.ExposeHostPortsAsync([.. hostPorts.Select(p => checked((ushort)p))], ct).ConfigureAwait(false);
        var builder = new ContainerBuilder(ContainerImages.Toxiproxy)
            .WithPortBinding(ApiPort, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(ApiPort).ForPath("/version")));
        for (var i = 0; i < MaxProxies; i++)
        {
            builder = builder.WithPortBinding(FirstProxyPort + i, true);
        }

        var container = builder.Build();
        await container.StartAsync(ct).ConfigureAwait(false);
        return new ToxiproxyFixture(container, hostPorts);
    }

    /// <summary>Creates an enabled proxy to a port of this machine given to <see cref="StartAsync"/>.</summary>
    /// <param name="name">The proxy's name (unique in the fixture).</param>
    /// <param name="hostPort">The port of this machine it forwards to.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The proxy.</returns>
    public async Task<Proxy> CreateProxyAsync(string name, int hostPort, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (!_exposed.Contains(hostPort))
        {
            throw new ArgumentException($"Port {hostPort} was not given to StartAsync.", nameof(hostPort));
        }

        var index = Interlocked.Increment(ref _proxies) - 1;
        if (index >= MaxProxies)
        {
            throw new InvalidOperationException($"A fixture holds at most {MaxProxies} proxies.");
        }

        var listen = FirstProxyPort + index;
        using var created = await _api.PostAsJsonAsync("proxies", new Dictionary<string, object>
        {
            ["name"] = name,
            ["listen"] = "0.0.0.0:" + listen.ToString(CultureInfo.InvariantCulture),
            ["upstream"] = "host.testcontainers.internal:" + hostPort.ToString(CultureInfo.InvariantCulture),
            ["enabled"] = true,
        }, ct).ConfigureAwait(false);
        created.EnsureSuccessStatusCode();
        return new Proxy(this, name, _container.GetMappedPublicPort(listen));
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        _api.Dispose();
        await _container.DisposeAsync().ConfigureAwait(false);
    }

    private async Task SetEnabledAsync(string name, bool enabled, CancellationToken ct)
    {
        using var updated = await _api.PostAsJsonAsync("proxies/" + Uri.EscapeDataString(name), new Dictionary<string, object> { ["enabled"] = enabled }, ct)
            .ConfigureAwait(false);
        updated.EnsureSuccessStatusCode();
    }

    /// <summary>A proxy of the fixture.</summary>
    public sealed class Proxy
    {
        private readonly ToxiproxyFixture _owner;

        internal Proxy(ToxiproxyFixture owner, string name, int port)
        {
            _owner = owner;
            Name = name;
            Port = port;
        }

        /// <summary>Gets the proxy's name.</summary>
        public string Name { get; }

        /// <summary>Gets the port of <see cref="Hostname"/> clients connect to.</summary>
        public int Port { get; }

        /// <summary>Gets the host name clients connect to.</summary>
        public string Hostname => _owner.Hostname;

        /// <summary>Cuts the network: open connections are closed and new ones refused until <see cref="RestoreAsync"/>.</summary>
        /// <param name="ct">The cancellation token.</param>
        /// <returns>A task completing when the proxy is disabled.</returns>
        public Task CutAsync(CancellationToken ct) => _owner.SetEnabledAsync(Name, false, ct);

        /// <summary>Restores the network after <see cref="CutAsync"/>.</summary>
        /// <param name="ct">The cancellation token.</param>
        /// <returns>A task completing when the proxy listens again.</returns>
        public Task RestoreAsync(CancellationToken ct) => _owner.SetEnabledAsync(Name, true, ct);
    }
}
