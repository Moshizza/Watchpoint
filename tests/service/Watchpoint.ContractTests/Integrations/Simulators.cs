using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Integration.Simulator.Engine;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Registry.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Wpsim;
using Xunit;

namespace Watchpoint.ContractTests.Integrations;

/// <summary>Simulator connections for the contract tests: embedded ones and a <c>wpsim</c> remote simulator in this process.</summary>
internal static class Simulators
{
    /// <summary>The first door of a simulated site.</summary>
    public const string Door = "door-0001";

    /// <summary>The connector's own project source: the shared test output holds the <c>manifest.json</c> of whichever
    /// connector was copied last.</summary>
    public static string ContentSource => Path.Combine(ContractNode.RepositoryRoot(), "src", "integrations", "Watchpoint.Integration.Simulator");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static Task<ConnectionId> ConnectRemoteAsync(ContractNode node, Wpsim sim) =>
        ConnectAsync(node, $$"""{ "mode": "remote", "url": "{{sim.SocketUrl}}" }""");

    /// <summary>Creates a simulator connection with <paramref name="settingsJson"/>, waits until it is connected and its inventory imported.</summary>
    public static async Task<ConnectionId> ConnectAsync(ContractNode node, string settingsJson)
    {
        using var settings = JsonDocument.Parse(settingsJson);
        var manager = node.Get<IConnectionManager>();
        var created = await manager.CreateAsync(new NewConnection(LocalizedName.Of("Simulator " + Guid.NewGuid().ToString("N")[..6]), PackageId.FromTrusted("watchpoint.integration.simulator"), null,
            "sim.server", settings.RootElement.Clone(), new Dictionary<string, string>(), node.Get<IRegistryReader>().Root(), AutoImport: true, StartNow: true), Builders.Context, Ct);
        created.IsSuccess.ShouldBeTrue(created.IsSuccess ? null : created.Error.Code.Value + " " + created.Error.DeveloperDetail);
        await Eventually.UntilAsync(() => manager.GetStatus(created.Value).State == ConnectionState.Connected, TestTimeouts.Container,
            "the simulator connected", ct: Ct);
        var reconciled = await manager.DescribeAndReconcileAsync(created.Value, Ct);
        reconciled.IsSuccess.ShouldBeTrue(reconciled.IsSuccess ? null : reconciled.Error.Code.Value + " " + reconciled.Error.DeveloperDetail);
        await Eventually.UntilAsync(() => node.Get<IRegistryReader>().GetServersOfConnection(created.Value).Count > 0, TestTimeouts.Container, "imported", ct: Ct);
        return created.Value;
    }

    /// <summary>The device <paramref name="nativeId"/> (the first door by default) of a simulator connection.</summary>
    public static DeviceId DoorId(ContractNode node, ConnectionId connection, string nativeId = Door)
    {
        var registry = node.Get<IRegistryReader>();
        return registry.GetServersOfConnection(connection)
            .Select(s => registry.FindDeviceByNativeId(s.Id, nativeId))
            .First(d => d.IsSuccess).Value.Id;
    }

    /// <summary>A <c>wpsim</c> remote simulator in this process, on a free loopback port.</summary>
    internal sealed class Wpsim : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly HttpClient _http;

        private Wpsim(WebApplication app, Uri address)
        {
            _app = app;
            _http = new HttpClient { BaseAddress = address };
            SocketUrl = new UriBuilder(address) { Scheme = "ws", Path = "/sim" }.Uri.ToString();
        }

        public string SocketUrl { get; }

        public static async Task<Wpsim> StartAsync(SimulatorSettings settings)
        {
            var app = WpsimApp.Build(0, settings);
            await app.StartAsync(Ct);
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            return new Wpsim(app, new Uri(address));
        }

        public async Task PostAsync(string path, string? json = null)
        {
            using var content = json is null ? null : new StringContent(json, System.Text.Encoding.UTF8, "application/json");
            using var response = await _http.PostAsync(new Uri(path, UriKind.Relative), content, Ct);
            response.EnsureSuccessStatusCode();
        }

        public Task InjectEventAsync(string device, string path) => PostAsync("/control/inject", $$"""{ "device": "{{device}}", "event": "{{path}}" }""");

        /// <summary>How many messages of a type, e.g. <c>command</c>, the simulator got.</summary>
        public async Task<int> ReceivedAsync(string type) =>
            JsonDocument.Parse(await _http.GetStringAsync(new Uri("/control/stats", UriKind.Relative), Ct)).RootElement.TryGetProperty(type, out var count) ? count.GetInt32() : 0;

        public Task FailuresAsync(string command, string mode) =>
            PostAsync("/control/failures", $$"""[ { "command": "{{command}}", "mode": "{{mode}}", "probability": 1.0 } ]""");

        public async ValueTask DisposeAsync()
        {
            _http.Dispose();
            await _app.StopAsync(CancellationToken.None);
            await _app.DisposeAsync();
        }
    }
}
