using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Watchpoint.Testing.Net;
using Xunit;
using HostState = Watchpoint.Integrations.Hosting.Contracts.HostState;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.IntegrationTests.Integrations;

/// <summary>A remote host that goes away and comes back, end to end (spec IHO §9, IHO-I-015).</summary>
[Trait("layer", "I")]
[Trait("spec", "IHO")]
public sealed class RemoteHostReturnTests(PostgresContainerFixture postgres)
{
    private static readonly TimeSpan _wait = TimeSpan.FromSeconds(90);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task IHO_I_015_A_connection_waiting_for_its_host_starts_when_the_host_is_back()
    {
        var port = TestPorts.Free();

        // The first retry is 5 minutes away, far longer than the test waits: only the host's return can start the connection.
        var settings = new Dictionary<string, string?>
        {
            ["Hosts:Remote:Urls:0"] = $"https://127.0.0.1:{port}",
            ["Hosts:Remote:PublicAddresses:0"] = $"https://localhost:{port}",
            ["Connections:InitialRestartBackoff"] = "PT5M",
            ["Connections:MaxRestartBackoff"] = "PT5M",
        };
        await using var node = await ConnectionNode.StartAsync(postgres, "iho-i015", new NodeOptions([], settings, null) { Https = true, Packages = [TickerPackage.Package()] }, Ct);
        var (hostId, data) = await RemoteHostProcess.PairAsync(node, "host-a", Ct);
        var folder = Directory.CreateDirectory(Path.Combine(node.Data, "ticker-i015")).FullName;
        ConnectionId connection;
        await using (var host = RemoteHostProcess.Run(data))
        {
            await HostAsync(node, hostId, h => h.State == HostState.Ready, "the remote host is ready");
            connection = await CreateTickerAsync(node, hostId, folder);
            await StateAsync(node, connection, s => s == ConnectionState.Connected, "connected through the remote host");
            await host.KillAsync();
        }

        await HostAsync(node, hostId, h => h.State != HostState.Ready, "the node sees the host gone");
        (await node.Connections.RestartAsync(connection, new ChangeContext(null, "test"), Ct)).IsSuccess.ShouldBeTrue();
        await StateAsync(node, connection, s => s == ConnectionState.Faulted && node.Connections.GetStatus(connection).Reason?.Key == "irt.connection.faulted",
            "the start without its host failed and waits");

        await using var again = RemoteHostProcess.Run(data);
        await StateAsync(node, connection, s => s == ConnectionState.Connected, "connected once its host is back");
        await HostAsync(node, hostId, h => h.Connections.Contains(connection), "the connector runs on the host");
    }

    private static async Task<ConnectionId> CreateTickerAsync(ConnectionNode node, Guid hostId, string folder)
    {
        using var http = node.Http();
        using var created = await http.PostAsJsonAsync("api/v1/connections", new JsonObject
        {
            ["name"] = TickerPackage.Id,
            ["packageId"] = TickerPackage.Id,
            ["serverType"] = TickerPackage.ServerType,
            ["settings"] = new JsonObject { ["folder"] = folder },
            ["locationId"] = node.Root.Value,
            ["autoImport"] = true,
            ["startNow"] = true,
            ["hostMode"] = "remote",
            ["hostId"] = hostId.ToString("D"),
            ["secrets"] = new JsonObject { ["password"] = "Ticker-Pa55word-2026" },
        }, Ct);
        var text = await created.Content.ReadAsStringAsync(Ct);
        created.IsSuccessStatusCode.ShouldBeTrue(text);
        return ConnectionId.From(Guid.Parse(JsonNode.Parse(text)!["id"]!.GetValue<string>()));
    }

    private static Task StateAsync(ConnectionNode node, ConnectionId id, Func<ConnectionState, bool> condition, string because) =>
        Eventually.UntilAsync(() => condition(node.Connections.GetStatus(id).State), _wait, because, ct: Ct);

    private static Task HostAsync(ConnectionNode node, Guid hostId, Func<HostInfo, bool> condition, string because) =>
        Eventually.UntilAsync(() => node.Services.GetRequiredService<IHostRegistry>().All.Any(h => h.Id.Value == hostId && condition(h)), _wait, because, ct: Ct);
}
