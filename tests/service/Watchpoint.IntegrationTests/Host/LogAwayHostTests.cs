using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Connections;
using Shouldly;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.IntegrationTests.Api;
using Watchpoint.IntegrationTests.Pipeline;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.IntegrationTests.Host;

/// <summary>The whole service while its event log does not answer (spec HST §7.5, #1014).</summary>
[Trait("layer", "I")]
[Trait("spec", "HST")]
[Collection(SerialHostProcesses.Name)]
public sealed class LogAwayHostTests(PostgresContainerFixture postgres)
{
    /// <summary>Nobody writes (HST §7.5): 2 s own mark + 5 s until the next + 15 s silent + 1 s the line = 23 s, and 10 s for a busy runner.</summary>
    private static readonly TimeSpan _known = TimeSpan.FromSeconds(2 + 5 + 15 + 1 + 10);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task HST_I_019_The_line_on_the_screens_stays_as_long_as_the_log_is_away()
    {
        await using var node = new LogAwayNodeFixture(postgres);
        await node.InitializeAsync();
        await using var live = await LiveClient.StartAsync(node.BaseAddress, node.AdminToken, HttpTransportType.WebSockets, Ct);
        (await live.SubscribeAsync("system", "{}", "system", Ct)).Error.ShouldBeNull();
        Alert(live).ShouldBeNull();

        node.Log.Stall();
        var away = Stopwatch.StartNew();
        await Eventually.UntilAsync(() => Alert(live) == "eventLogNotWriting", _known, "every screen says it", ct: Ct);
        TestContext.Current.TestOutputHelper!.WriteLine($"The line came after {away.Elapsed.TotalSeconds:F1} s");

        // An append gives up after 30 s (Log:AppendTimeout), and two minutes after the last one the line went although the log was still away (#1014).
        while (away.Elapsed < TimeSpan.FromSeconds(30 + 120 + 15))
        {
            Alert(live).ShouldBe("eventLogNotWriting", $"the log is away since {away.Elapsed}");
            await Task.Delay(TimeSpan.FromSeconds(1), TimeProvider.System, Ct);
        }

        node.Log.Resume();
        away.Restart();
        await Eventually.UntilAsync(() => Alert(live) is null, TestTimeouts.Container, "the log takes records again", ct: Ct);
        TestContext.Current.TestOutputHelper!.WriteLine($"The line went after {away.Elapsed.TotalSeconds:F1} s");

        // Gone instead of silent: every connection is refused.
        away.Restart();
        await node.LogGoneAsync();
        await Eventually.UntilAsync(() => Alert(live) == "eventLogNotWriting", _known, "every screen says it again", ct: Ct);
        TestContext.Current.TestOutputHelper!.WriteLine($"Gone: the line came after {away.Elapsed.TotalSeconds:F1} s");
    }

    private static string? Alert(LiveClient live) =>
        (live.Deltas<SystemStateDto>("system") is { Count: > 0 } deltas ? deltas[^1].Item : live.SnapshotItems<SystemStateDto>("system")?.FirstOrDefault())?.ClusterAlert;

    /// <summary>The node of the API tests, with a relay in front of its NATS server.</summary>
    private sealed class LogAwayNodeFixture(PostgresContainerFixture postgres) : ApiNodeFixture(postgres), IAsyncDisposable
    {
        private bool _gone;

        private readonly NatsContainerFixture _nats = NatsContainerFixture.WithOptions(new ContainerFixtureOptions());

        public StallingRelay Log { get; private set; } = null!;

        /// <summary>No device reports anything: when the log goes, nobody is writing.</summary>
        protected override async Task AfterReadyAsync(HttpClient admin, CancellationToken ct)
        {
            var id = JsonNode.Parse(await admin.GetStringAsync("api/v1/connections", ct))!["items"]![0]!["id"]!.GetValue<string>();
            using var get = await admin.GetAsync($"api/v1/connections/{id}", ct);
            var version = JsonNode.Parse(await get.Content.ReadAsStringAsync(ct))!["version"]!.GetValue<long>();
            using var patch = new HttpRequestMessage(HttpMethod.Patch, $"api/v1/connections/{id}") { Content = JsonContent.Create(new { enabled = false }) };
            patch.Headers.TryAddWithoutValidation("If-Match", $"\"{version}\"");
            using var patched = await admin.SendAsync(patch, ct);
            patched.IsSuccessStatusCode.ShouldBeTrue(await patched.Content.ReadAsStringAsync(ct));
        }

        private protected override async Task<HostProcess> StartHostAsync(Dictionary<string, JsonNode> sections, string data, CancellationToken ct)
        {
            await _nats.StartAsync(ct);
            Log = new StallingRelay(_nats.Url);
            sections["Nats"] = new JsonObject { ["Mode"] = "External", ["Url"] = Log.Url };
            sections["Log"] = new JsonObject { ["MaxBytes"] = "1GB", ["AllowInsecureRemote"] = "true" };
            return HostProcess.Start("away", sections, null, data);
        }

        public async Task LogGoneAsync()
        {
            _gone = true;
            await Log.DisposeAsync();
        }

        protected override async ValueTask DisposeExtrasAsync()
        {
            if (!_gone)
            {
                await Log.DisposeAsync();
            }

            await _nats.DisposeAsync();
        }
    }
}
