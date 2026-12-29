using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Connections;
using Shouldly;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.IntegrationTests.Api;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Watchpoint.Testing.Net;
using Xunit;

namespace Watchpoint.IntegrationTests.Host;

/// <summary>The whole service with devices that report, while the disk of its event log is full (spec HST §7.5, #868).</summary>
[Trait("layer", "I")]
[Trait("spec", "HST")]
[Collection(SerialHostProcesses.Name)]
public sealed class FullDiskHostTests(PostgresContainerFixture postgres)
{
    private static readonly TimeSpan _limit = TimeSpan.FromSeconds(120);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task HST_I_016_A_full_disk_is_shown_at_once_and_afterwards_the_journal_says_what_is_missing()
    {
        await using var node = new FullDiskNodeFixture(postgres);
        await node.InitializeAsync();
        await using var live = await LiveClient.StartAsync(node.BaseAddress, node.AdminToken, HttpTransportType.WebSockets, Ct);
        (await live.SubscribeAsync("system", "{}", "system", Ct)).Error.ShouldBeNull();
        using var admin = node.Client(node.AdminToken);
        (await ItemAsync(admin))["status"]!.GetValue<string>().ShouldBe("ok");

        var filler = Path.Combine(node.DataDirectory, "nats", "filler");
        Fill(filler);

        // The line on the screens and health come from memory: the log takes nothing.
        await Eventually.UntilAsync(() => Alert(live) == "eventLogFull", _limit, "every screen says it", ct: Ct);
        await Eventually.UntilAsync(async () => (await ItemAsync(admin))["message"]?["args"]?["count"]?.GetValue<long>() > 0, _limit, "reports that are not recorded are counted", ct: Ct);
        var item = await ItemAsync(admin);
        (item["status"]!.GetValue<string>(), item["message"]!["key"]!.GetValue<string>()).ShouldBe(("error", "health.messages.eventLogDiskFull"));

        // Room again: nobody restarts anything by hand.
        File.Delete(filler);
        await Eventually.UntilAsync(() => Alert(live) is null, _limit, "the line is gone", ct: Ct);
        JsonNode? lost = null;
        await Eventually.UntilAsync(async () => (lost = await FirstAsync(admin, "eventLog.notRecorded")) is not null, _limit * 2, "the journal says what is missing", ct: Ct);
        lost!.ToJsonString().ShouldContain("\"count\"");
        await Eventually.UntilAsync(async () => await FirstAsync(admin, "health.error") is not null, _limit, "alarm rules see the full disk", ct: Ct);
        await Eventually.UntilAsync(async () => (await ItemAsync(admin))["status"]!.GetValue<string>() == "ok", _limit, "health is good again", ct: Ct);
        node.Host.HasExited.ShouldBeFalse();
    }

    private static void Fill(string path)
    {
        var chunk = new byte[64 * 1024];
        using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 0);
        try
        {
            while (true)
            {
                file.Write(chunk);
            }
        }
        catch (IOException)
        {
            // Full.
        }
    }

    private static string? Alert(LiveClient live) =>
        (live.Deltas<SystemStateDto>("system") is { Count: > 0 } deltas ? deltas[^1].Item : live.SnapshotItems<SystemStateDto>("system")?.FirstOrDefault())?.ClusterAlert;

    private static async Task<JsonNode> ItemAsync(HttpClient admin)
    {
        var all = JsonNode.Parse(await admin.GetStringAsync("api/v1/health", Ct))!;
        return Items(all).Single(i => i["id"]!.GetValue<string>().StartsWith("log.disk.", StringComparison.Ordinal));
    }

    private static IEnumerable<JsonObject> Items(JsonNode? node) => node switch
    {
        JsonObject o when o["id"] is JsonValue && o["status"] is not null && o["category"] is not null => [o],
        JsonObject o => o.SelectMany(p => Items(p.Value)),
        JsonArray a => a.SelectMany(Items),
        _ => [],
    };

    private static async Task<JsonNode?> FirstAsync(HttpClient admin, string kind)
    {
        var now = TimeProvider.System.GetUtcNow();
        var path = $"api/v1/events?from={Uri.EscapeDataString(now.AddHours(-1).ToString("O"))}&to={Uri.EscapeDataString(now.AddMinutes(1).ToString("O"))}&category=system&kind={kind}&limit=10";
        return JsonNode.Parse(await admin.GetStringAsync(path, Ct))!["items"]!.AsArray().FirstOrDefault();
    }

    /// <summary>The node of the API tests with its own bundled server on a small disk, without a margin: it waits for room.</summary>
    private sealed class FullDiskNodeFixture(PostgresContainerFixture postgres) : LiveNodeFixture(postgres), IAsyncDisposable
    {
        private SmallDisk? _disk;

        private protected override async Task<HostProcess> StartHostAsync(Dictionary<string, JsonNode> sections, string data, CancellationToken ct)
        {
            _disk = SmallDisk.Create(Path.Combine(data, "nats"), 400);
            Directory.CreateDirectory(Path.Combine(data, "bin"));
            File.Copy(await NatsServerBinary.GetAsync(ct), Path.Combine(data, "bin", NatsServerBinary.FileName));
            sections["Nats"] = new JsonObject { ["Mode"] = "Bundled", ["Port"] = TestPorts.Free(), ["ClusterPort"] = TestPorts.Free(), ["DiskMarginMb"] = 0 };
            sections["Log"] = new JsonObject { ["AppendTimeout"] = "PT5S" };
            return HostProcess.Start("full", sections, null, data);
        }

        protected override ValueTask DisposeExtrasAsync()
        {
            _disk?.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
