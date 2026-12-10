using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Xunit;

namespace Watchpoint.Testing.Containers;

/// <summary>
/// A Toxiproxy server (<see cref="ContainerImages.Toxiproxy"/>) between a client and a server of this machine, to cut and
/// restore the network between them (spec IHO-I-011). The container uses the host's network (Linux only; skipped
/// elsewhere): its API and its proxies listen on the loopback address and reach servers listening there directly, with no
/// port forwarding in between that could itself drop or keep connections. Not shared: each test starts and disposes its own.
/// </summary>
public sealed class ToxiproxyFixture : IAsyncDisposable
{
    private readonly IContainer _container;
    private readonly HttpClient _api;

    private ToxiproxyFixture(IContainer container, int apiPort)
    {
        _container = container;
        _api = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{apiPort.ToString(CultureInfo.InvariantCulture)}/") };
    }

    /// <summary>Starts a Toxiproxy server. Skips the test when Docker is missing or the machine is not Linux (host network).</summary>
    /// <param name="options">The fixture options; the defaults when <see langword="null"/>.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The started fixture; the caller disposes it.</returns>
    public static async Task<ToxiproxyFixture> StartAsync(ContainerFixtureOptions? options, CancellationToken ct)
    {
        DockerAvailability.Ensure(options ?? new ContainerFixtureOptions());
        if (!OperatingSystem.IsLinux())
        {
            Assert.Skip("Toxiproxy uses the host's network: Linux only");
        }

        var apiPort = FreePort();
        var container = new ContainerBuilder(ContainerImages.Toxiproxy)
            .WithCreateParameterModifier(p => (p.HostConfig ??= new Docker.DotNet.Models.HostConfig()).NetworkMode = "host")
            .WithCommand("-host=127.0.0.1", "-port=" + apiPort.ToString(CultureInfo.InvariantCulture))
            .Build();
        await container.StartAsync(ct).ConfigureAwait(false);
        var fixture = new ToxiproxyFixture(container, apiPort);
        try
        {
            await fixture.WaitReadyAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            await fixture.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        return fixture;
    }

    /// <summary>A free TCP port of the loopback address (to be listened on soon after; another process could take it meanwhile).</summary>
    /// <returns>The port.</returns>
    public static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>Creates an enabled proxy on a free loopback port to a loopback port of this machine.</summary>
    /// <param name="name">The proxy's name (unique in the fixture).</param>
    /// <param name="upstreamPort">The port it forwards to; it need not be listening yet.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The proxy.</returns>
    public async Task<Proxy> CreateProxyAsync(string name, int upstreamPort, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        var port = FreePort();
        using var created = await _api.PostAsJsonAsync("proxies", new Dictionary<string, object>
        {
            ["name"] = name,
            ["listen"] = "127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture),
            ["upstream"] = "127.0.0.1:" + upstreamPort.ToString(CultureInfo.InvariantCulture),
            ["enabled"] = true,
        }, ct).ConfigureAwait(false);
        created.EnsureSuccessStatusCode();
        return new Proxy(this, name, port);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        _api.Dispose();
        await _container.DisposeAsync().ConfigureAwait(false);
    }

    private async Task WaitReadyAsync(CancellationToken ct)
    {
        var started = TimeProvider.System.GetTimestamp();
        while (true)
        {
            try
            {
                using var version = await _api.GetAsync("version", ct).ConfigureAwait(false);
                if (version.IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch (HttpRequestException) when (TimeProvider.System.GetElapsedTime(started) < TimeSpan.FromSeconds(30))
            {
                // Not listening yet.
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), TimeProvider.System, ct).ConfigureAwait(false);
        }
    }

    private async Task SetEnabledAsync(string name, bool enabled, CancellationToken ct)
    {
        using var updated = await _api.PostAsJsonAsync("proxies/" + Uri.EscapeDataString(name), new Dictionary<string, object> { ["enabled"] = enabled }, ct)
            .ConfigureAwait(false);
        updated.EnsureSuccessStatusCode();
    }

    /// <summary>A proxy of the fixture, listening on <c>127.0.0.1:</c><see cref="Port"/>.</summary>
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

        /// <summary>Gets the loopback port clients connect to.</summary>
        public int Port { get; }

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
