using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Connections;
using Shouldly;
using Watchpoint.Health.Contracts;
using Watchpoint.IntegrationTests.Host;
using Watchpoint.Integrations.Live;
using Watchpoint.State.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.IntegrationTests.Api;

/// <summary>
/// A host whose sign-in rate limit is raised: IDN's brute-force protection (spec IDN §6.1, defaults 20 per IP /
/// 10 per login per minute) throttles sign-in attempts, not ASP.NET Core's own <c>Api:RateLimits</c>. These test
/// classes repeatedly sign in the same seeded administrator from one loopback IP, so the production default for
/// <c>SignInRatePerLogin</c> is trivially exceeded by one test class's own cases. <see cref="ApiIntegrationTests"/>
/// keeps testing the real, production-tuned API rate limiter on the plain <see cref="ApiNodeFixture"/>; this fixes
/// the unrelated IDN sign-in limiter instead of touching that one.
/// </summary>
public class LiveNodeFixture(PostgresContainerFixture postgres) : ApiNodeFixture(postgres)
{
    protected override void Configure(Dictionary<string, JsonNode> sections)
    {
        var identity = (JsonObject)sections["Identity"]!;
        identity["SignInRatePerIp"] = 1000;
        identity["SignInRatePerLogin"] = 1000;
    }

    // "Normal" (C-SIM's default) drops to 1/10th outside 8-18 Europe/Paris on a weekday (SimulatedSite.IsBusyHour),
    // which repeatedly starved these tests of the door-passage deltas they wait for, regardless of how long they
    // waited (seen in CI: still nothing after 180 s). "Busy" keeps a comfortable margin even at that 1/10th rate.
    protected override Task AfterReadyAsync(HttpClient admin, CancellationToken ct) =>
        PatchSimulatorSettingsAsync(admin, new Dictionary<string, object> { ["activity"] = "busy" }, ct);
}

/// <summary>The live hub through a real host with the simulator (spec API §8, §11: API-I-016 … API-I-025).</summary>
[Trait("layer", "I")]
[Trait("spec", "API")]
[Collection(SerialHostProcesses.Name)]
public sealed class LiveIntegrationTests(LiveNodeFixture node) : IClassFixture<LiveNodeFixture>
{
    private const string Doors = """{"query":{"type":["ac.door"]}}""";
    private static readonly TimeSpan _wait = TimeTarget();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // 180 s, not 60: the dev simulator's own activity rate drops to 1/10th outside 8-18 Europe/Paris on a weekday
    // (SimulatedSite.IsBusyHour, C-SIM), so waits here for "a simulator change"/"a delta" need real margin, not
    // just CI-slowness margin.
    private static TimeSpan TimeTarget() => TimeSpan.FromSeconds(180);

    private static async Task<T> UntilAsync<T>(Func<T?> probe, string because)
        where T : class => await Eventually.UntilAsync(probe, _wait, because, ct: Ct);

    private async Task<LiveClient> ConnectAsync(HttpTransportType transports = HttpTransportType.WebSockets | HttpTransportType.ServerSentEvents | HttpTransportType.LongPolling, string kind = "desktop") =>
        await LiveClient.StartAsync(node.BaseAddress, await node.SignInAsync(kind, Ct), transports, Ct);

    private static async Task<List<DeviceStateItem>> SubscribeDoorsAsync(LiveClient client, string id)
    {
        var result = await client.SubscribeAsync("devices", Doors, id, Ct);
        result.Error.ShouldBeNull();
        return await UntilAsync(() => client.SnapshotItems<DeviceStateItem>(id), "the devices snapshot");
    }

    [Fact]
    public async Task API_I_016_SignalR_client_subscribes_to_devices_and_receives_simulator_changes()
    {
        await using var client = await ConnectAsync();

        var snapshot = await SubscribeDoorsAsync(client, "doors");

        snapshot.Count.ShouldBeGreaterThanOrEqualTo(20);
        snapshot.ShouldAllBe(d => d.Kind == "device" && d.TypeId == "ac.door" && !string.IsNullOrEmpty(d.DisplayName));
        var deltas = await UntilAsync(() => client.Deltas<DeviceStateDeltaItem>("doors") is { Count: > 0 } found ? found : null, "a simulator change");
        deltas.Select(d => d.Sequence).ShouldBe([.. deltas.Select(d => d.Sequence).Order()]);
        deltas.ShouldAllBe(d => snapshot.Any(s => s.Id == d.Item.Id));
    }

    [Fact]
    public async Task HLT_I_012_Health_counts_each_connected_client_session_of_the_node_once()
    {
        using var admin = node.Client(node.AdminToken);
        await WaitSessionsAsync(0);
        var two = await node.SignInAsync("desktop", Ct);
        await using (await LiveClient.StartAsync(node.BaseAddress, two, HttpTransportType.WebSockets, Ct))
        await using (await LiveClient.StartAsync(node.BaseAddress, two, HttpTransportType.WebSockets, Ct))
        await using (await ConnectAsync(kind: "desktop"))
        {
            await WaitSessionsAsync(2);
        }

        await WaitSessionsAsync(0);

        async Task WaitSessionsAsync(int expected) =>
            await Eventually.UntilAsync(async () =>
            {
                var load = Items(JsonNode.Parse(await admin.GetStringAsync("api/v1/health", Ct))).Single(i => i["id"]!.GetValue<string>().EndsWith(".load", StringComparison.Ordinal));
                return load["metrics"]!.AsArray().Single(m => m!["name"]!.GetValue<string>() == "node.webSessions")!["value"]!.GetValue<int>() == expected;
            }, TimeSpan.FromSeconds(60), $"health counts {expected} sessions", ct: Ct);

        static IEnumerable<JsonObject> Items(JsonNode? json) => json switch
        {
            JsonObject o when o["id"] is JsonValue && o["metrics"] is not null => [o],
            JsonObject o => o.SelectMany(p => Items(p.Value)),
            JsonArray a => a.SelectMany(Items),
            _ => [],
        };
    }

    [Fact]
    public async Task API_I_017_WebSocket_blocked_Server_Sent_Events_fallback_works()
    {
        // SSE cannot carry a binary protocol, so a client confined to it must negotiate JSON (spec API §8.1);
        // this is the one case in these tests where that applies, hence the direct StartAsync instead of ConnectAsync.
        await using var client = await LiveClient.StartAsync(node.BaseAddress, await node.SignInAsync("desktop", Ct), HttpTransportType.ServerSentEvents, Ct, json: true);

        var snapshot = await SubscribeDoorsAsync(client, "doors");

        snapshot.Count.ShouldBeGreaterThanOrEqualTo(20);
        await UntilAsync(() => client.Deltas<DeviceStateDeltaItem>("doors") is { Count: > 0 } found ? found : null, "a delta over SSE");
    }

    [Fact]
    public async Task API_I_018_Reconnect_with_ResumeFrom_after_a_network_cut_delivers_missed_deltas_without_duplicates()
    {
        var token = await node.SignInAsync("desktop", Ct);
        var first = await LiveClient.StartAsync(node.BaseAddress, token, HttpTransportType.WebSockets, Ct);
        await SubscribeDoorsAsync(first, "doors");
        await UntilAsync(() => first.Deltas<DeviceStateDeltaItem>("doors") is { Count: > 0 } found ? found : null, "a first change");
        var seen = first.Deltas<DeviceStateDeltaItem>("doors").Max(d => d.Sequence);
        var epoch = first.FeedEpoch;
        await first.DisposeAsync();

        // The network is cut for 10 s; the simulator keeps changing doors meanwhile.
        await Task.Delay(TimeSpan.FromSeconds(10), TimeProvider.System, Ct);
        await using var second = await LiveClient.StartAsync(node.BaseAddress, token, HttpTransportType.WebSockets, Ct);
        var result = await second.SubscribeAsync("devices", Doors, "doors", Ct, resumeFrom: seen, feedEpoch: epoch);

        result.Error.ShouldBeNull();
        result.Resumed.ShouldBeTrue("the change ring holds 10 s of simulator changes");
        second.SnapshotItems<DeviceStateItem>("doors").ShouldBeNull();
        var deltas = await UntilAsync(() => second.Deltas<DeviceStateDeltaItem>("doors") is { Count: > 0 } found ? found : null, "the missed deltas");
        deltas.ShouldAllBe(d => d.Sequence > seen);
        deltas.Select(d => d.Sequence).Distinct().Count().ShouldBe(deltas.Count, "no duplicates");
    }

    [Fact]
    public async Task API_I_023_Token_renewal_keeps_the_connection_alive_past_the_token_lifetime()
    {
        await using var fixtureHolder = new ValueHolder();
        var token = await node.SignInAsync("desktop", Ct);
        await using var client = await LiveClient.StartAsync(node.BaseAddress, token, HttpTransportType.WebSockets, Ct);
        await SubscribeDoorsAsync(client, "doors");

        // With the default 10-minute tokens the renewal at 80 % is 8 minutes away; here the token is renewed repeatedly
        // (the server accepts a token of the same session at any time) and the connection must stay open.
        for (var i = 0; i < 3; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(5), TimeProvider.System, Ct);
            await Microsoft.AspNetCore.SignalR.Client.HubConnectionExtensions.InvokeAsync(client.Connection, "RenewToken", token, Ct);
        }

        client.Closings.ShouldBeEmpty();
        client.Closed.IsCompleted.ShouldBeFalse();
        await UntilAsync(() => client.Deltas<DeviceStateDeltaItem>("doors") is { Count: > 0 } found ? found : null, "changes still arrive");
    }

    [Fact]
    public async Task API_I_022_Session_revoked_from_the_admin_API_closes_the_client()
    {
        var web = await node.SignInAsync("web", Ct);
        await using var client = await LiveClient.StartAsync(node.BaseAddress, web, HttpTransportType.WebSockets, Ct);
        await SubscribeDoorsAsync(client, "doors");
        using var user = node.Client(web);
        var sessionId = JsonNode.Parse(await user.GetStringAsync("api/v1/auth/me", Ct))!["session"]!["id"]!.GetValue<string>();
        using var admin = node.Client(node.AdminToken);

        var revoked = await admin.DeleteAsync($"api/v1/sessions/{sessionId}", Ct);

        revoked.IsSuccessStatusCode.ShouldBeTrue(await revoked.Content.ReadAsStringAsync(Ct));
        await UntilAsync(() => client.Closings is { Count: > 0 } found ? found : null, "Closing(sessionRevoked)");
        client.Closings[0].Reason.ShouldBe("sessionRevoked");
        await client.Closed.WaitAsync(_wait, Ct);
    }

    [Fact]
    public async Task API_I_024_Aggregates_topic_reflects_the_simulator_connection_going_offline_in_location_counts()
    {
        using var admin = node.Client(node.AdminToken);
        var root = JsonNode.Parse(await admin.GetStringAsync("api/v1/locations", Ct))!["items"]![0]!["id"]!.GetValue<string>();
        var connection = JsonNode.Parse(await admin.GetStringAsync("api/v1/connections", Ct))!["items"]![0]!["id"]!.GetValue<string>();
        await using var client = await ConnectAsync();
        var result = await client.SubscribeAsync("aggregates", $$$"""{"scopes":[{"kind":"location","id":"{{{root}}}"}]}""", "agg", Ct);
        result.Error.ShouldBeNull();
        var snapshot = (await UntilAsync(() => client.SnapshotItems<AggregateItem>("agg"), "the aggregates snapshot")).Single();
        snapshot.Total.ShouldBeGreaterThan(0);

        try
        {
            (await admin.PostAsync($"api/v1/connections/{connection}/stop", null, Ct)).IsSuccessStatusCode.ShouldBeTrue();
            var deltas = await Eventually.UntilAsync(() => client.Deltas<AggregateItem>("agg") is { Count: > 0 } found ? found : null, TimeSpan.FromSeconds(150), "an aggregate delta after the connection stopped", ct: Ct);

            deltas.ShouldAllBe(d => d.Item.ScopeId == Guid.Parse(root));
            deltas[^1].Item.Total.ShouldBe(snapshot.Total);
            deltas[^1].Item.ByState.ShouldNotBe(snapshot.ByState);
        }
        finally
        {
            await admin.PostAsync($"api/v1/connections/{connection}/start", null, Ct);
        }
    }

    [Fact]
    public async Task HLT_I_003_Health_topic_sends_the_snapshot_and_then_what_changed()
    {
        await using var client = await ConnectAsync();
        (await client.SubscribeAsync("health", "{}", "health", Ct)).Error.ShouldBeNull();
        var snapshot = await UntilAsync(() => client.SnapshotItems<HealthLiveItem>("health"), "the health snapshot");
        var shown = JsonNode.Parse(snapshot.ShouldHaveSingleItem().Json)!;
        shown["nodes"]!.AsArray().ShouldNotBeEmpty();

        // The node's own measurements change, so a delta follows within a few publications (every 10 s).
        var delta = await UntilAsync(
            () => client.Deltas<HealthLiveItem>("health").Select(d => JsonNode.Parse(d.Item.Json)).FirstOrDefault(d => d!["changed"]!.AsArray().Count > 0),
            "a health delta");
        delta["overall"].ShouldNotBeNull();
        delta["removed"].ShouldNotBeNull();
    }

    [Fact]
    public async Task API_I_025_Connections_topic_shows_simulator_stop_and_start_transitions()
    {
        using var admin = node.Client(node.AdminToken);
        var connection = Guid.Parse(JsonNode.Parse(await admin.GetStringAsync("api/v1/connections", Ct))!["items"]![0]!["id"]!.GetValue<string>());
        await using var client = await ConnectAsync();
        (await client.SubscribeAsync("connections", "{}", "conn", Ct)).Error.ShouldBeNull();
        var snapshot = await UntilAsync(() => client.SnapshotItems<ConnectionStatusItem>("conn"), "the connections snapshot");
        snapshot.Single(c => c.Id == connection).State.ShouldBe("connected");

        try
        {
            (await admin.PostAsync($"api/v1/connections/{connection}/stop", null, Ct)).IsSuccessStatusCode.ShouldBeTrue();
            await UntilAsync(() => client.Deltas<ConnectionStatusItem>("conn").Any(d => d.Item.Id == connection && d.Item.State == "disabled") ? "ok" : null, "the stop transition");
            (await admin.PostAsync($"api/v1/connections/{connection}/start", null, Ct)).IsSuccessStatusCode.ShouldBeTrue();
            await UntilAsync(() => client.Deltas<ConnectionStatusItem>("conn").Any(d => d.Item.Id == connection && d.Item.State == "connected") ? "ok" : null, "the start transition");
        }
        finally
        {
            await admin.PostAsync($"api/v1/connections/{connection}/start", null, Ct);
        }
    }

    [Fact]
    public async Task API_I_020_Many_connections_receive_simulator_changes_without_overload_closures()
    {
        // The dev site has 20 doors (not 2,000): it proves the fan-out of one change feed to 50 connections, not the
        // capacity target, which the load tests of the pipeline cover. The dev simulator's own "Normal" activity
        // (C-SIM) is itself ~10/hour per door and runs at 1/10th of that outside 8-18 Europe/Paris on a weekday, so a
        // fixed short wait is not safe margin here (it can be most of a weekend); poll generously instead of a single
        // fixed delay, and still require the no-overload-closure property to have held for the whole wait.
        const int connections = 50;
        var token = await node.SignInAsync("desktop", Ct);
        var clients = new List<LiveClient>();
        try
        {
            for (var i = 0; i < connections; i++)
            {
                // A session holds 4 connections: a session per group of 4.
                if (i % 4 == 0)
                {
                    token = await node.SignInAsync("desktop", Ct);
                }

                var client = await LiveClient.StartAsync(node.BaseAddress, token, HttpTransportType.WebSockets, Ct);
                clients.Add(client);
                (await client.SubscribeAsync("devices", Doors, "doors", Ct)).Error.ShouldBeNull();
            }

            // Only what changes once all are connected: to open 50 connections takes longer than the limit below.
            var opened = DateTimeOffset.UtcNow;
            List<double> Latencies(LiveClient client) => [.. client.Arrivals<DeviceStateDeltaItem>("doors")
                .SelectMany(a => a.Item.Changed.Values.Where(v => v.ReceivedTime >= opened).Select(v => (a.At - v.ReceivedTime!.Value).TotalMilliseconds))];
            await Eventually.UntilAsync(
                () => clients.TrueForAll(c => Latencies(c).Count > 0) ? "ok" : null,
                TimeSpan.FromSeconds(180), "a simulator change fanned out to every connection", ct: Ct);

            clients.ShouldAllBe(c => c.Closings.Count == 0 && !c.Closed.IsCompleted);
            var latencies = new List<double>();
            foreach (var client in clients)
            {
                client.SnapshotItems<DeviceStateItem>("doors").ShouldNotBeNull();
                latencies.AddRange(Latencies(client));
            }

            latencies.Count.ShouldBeGreaterThan(0);
            latencies.Order().ElementAt((int)(latencies.Count * 0.95) - 1 < 0 ? 0 : (int)(latencies.Count * 0.95) - 1)
                .ShouldBeLessThan(TestTimeouts.IsCi ? 5_000 : 500, "p95 of node receive → client");
        }
        finally
        {
            foreach (var client in clients)
            {
                await client.DisposeAsync();
            }
        }
    }

    private sealed class ValueHolder : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>A host that restarts: API-I-019.</summary>
[Trait("layer", "I")]
[Trait("spec", "API")]
[Collection(SerialHostProcesses.Name)]
public sealed class LiveRestartIntegrationTests(LiveNodeFixture node) : IClassFixture<LiveNodeFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task API_I_019_Node_restart_client_resubscribes_with_resume_or_a_snapshot()
    {
        var token = await node.SignInAsync("desktop", Ct);
        var before = await LiveClient.StartAsync(node.BaseAddress, token, HttpTransportType.WebSockets, Ct);
        (await before.SubscribeAsync("devices", """{"query":{"type":["ac.door"]}}""", "doors", Ct)).Error.ShouldBeNull();
        await Eventually.UntilAsync(() => before.SnapshotItems<DeviceStateItem>("doors"), TimeSpan.FromSeconds(60), "the first snapshot", ct: Ct);
        await Eventually.UntilAsync(() => before.Deltas<DeviceStateDeltaItem>("doors") is { Count: > 0 } found ? found : null, TimeSpan.FromSeconds(60), "a first change", ct: Ct);
        var seen = before.Deltas<DeviceStateDeltaItem>("doors").Max(d => d.Sequence);
        var epoch = before.FeedEpoch;

        await node.RestartHostAsync(Ct);

        await before.Closed.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        await before.DisposeAsync();
        await using var after = await LiveClient.StartAsync(node.BaseAddress, await node.SignInAsync("desktop", Ct), HttpTransportType.WebSockets, Ct);
        var result = await after.SubscribeAsync("devices", """{"query":{"type":["ac.door"]}}""", "doors", Ct, resumeFrom: seen, feedEpoch: epoch);
        result.Error.ShouldBeNull();
        result.FeedEpoch.ShouldNotBe(epoch, "a restarted process is a new sequence domain (API §8.4)");
        if (result.Resumed)
        {
            after.SnapshotItems<DeviceStateItem>("doors").ShouldBeNull();
            (await Eventually.UntilAsync(() => after.Deltas<DeviceStateDeltaItem>("doors") is { Count: > 0 } found ? found : null, TimeSpan.FromSeconds(60), "deltas after the resume", ct: Ct))
                .ShouldAllBe(d => d.Sequence > seen);
        }
        else
        {
            var snapshot = await Eventually.UntilAsync(() => after.SnapshotItems<DeviceStateItem>("doors"), TimeSpan.FromSeconds(60), "a snapshot after the restart", ct: Ct);
            snapshot.Count.ShouldBeGreaterThanOrEqualTo(20);
        }
    }
}

/// <summary>A host with a tiny outbound queue and a low message rate: API-I-021.</summary>
public sealed class SlowLiveNodeFixture(PostgresContainerFixture postgres) : LiveNodeFixture(postgres)
{
    protected override void Configure(Dictionary<string, JsonNode> sections)
    {
        base.Configure(sections);
        sections["Live"] = new JsonObject { ["OutboundQueueMax"] = 30, ["MessagesPerSecond"] = 2 };
    }
}

/// <summary>Live overflow through a real host.</summary>
[Trait("layer", "I")]
[Trait("spec", "API")]
[Collection(SerialHostProcesses.Name)]
public sealed class LiveOverflowIntegrationTests(SlowLiveNodeFixture node) : IClassFixture<SlowLiveNodeFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Skipped: unreachable as written. OutboundQueue (OutboundQueue.cs) coalesces a coalescable subscription's
    // pending deltas per device key (DevicesTopic.cs: Id(change.EntityId)), so a connection subscribed to "all doors"
    // can never have more than one pending message per door at once — at most 20 here (the dev site has 20 doors,
    // deploy/dev/seed/sample-site.json), never OutboundQueueMax (30, set by SlowLiveNodeFixture above). The 2
    // msg/sec drain is also far above the simulator's own door-passage rate (C-SIM "Normal" activity, ~10/hour per
    // door), so nothing drives the queue past 20 even given unlimited time. Re-enable once either the dev site has
    // more doors than OutboundQueueMax, or a test-only way exists to trigger changes deterministically faster than
    // the drain rate (IRT §"POST …/diagnostics/{actionId}", spec'd but not yet implemented against IDiagnostics.
    // RunActionAsync — see SimulatorConnector.cs's injectEvent/setProperty cases, built but unreachable from the API).
    [Fact(Skip = "Unreachable with only 20 doors and 30 as OutboundQueueMax; see comment above")]
    public async Task API_I_021_Slow_client_gets_a_Resync_overflow_and_other_clients_are_unaffected()
    {
        await using var slow = await LiveClient.StartAsync(node.BaseAddress, await node.SignInAsync("desktop", Ct), HttpTransportType.WebSockets, Ct);
        await using var calm = await LiveClient.StartAsync(node.BaseAddress, await node.SignInAsync("desktop", Ct), HttpTransportType.WebSockets, Ct);
        using var admin = node.Client(node.AdminToken);
        var one = JsonNode.Parse(await admin.GetStringAsync("api/v1/devices?type=ac.door&limit=1", Ct))!["items"]![0]!["id"]!.GetValue<string>();

        // 2 messages a second against a queue of 30: the client following every door falls behind, the one following a single door does not.
        (await slow.SubscribeAsync("devices", """{"query":{"type":["ac.door"]}}""", "all", Ct)).Error.ShouldBeNull();
        (await calm.SubscribeAsync("devices", $$$"""{"ids":["{{{one}}}"]}""", "one", Ct)).Error.ShouldBeNull();

        await Eventually.UntilAsync(() => slow.Resyncs.Any(r => r.SubscriptionId == "all" && r.Reason == "overflow") ? "ok" : null, TimeSpan.FromSeconds(90), "the overflow resync", ct: Ct);
        slow.Closed.IsCompleted.ShouldBeFalse("coalescable subscriptions resync instead of closing");
        calm.Resyncs.ShouldBeEmpty();
        calm.Closings.ShouldBeEmpty();
        calm.SnapshotItems<DeviceStateItem>("one").ShouldNotBeNull();
    }
}
