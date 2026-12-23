using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.IntegrationTests.Integrations;

/// <summary>What the remote host tests share: the node, connections on a remote host, and reading what reached the log.</summary>
public abstract class RemoteHostTests(PostgresContainerFixture postgres)
{
    private protected const int StateChanged = 1820; // IntegrationLog.ConnectionStateChanged
    private protected const int FailedOver = 1898; // IntegrationLog.ConnectionFailedOver
    private protected const int SessionOpened = 1961; // HostingLog.RemoteSession
    private protected const int LinkLost = 1962; // HostingLog.RemoteLinkLost

    private protected static readonly TimeSpan _wait = TimeSpan.FromSeconds(90);
    private protected static readonly UserId _admin = UserId.From(Guid.CreateVersion7());

    private protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    private protected Task<ConnectionNode> StartAsync(string name, string listen, string publicAddress, Dictionary<string, string?>? settings = null)
    {
        var all = new Dictionary<string, string?>(settings ?? [])
        {
            ["Hosts:Remote:Urls:0"] = listen,
            ["Hosts:Remote:PublicAddresses:0"] = publicAddress,
        };
        return ConnectionNode.StartAsync(postgres, name, new NodeOptions([], all, null) { Https = true, Packages = [TickerPackage.Package()] }, Ct);
    }

    private protected static string TickerFolder(ConnectionNode node, string name) => Directory.CreateDirectory(Path.Combine(node.Data, "ticker-" + name)).FullName;

    private protected static Task<ConnectionId> TickerAsync(ConnectionNode node, Guid hostId, string folder) =>
        CreateAsync(node, TickerPackage.Id, TickerPackage.ServerType, new { folder }, hostId, new JsonObject { ["password"] = "Ticker-Pa55word-2026" });

    /// <summary>As <see cref="TickerAsync"/>, without waiting for the connection to be connected.</summary>
    private protected static Task<ConnectionId> CreateTickerAsync(ConnectionNode node, Guid hostId, string folder) =>
        PostAsync(node, TickerPackage.Id, TickerPackage.ServerType, new { folder }, hostId, new JsonObject { ["password"] = "Ticker-Pa55word-2026" });

    private protected static async Task<ConnectionId> CreateAsync(ConnectionNode node, string packageId, string serverType, object settings, Guid hostId,
        JsonObject? secrets = null)
    {
        var id = await PostAsync(node, packageId, serverType, settings, hostId, secrets);
        await StateAsync(node, id, ConnectionState.Connected, "connected through the remote host");
        return id;
    }

    private protected static Task StateAsync(ConnectionNode node, ConnectionId id, ConnectionState state, string because) =>
        Eventually.UntilAsync(() => node.Connections.GetStatus(id).State == state, _wait, because, ct: Ct);

    private protected static async Task SetBackupAsync(ConnectionNode node, Guid host, Guid backup) =>
        (await node.Services.GetRequiredService<IHostRegistry>().UpdateAsync(HostId.From(host),
            new HostUpdate(null, null) { ChangesBackupHost = true, BackupHost = HostId.From(backup) }, null, _admin, Ct)).IsSuccess.ShouldBeTrue();

    private protected static async Task<ConnectionId> PostAsync(ConnectionNode node, string packageId, string serverType, object settings, Guid hostId, JsonObject? secrets)
    {
        using var http = node.Http();
        using var created = await http.PostAsJsonAsync("api/v1/connections", new JsonObject
        {
            ["name"] = packageId,
            ["packageId"] = packageId,
            ["serverType"] = serverType,
            ["settings"] = JsonSerializer.SerializeToNode(settings),
            ["locationId"] = node.Root.Value,
            ["autoImport"] = true,
            ["startNow"] = true,
            ["hostMode"] = "remote",
            ["hostId"] = hostId.ToString("D"),
            ["secrets"] = secrets,
        }, Ct);
        var text = await created.Content.ReadAsStringAsync(Ct);
        created.StatusCode.ShouldBe(HttpStatusCode.Created, text);
        return ConnectionId.From(Guid.Parse(JsonNode.Parse(text)!["id"]!.GetValue<string>()));
    }

    private protected static async Task<DeviceId> DoorAsync(ConnectionNode node) =>
        (await Eventually.UntilAsync(() => Devices(node, "ac.door") is [_] door ? door : null, _wait, "the ticker's door is imported", ct: Ct))[0];

    private protected static List<DeviceId> Devices(ConnectionNode node, string type) =>
        [.. node.Registry.QueryDevices(new DeviceQuery(), new PageRequest(PageRequest.MaxLimit)).Items.Where(d => d.Type.Id.Value == type).Select(d => d.Id)];

    /// <summary>The ticker's events in the log: their numbers (from the source time) and replay flags, by number.</summary>
    private protected static async Task<List<(long Number, bool Replayed)>> EventsAsync(ConnectionNode node, DeviceId door) =>
        [.. (await node.ReadLogAsync(Ct))
            .Where(r => r.Envelope.Kind == RecordKinds.Event && r.Envelope.Dev == door)
            .Select(r => ((long)(r.Envelope.Src!.Value - DateTimeOffset.UnixEpoch).TotalSeconds,
                r.Envelope.Body.TryGetProperty("replayed", out var flag) && flag.GetBoolean()))
            .OrderBy(e => e.Item1)];

    private protected static async Task<List<long>> Numbers(ConnectionNode node, DeviceId door) => [.. (await EventsAsync(node, door)).Select(e => e.Number)];

    private protected static Task<HostInfo> HostAsync(ConnectionNode node, Guid hostId, Func<HostInfo, bool> condition, string because) =>
        Eventually.UntilAsync(() => Host(node, hostId) is { } host && condition(host) ? host : null, _wait, because, ct: Ct);

    private protected static HostInfo? Host(ConnectionNode node, Guid hostId) =>
        node.Services.GetRequiredService<IHostRegistry>().All.FirstOrDefault(h => h.Id.Value == hostId);

    private protected static async Task PollAsync(Func<Task<bool>> condition, string because)
    {
        var started = TimeProvider.System.GetTimestamp();
        while (!await condition())
        {
            if (TimeProvider.System.GetElapsedTime(started) > _wait)
            {
                throw new TimeoutException(because);
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), TimeProvider.System, Ct);
        }
    }

    /// <summary>
    /// What happened to the hosts and connections, in order, and where they are now: which step of a failover is missing (link
    /// lost, moved to the backup, started there, connected) shows here, as none of them is a warning.
    /// </summary>
    private protected static string Trail(ConnectionNode node) => string.Join(Environment.NewLine,
    [
        .. node.Logs.Entries.Where(e => e.EventId is SessionOpened or LinkLost or StateChanged or FailedOver)
            .TakeLast(60)
            .Select(e => string.Create(CultureInfo.InvariantCulture, $"{e.At:HH:mm:ss.fff} {e.EventId} {e.RenderedMessage}")),
        .. node.Services.GetRequiredService<IHostRegistry>().All
            .Select(h => $"Now: host {h.Id.Value:D} ({h.Name.Default}) {h.State}, connections [{string.Join(", ", h.Connections.Select(c => c.Value.ToString("D")))}]"),
    ]);

    /// <summary>Runs the test body; a failure carries the node's warnings, its hosts' and connections' history and the host programs' output.</summary>
    private protected static async Task Diagnosed(ConnectionNode node, IReadOnlyList<RemoteHostProcess> hosts, Func<Task> body)
    {
        try
        {
            await body();
        }
        catch (Exception ex) when (ex is ShouldAssertException or TimeoutException or Watchpoint.Testing.TestAssertionException)
        {
            var output = string.Join(Environment.NewLine, hosts.Select((h, i) => $"Host {i.ToString(CultureInfo.InvariantCulture)} ({(h.HasExited ? "exited" : "running")}):"
                + Environment.NewLine + h.Output));
            throw new InvalidOperationException(ex.Message + Environment.NewLine + "Node problems:" + Environment.NewLine + node.Problems()
                + Environment.NewLine + "Hosts and connections:" + Environment.NewLine + Trail(node) + Environment.NewLine + output, ex);
        }
    }
}
