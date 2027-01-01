using System.Diagnostics;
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
        await Eventually.UntilAsync(() => Alert(live) == "eventLogNotWriting", TimeSpan.FromSeconds(30), "every screen says it", ct: Ct);
        TestContext.Current.TestOutputHelper!.WriteLine($"The line came after {away.Elapsed.TotalSeconds:F1} s");
        while (away.Elapsed < TimeSpan.FromMinutes(4))
        {
            Alert(live).ShouldBe("eventLogNotWriting", $"the log is away since {away.Elapsed}");
            await Task.Delay(TimeSpan.FromSeconds(1), TimeProvider.System, Ct);
        }

        node.Log.Resume();
        away.Restart();
        await Eventually.UntilAsync(() => Alert(live) is null, TestTimeouts.Container, "the log takes records again", ct: Ct);
        TestContext.Current.TestOutputHelper!.WriteLine($"The line went after {away.Elapsed.TotalSeconds:F1} s");
    }

    private static string? Alert(LiveClient live) =>
        (live.Deltas<SystemStateDto>("system") is { Count: > 0 } deltas ? deltas[^1].Item : live.SnapshotItems<SystemStateDto>("system")?.FirstOrDefault())?.ClusterAlert;

    /// <summary>The node of the API tests, with a relay in front of its NATS server.</summary>
    private sealed class LogAwayNodeFixture(PostgresContainerFixture postgres) : ApiNodeFixture(postgres), IAsyncDisposable
    {
        private readonly NatsContainerFixture _nats = NatsContainerFixture.WithOptions(new ContainerFixtureOptions());

        public StallingRelay Log { get; private set; } = null!;

        private protected override async Task<HostProcess> StartHostAsync(Dictionary<string, JsonNode> sections, string data, CancellationToken ct)
        {
            await _nats.StartAsync(ct);
            Log = new StallingRelay(_nats.Url);
            sections["Nats"] = new JsonObject { ["Mode"] = "External", ["Url"] = Log.Url };
            sections["Log"] = new JsonObject { ["MaxBytes"] = "1GB", ["AllowInsecureRemote"] = "true" };
            return HostProcess.Start("away", sections, null, data);
        }

        protected override async ValueTask DisposeExtrasAsync()
        {
            await Log.DisposeAsync();
            await _nats.DisposeAsync();
        }
    }
}
