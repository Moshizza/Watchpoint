using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Simulator.Engine;
using Watchpoint.Integration.Testing.Logging;
using Watchpoint.Kernel.Values;
using Watchpoint.Testing.Async;
using Watchpoint.Wpsim;
using Xunit;

namespace Watchpoint.Integration.Simulator.Tests;

public sealed class RemoteSimulatorTests
{
    private static readonly TimeProvider _clock = TimeProvider.System;

    [Fact]
    public async Task SIM_I_002_Remote_mode_against_wpsim()
    {
        var ct = TestContext.Current.CancellationToken;
        var app = WpsimApp.Build(0);
        await app.StartAsync(ct);

        try
        {
            var server = app.Services.GetRequiredService<IServer>();
            var addresses = server.Features.Get<IServerAddressesFeature>()?.Addresses;
            var address = addresses?.First()!;
            var wsUri = address.Replace("http://", "ws://") + "/sim";

            var time = new FakeTimeProvider();
            var json = JsonSerializer.SerializeToElement(new
            {
                mode = "remote",
                url = wsUri,
            });

            var context = new TestConnectorContext(json, time);
            var connector = new SimulatorConnector();
            await connector.InitializeAsync(context, ct);
            await connector.StartAsync(ct);

            await Task.Delay(TimeSpan.FromMilliseconds(200), _clock, ct);

            // The refresh after connecting delivers current values (`snapshot` reply), and the root server is online.
            for (var i = 0; i < 50 && !context.Sink.Properties.ToArray().Any(p => p.Device.NativeId == "door-0001"); i++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), _clock, ct);
            }

            context.Sink.Properties.ToArray().ShouldContain(p => p.Device.NativeId == "door-0001" && p.PropertyPath == "doorPosition.position");
            context.Sink.ServerHealths.ToArray().ShouldContain(h => h.ServerNativeId == "sim-root" && h.Connectivity == Connectivity.Online);

            using var client = new HttpClient { BaseAddress = new Uri(address) };
            var injectResp = await client.PostAsJsonAsync("/control/inject", new
            {
                device = "door-0001",
                props = new Dictionary<string, string> { ["doorPosition.position"] = "open" },
            }, ct);
            injectResp.IsSuccessStatusCode.ShouldBeTrue();

            await Task.Delay(TimeSpan.FromMilliseconds(200), _clock, ct);

            context.Sink.Properties.Any(p => p.Device.NativeId == "door-0001" && p.PropertyPath == "doorPosition.position").ShouldBeTrue();

            await connector.StopAsync(ct);
            await connector.DisposeAsync();
        }
        finally
        {
            await app.StopAsync(ct);
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task SIM_I_010_The_protocol_trace_shows_the_messages_both_ways_and_never_the_token()
    {
        const string token = "s3cr3t-sim-token";
        var ct = TestContext.Current.CancellationToken;
        var app = WpsimApp.Build(0);
        await app.StartAsync(ct);

        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            var json = JsonSerializer.SerializeToElement(new { mode = "remote", url = address.Replace("http://", "ws://") + "/sim", token });
            var logs = new TestLogCollector();
            var context = new TestConnectorContext(json, new FakeTimeProvider()) { Logging = new TestLoggerFactory(logs) };
            var connector = new SimulatorConnector();
            await connector.InitializeAsync(context, ct);
            await connector.StartAsync(ct);

            List<string> Trace() => [.. logs.Entries.Where(e => e.Level == LogLevel.Trace).Select(e => e.RenderedMessage)];
            for (var i = 0; i < 100 && !Trace().Any(l => l.Contains("snapshot", StringComparison.Ordinal)); i++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), _clock, ct);
            }
            await connector.StopAsync(ct);
            await connector.DisposeAsync();

            foreach (var expected in new[] { "hello", "welcome", "inventory", "***" })
            {
                Trace().ShouldContain(l => l.Contains(expected, StringComparison.Ordinal), expected);
            }

            var leaks = new TestSecretLeakDetector();
            leaks.Register(token);
            leaks.AssertNoLeak(logs);
        }
        finally
        {
            await app.StopAsync(ct);
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task SIM_I_004_Remote_session_needs_welcome()
    {
        var ct = TestContext.Current.CancellationToken;
        var app = WpsimApp.Build(0);
        await app.StartAsync(ct);
        var timeout = Remote.RemoteTransport.HandshakeTimeout;
        Remote.RemoteTransport.HandshakeTimeout = TimeSpan.FromMilliseconds(500);

        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            await client.PostAsync("/control/pause", null, ct);

            var time = new FakeTimeProvider();
            var json = JsonSerializer.SerializeToElement(new { mode = "remote", url = address.Replace("http://", "ws://") + "/sim" });
            var context = new TestConnectorContext(json, time);
            var connector = new SimulatorConnector();
            await connector.InitializeAsync(context, ct);
            await connector.StartAsync(ct);

            // The socket is accepted but `hello` is not answered: not connected, a timeout instead.
            var health = (TestConnectionHealth)context.Health;
            for (var i = 0; i < 100 && health.Status != ConnectionStatus.Disconnected; i++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), _clock, ct);
            }

            health.Status.ShouldBe(ConnectionStatus.Disconnected);
            health.Reason!.Key.ShouldBe("connection.timeout");

            // Answering again → the next attempt (after the back-off on the connector's clock) connects.
            await client.PostAsync("/control/resume", null, ct);
            for (var i = 0; i < 200 && health.Status != ConnectionStatus.Connected; i++)
            {
                time.Advance(TimeSpan.FromMilliseconds(500));
                await Task.Delay(TimeSpan.FromMilliseconds(50), _clock, ct);
            }

            health.Status.ShouldBe(ConnectionStatus.Connected);
            await connector.StopAsync(ct);
            await connector.DisposeAsync();
        }
        finally
        {
            Remote.RemoteTransport.HandshakeTimeout = timeout;
            await app.StopAsync(ct);
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task SIM_I_011_An_event_during_the_catch_up_hides_no_earlier_one()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var app = WpsimApp.Build(0);
        await app.StartAsync(ct);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        using var client = new HttpClient { BaseAddress = new Uri(address) };
        for (var i = 0; i < 20; i++)
        {
            await InjectAsync(client, $"test.missed{i}", ct);
        }

        // The server is slow to answer: events come between the request of the catch-up and its answer.
        await client.PostAsJsonAsync("/control/latency", new { ms = 400 }, ct);
        var context = new TestConnectorContext(JsonSerializer.SerializeToElement(new { mode = "remote", url = address.Replace("http://", "ws://") + "/sim" }), new FakeTimeProvider());
        var connector = new SimulatorConnector();
        await connector.InitializeAsync(context, ct);
        await connector.StartAsync(ct);
        await AskedAsync(client, "snapshot", ct);
        for (var i = 0; i < 5; i++)
        {
            await InjectAsync(client, $"test.live{i}", ct);
        }

        string[] expected = [.. Enumerable.Range(0, 20).Select(i => $"test.missed{i}"), .. Enumerable.Range(0, 5).Select(i => $"test.live{i}")];
        for (var i = 0; i < 100 && Reported().Length < expected.Length; i++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), _clock, ct);
        }

        Reported().ShouldBe(expected);
        await connector.StopAsync(ct);
        await connector.DisposeAsync();
        await app.StopAsync(ct);

        string[] Reported() => [.. context.Sink.Events.ToArray().Select(e => e.EventPath).Where(e => e.StartsWith("test.", StringComparison.Ordinal))];
    }

    [Fact]
    public async Task SIM_I_012_A_catch_up_without_an_answer_ends_the_session()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var app = WpsimApp.Build(0);
        await app.StartAsync(ct);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        using var client = new HttpClient { BaseAddress = new Uri(address) };
        await InjectAsync(client, "test.missed", ct);
        await client.PostAsJsonAsync("/control/latency", new { ms = 400 }, ct);
        var limit = Remote.RemoteTransport.CatchUpTimeout;
        Remote.RemoteTransport.CatchUpTimeout = TimeSpan.FromSeconds(2);

        try
        {
            var time = new FakeTimeProvider();
            var context = new TestConnectorContext(JsonSerializer.SerializeToElement(new { mode = "remote", url = address.Replace("http://", "ws://") + "/sim" }), time);
            var connector = new SimulatorConnector();
            await connector.InitializeAsync(context, ct);
            await connector.StartAsync(ct);

            // The server does not take the request of the catch-up, and goes on afterwards.
            await AskedAsync(client, "inventory", ct);
            await client.PostAsync("/control/pause", null, ct);
            await Task.Delay(TimeSpan.FromMilliseconds(800), _clock, ct);
            await client.PostAsync("/control/resume", null, ct);
            await InjectAsync(client, "test.live", ct);

            for (var i = 0; i < 200 && Reported().Length < 2; i++)
            {
                time.Advance(TimeSpan.FromMilliseconds(500));
                await Task.Delay(TimeSpan.FromMilliseconds(50), _clock, ct);
            }

            Reported().ShouldBe(["test.missed", "test.live"]);
            await connector.StopAsync(ct);
            await connector.DisposeAsync();

            string[] Reported() => [.. context.Sink.Events.ToArray().Select(e => e.EventPath).Where(e => e.StartsWith("test.", StringComparison.Ordinal))];
        }
        finally
        {
            Remote.RemoteTransport.CatchUpTimeout = limit;
            await app.StopAsync(ct);
        }
    }

    [Fact]
    public async Task SIM_I_013_A_slow_store_does_not_slow_the_events()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var app = WpsimApp.Build(0);
        await app.StartAsync(ct);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        using var client = new HttpClient { BaseAddress = new Uri(address) };
        var context = new TestConnectorContext(JsonSerializer.SerializeToElement(new { mode = "remote", url = address.Replace("http://", "ws://") + "/sim" }), new FakeTimeProvider());
        context.Store.WriteTime = TimeSpan.FromMilliseconds(100);
        var connector = new SimulatorConnector();
        await connector.InitializeAsync(context, ct);
        await connector.StartAsync(ct);
        await InjectAsync(client, "test.first", ct);
        for (var i = 0; i < 100 && context.Store.Writes == 0; i++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), _clock, ct);
        }

        var before = context.Store.Writes;
        before.ShouldBeGreaterThan(0);
        for (var i = 0; i < 300; i++)
        {
            await InjectAsync(client, $"test.ev{i}", ct);
        }

        for (var i = 0; i < 100 && Count() < 300; i++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), _clock, ct);
        }

        // Each write covers what came during the one before it: far fewer writes than events, however slow the store is.
        Count().ShouldBe(300);
        (context.Store.Writes - before).ShouldBeLessThan(150);
        await connector.StopAsync(ct);
        await connector.DisposeAsync();
        await app.StopAsync(ct);

        int Count() => context.Sink.Events.ToArray().Count(e => e.EventPath.StartsWith("test.ev", StringComparison.Ordinal));
    }

    private static Task<HttpResponseMessage> InjectAsync(HttpClient client, string path, CancellationToken ct) =>
        client.PostAsJsonAsync("/control/inject", new { device = "door-0001", @event = path }, ct);

    /// <summary>Waits until the server answered a request; after connecting they are <c>hello</c>, <c>inventory</c>, <c>snapshot</c>, <c>catchUp</c>.</summary>
    private static async Task AskedAsync(HttpClient client, string request, CancellationToken ct)
    {
        for (var i = 0; i < 200; i++)
        {
            if (JsonDocument.Parse(await client.GetStringAsync(new Uri("/control/stats", UriKind.Relative), ct)).RootElement.TryGetProperty(request, out _))
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(10), _clock, ct);
        }

        throw new TimeoutException($"The connector did not ask: {request}");
    }

    [Fact]
    public async Task SIM_I_003_Remote_disconnect_and_catch_up()
    {
        var ct = TestContext.Current.CancellationToken;
        var app = WpsimApp.Build(0);
        await app.StartAsync(ct);

        try
        {
            var server = app.Services.GetRequiredService<IServer>();
            var addresses = server.Features.Get<IServerAddressesFeature>()?.Addresses;
            var address = addresses?.First()!;
            var wsUri = address.Replace("http://", "ws://") + "/sim";

            var time = new FakeTimeProvider();
            var json = JsonSerializer.SerializeToElement(new
            {
                mode = "remote",
                url = wsUri,
            });

            var context = new TestConnectorContext(json, time);
            var connector = new SimulatorConnector();
            await connector.InitializeAsync(context, ct);
            await connector.StartAsync(ct);

            await Task.Delay(TimeSpan.FromMilliseconds(150), _clock, ct);

            using var client = new HttpClient { BaseAddress = new Uri(address) };

            // Delivered live before the loss: the cursor moves past it.
            await client.PostAsJsonAsync("/control/inject", new { device = "door-0001", @event = "test.ev0" }, ct);
            await Task.Delay(TimeSpan.FromMilliseconds(200), _clock, ct);

            await client.PostAsync("/control/drop", null, ct);
            await Task.Delay(TimeSpan.FromMilliseconds(150), _clock, ct);

            for (int i = 1; i <= 5; i++)
            {
                await client.PostAsJsonAsync("/control/inject", new
                {
                    device = "door-0001",
                    @event = $"test.ev{i}",
                }, ct);
            }

            // Create a new connector instance simulating reconnect
            var reconnected = new SimulatorConnector();
            await reconnected.InitializeAsync(context, ct);
            await reconnected.StartAsync(ct);
            await Task.Delay(TimeSpan.FromMilliseconds(200), _clock, ct);

            await reconnected.CatchUpAsync(ct);
            await Task.Delay(TimeSpan.FromMilliseconds(250), _clock, ct);

            // Exactly once (C-SIM §7, E-004): the second catch-up and the overlap with live delivery add nothing;
            // the live event before the drop is not replayed; source times come from `at`.
            var events = context.Sink.Events.ToArray();
            for (int i = 0; i <= 5; i++)
            {
                events.Count(e => e.EventPath == $"test.ev{i}").ShouldBe(1, $"test.ev{i}");
            }

            events.Where(e => e.EventPath.StartsWith("test.ev", StringComparison.Ordinal)).ShouldAllBe(e => e.SourceTime != null);
            var cursor = await context.Store.GetAsync("cursor", ct);
            cursor.ShouldNotBeNull();
            BitConverter.ToUInt64(cursor).ShouldBeGreaterThan(0UL);

            await reconnected.StopAsync(ct);
            await reconnected.DisposeAsync();

            await connector.StopAsync(ct);
            await connector.DisposeAsync();
        }
        finally
        {
            await app.StopAsync(ct);
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task SIM_I_007_Remote_event_held_when_the_connection_stops_is_caught_up_once()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var app = WpsimApp.Build(0);
        await app.StartAsync(ct);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        var settings = JsonSerializer.SerializeToElement(new { mode = "remote", url = address.Replace("http://", "ws://") + "/sim" });
        var context = new TestConnectorContext(settings, new FakeTimeProvider());
        context.Sink.Hold(new DeviceKey("sim-ctrl-01", "door-0001"));
        using var client = new HttpClient { BaseAddress = new Uri(address) };

        await using (var first = new SimulatorConnector())
        {
            await first.InitializeAsync(context, ct);
            await first.StartAsync(ct);
            await UntilAsync(() => ((TestConnectionHealth)context.Health).Status == ConnectionStatus.Connected, "connected", ct);
            await client.PostAsJsonAsync("/control/inject", new { device = "door-0001", @event = "test.held" }, ct);
            await client.PostAsJsonAsync("/control/inject", new { device = "door-0002", @event = "test.known" }, ct);

            // One held event does not stop the messages after it.
            await UntilAsync(() => context.Sink.Events.ToArray().Any(e => e.EventPath == "test.known"), "the known device goes on", ct);
            await first.StopAsync(ct);
        }

        context.Sink.Close();
        await using var second = new SimulatorConnector();
        await second.InitializeAsync(context, ct);
        await second.StartAsync(ct);
        await UntilAsync(() => context.Sink.Events.ToArray().Count(e => e.EventPath == "test.held") == 2, "the lost event is asked for again", ct);
        await client.PostAsJsonAsync("/control/inject", new { device = "door-0002", @event = "test.after" }, ct);
        await UntilAsync(() => context.Sink.Events.ToArray().Any(e => e.EventPath == "test.after"), "everything before it was handled", ct);
        context.Sink.Events.ToArray().Count(e => e.EventPath == "test.held").ShouldBe(2);
        context.Sink.Events.ToArray().Count(e => e.EventPath == "test.known").ShouldBe(1, "delivered before the stop: not again");
        await second.StopAsync(ct);
    }

    [Fact]
    public async Task SIM_I_014_A_stop_stores_the_cursor_of_the_events_it_reported()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var app = WpsimApp.Build(0);
        await app.StartAsync(ct);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        var context = new TestConnectorContext(JsonSerializer.SerializeToElement(new { mode = "remote", url = address.Replace("http://", "ws://") + "/sim" }), new FakeTimeProvider());
        ((TestConnectionStore)context.Store).WriteTime = TimeSpan.FromMilliseconds(300);
        using var client = new HttpClient { BaseAddress = new Uri(address) };

        await using (var first = new SimulatorConnector())
        {
            await first.InitializeAsync(context, ct);
            await first.StartAsync(ct);
            await UntilAsync(() => ((TestConnectionHealth)context.Health).Status == ConnectionStatus.Connected, "connected", ct);
            await client.PostAsJsonAsync("/control/inject", new { device = "door-0002", @event = "test.once" }, ct);
            await UntilAsync(() => context.Sink.Events.ToArray().Any(e => e.EventPath == "test.once"), "the event", ct);
            await first.StopAsync(ct);
        }

        await using var second = new SimulatorConnector();
        await second.InitializeAsync(context, ct);
        await second.StartAsync(ct);
        await client.PostAsJsonAsync("/control/inject", new { device = "door-0002", @event = "test.after" }, ct);
        await UntilAsync(() => context.Sink.Events.ToArray().Any(e => e.EventPath == "test.after"), "everything before it was handled", ct);
        context.Sink.Events.ToArray().Count(e => e.EventPath == "test.once").ShouldBe(1);
        await second.StopAsync(ct);
    }

    [Fact]
    public async Task SIM_I_008_Remote_reports_before_the_import_name_the_server_of_their_device()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var app = WpsimApp.Build(0, new SimulatorSettings(Doors: 3, Areas: 1, Inputs: 1, Outputs: 0, Analogs: 0));
        await app.StartAsync(ct);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        var settings = JsonSerializer.SerializeToElement(new { mode = "remote", url = address.Replace("http://", "ws://") + "/sim" });

        // Nothing is imported yet: the platform's device map is empty.
        var context = new TestConnectorContext(settings, new FakeTimeProvider());
        await using var connector = new SimulatorConnector();
        await connector.InitializeAsync(context, ct);
        await connector.StartAsync(ct);
        await UntilAsync(() => !context.Sink.Properties.IsEmpty, "the refresh after connecting", ct);
        using var client = new HttpClient { BaseAddress = new Uri(address) };
        await client.PostAsJsonAsync("/control/inject", new { device = "door-0001", @event = "test.first" }, ct);
        await UntilAsync(() => context.Sink.Events.ToArray().Any(e => e.EventPath == "test.first"), "the first event", ct);

        // A report for another server is held for a device that never comes, and lost.
        context.Sink.Events.ToArray().Single(e => e.EventPath == "test.first").Device.ShouldBe(new DeviceKey("sim-ctrl-01", "door-0001"));
        var known = (await connector.DescribeAsync(ct)).Devices.Select(d => new DeviceKey(d.ServerNativeId, d.NativeId)).ToHashSet();
        context.Sink.Properties.ToArray().Select(r => r.Device).Distinct().ShouldBeSubsetOf(known);
        await connector.StopAsync(ct);
    }

    [Fact]
    public async Task SIM_I_009_Remote_changes_and_snapshots_arrive_in_the_order_of_the_site()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var app = WpsimApp.Build(0, new SimulatorSettings(Doors: 50, Areas: 0, Inputs: 0, Outputs: 0, Analogs: 0, Scenario: """{ "loop": false, "steps": [] }"""));
        await app.StartAsync(ct);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        var settings = JsonSerializer.SerializeToElement(new { mode = "remote", url = address.Replace("http://", "ws://") + "/sim" });
        var context = new TestConnectorContext(settings, new FakeTimeProvider());
        await using var connector = new SimulatorConnector();
        await connector.InitializeAsync(context, ct);
        await connector.StartAsync(ct);
        await UntilAsync(() => ((TestConnectionHealth)context.Health).Status == ConnectionStatus.Connected, "connected", ct);
        using var client = new HttpClient { BaseAddress = new Uri(address) };

        // Every door counts up, all at once, while snapshots are asked for: for no door a number comes after a higher one.
        const int Changes = 40;
        static string Number(int i) => i.ToString("D2", System.Globalization.CultureInfo.InvariantCulture);
        List<string> doors = [.. Enumerable.Range(1, 50).Select(d => $"door-00{Number(d)}")];
        await Task.WhenAll(doors.Select(async door =>
        {
            for (var i = 1; i <= Changes; i++)
            {
                await client.PostAsJsonAsync("/control/inject", new { device = door, props = new Dictionary<string, string> { ["test.count"] = Number(i) } }, ct);
                if (i % 10 == 0)
                {
                    await connector.RefreshAsync(RefreshScope.All, ct);
                }
            }
        }));

        ILookup<string, string> Counts() => context.Sink.Properties.ToArray().Where(p => p.PropertyPath == "test.count").ToLookup(p => p.Device.NativeId, p => p.Value.AsString());
        await UntilAsync(() => Counts() is var counts && doors.All(d => counts[d].Contains(Number(Changes))), "the last change of every door", ct);
        foreach (var door in Counts())
        {
            door.ShouldBeInOrder(SortDirection.Ascending, StringComparer.Ordinal, door.Key);
        }

        await connector.StopAsync(ct);
    }

    [Fact]
    public async Task SIM_U_035_Remote_describe_requests_live_inventory()
    {
        var ct = TestContext.Current.CancellationToken;
        var app = WpsimApp.Build(0, new SimulatorSettings(Doors: 3, Areas: 0, Inputs: 0, Outputs: 0, Analogs: 0));
        await app.StartAsync(ct);

        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            var wsUri = address.Replace("http://", "ws://") + "/sim";
            using var client = new HttpClient { BaseAddress = new Uri(address) };

            var time = new FakeTimeProvider();
            var json = JsonSerializer.SerializeToElement(new { mode = "remote", url = wsUri });
            var context = new TestConnectorContext(json, time);
            var connector = new SimulatorConnector();
            await connector.InitializeAsync(context, ct);

            // Not connected yet: the best available answer is the deterministic inventory the settings describe.
            var before = await connector.DescribeAsync(ct);
            before.Devices.ShouldContain(d => d.NativeId == "door-0001" && d.VendorName == "Door 0001");

            await connector.StartAsync(ct);
            var health = (TestConnectionHealth)context.Health;
            for (var i = 0; i < 100 && health.Status != ConnectionStatus.Connected; i++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(20), _clock, ct);
            }

            health.Status.ShouldBe(ConnectionStatus.Connected);

            // Connected: a local regeneration would never see a server-side rename, since the wire protocol has no
            // push for an inventory change — the connector must ask the server (C-SIM §7).
            var renameResp = await client.PostAsJsonAsync("/control/rename", new { device = "door-0001", name = "Main entrance" }, ct);
            renameResp.IsSuccessStatusCode.ShouldBeTrue();

            var after = await connector.DescribeAsync(ct);
            var renamed = after.Devices.Single(d => d.NativeId == "door-0001");
            renamed.VendorName.ShouldBe("Main entrance");
            after.Devices.Count.ShouldBe(before.Devices.Count, "same inventory shape, same native ids");

            await connector.StopAsync(ct);
            await connector.DisposeAsync();
        }
        finally
        {
            await app.StopAsync(ct);
            await app.DisposeAsync();
        }
    }

    internal static async Task UntilAsync(Func<bool> condition, string because, CancellationToken ct)
    {
        for (var started = _clock.GetTimestamp(); !condition(); await Task.Delay(TimeSpan.FromMilliseconds(20), _clock, ct))
        {
            _clock.GetElapsedTime(started).ShouldBeLessThan(TimeSpan.FromSeconds(10), because);
        }
    }

    [Fact]
    public async Task SIM_I_015_A_quiet_server_that_pings_leaves_no_silence_one_that_says_nothing_does()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = new QuietServer();
        await server.StartAsync(ct);
        var time = new FakeTimeProvider();
        var context = new TestConnectorContext(JsonSerializer.SerializeToElement(new { mode = "remote", url = server.Url }), time);
        await using var connector = new SimulatorConnector();
        await connector.InitializeAsync(context, ct);
        await connector.StartAsync(ct);
        var health = (TestConnectionHealth)context.Health;
        await Eventually.UntilAsync(() => health.Connected == 1, because: "connected", ct: ct);

        await Eventually.UntilAsync(async () =>
        {
            time.Advance(TimeSpan.FromMinutes(1));
            await server.PingAsync(ct);
            return health.Connected >= 5;
        }, because: "signs of life", ct: ct);

        await server.SettledAsync(ct);
        var before = health.Connected;
        for (var minute = 0; minute < 40; minute++)
        {
            time.Advance(TimeSpan.FromMinutes(1));
        }

        health.Connected.ShouldBe(before);
        health.Status.ShouldBe(ConnectionStatus.Connected);
    }

    [Fact]
    public async Task SIM_I_016_A_server_that_says_nothing_any_more_is_disconnected_and_connected_anew()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = new QuietServer();
        await server.StartAsync(ct);
        var time = new FakeTimeProvider();
        var context = new TestConnectorContext(JsonSerializer.SerializeToElement(new { mode = "remote", url = server.Url }), time);
        await using var connector = new SimulatorConnector { SilenceLimit = TimeSpan.FromSeconds(1) };
        await connector.InitializeAsync(context, ct);
        await connector.StartAsync(ct);
        var health = (TestConnectionHealth)context.Health;
        await Eventually.UntilAsync(() => health.Connected == 1, because: "connected", ct: ct);

        // The socket stays open, and no ping comes.
        await Eventually.UntilAsync(() => health.Status == ConnectionStatus.Disconnected, because: "the loss is said", ct: ct);
        health.Reason!.Key.ShouldBe("connection.timeout");
        await Eventually.UntilAsync(() =>
        {
            time.Advance(TimeSpan.FromSeconds(2));
            return health.Connected == 2;
        }, because: "connected anew", ct: ct);
    }
}
