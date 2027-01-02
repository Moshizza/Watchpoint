using System.Text.Json;
using Shouldly;
using Watchpoint.Integration.Simulator.Engine;
using Watchpoint.Kernel.Testing;
using Xunit;

namespace Watchpoint.Integration.Simulator.Tests;

/// <summary>The catch-up of the embedded mode (C-SIM §7, #900).</summary>
public sealed class EmbeddedCatchUpTests
{
    [Fact]
    public async Task SIM_U_052_An_event_emitted_while_the_connector_connects_is_reported_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var site = new SimulatedSite(new SimulatorSettings(Profile: SiteProfile.Custom, Doors: 2, Activity: SiteActivity.Calm));
        Emit("while away");
        using var context = new Testing.Fakes.TestConnectorContext(
            JsonSerializer.SerializeToElement(new { mode = "embedded", profile = "custom", doors = 2, activity = "calm" }), TestTime.CreateProvider());

        // The refresh comes before the catch-up: an event in between is live, and also in the log the catch-up reads.
        var refreshing = 0;
        context.Sink.BeforeProperty = (_, _) =>
        {
            if (Interlocked.Exchange(ref refreshing, 1) == 0)
            {
                Emit("while connecting");
            }
        };
        await using var connector = new SimulatorConnector(site);
        await connector.InitializeAsync(context, ct);
        await connector.StartAsync(ct);
        await RemoteSimulatorTests.UntilAsync(() => context.Sink.Events.Any(e => Text(e) == "while away"), "caught up", ct);
        Emit("connected");
        await connector.StopAsync(ct);

        context.Sink.Events.Select(Text).Order(StringComparer.Ordinal).ShouldBe(["connected", "while away", "while connecting"]);

        void Emit(string text) => site.EmitEvent("door-0001", "accessEvents.granted", new Dictionary<string, object?> { ["text"] = text }, DateTimeOffset.UnixEpoch);

        static string Text(Testing.Fakes.RecordedEvent e) => e.Payload!["text"].AsString();
    }

    [Fact]
    public async Task SIM_U_054_An_event_has_its_number_as_the_key_live_and_read_again_by_an_instance_without_the_cursor()
    {
        var ct = TestContext.Current.CancellationToken;
        var site = new SimulatedSite(new SimulatorSettings(Profile: SiteProfile.Custom, Doors: 2, Activity: SiteActivity.Calm));
        var live = await RunAsync(() => Emit("live"));
        var again = await RunAsync(() => { });

        live.Key.ShouldNotBeNullOrEmpty();
        (again.Key, again.SourceTime, again.Device, again.EventPath).ShouldBe((live.Key, live.SourceTime, live.Device, live.EventPath));

        async Task<Testing.Fakes.RecordedEvent> RunAsync(Action connected)
        {
            using var context = new Testing.Fakes.TestConnectorContext(
                JsonSerializer.SerializeToElement(new { mode = "embedded", profile = "custom", doors = 2, activity = "calm" }), TestTime.CreateProvider());
            await using var connector = new SimulatorConnector(site);
            await connector.InitializeAsync(context, ct);
            await connector.StartAsync(ct);
            connected();
            await RemoteSimulatorTests.UntilAsync(() => context.Sink.Events.Count > 0, "the event", ct);
            await connector.StopAsync(ct);
            return context.Sink.Events.ShouldHaveSingleItem();
        }

        void Emit(string text) => site.EmitEvent("door-0001", "accessEvents.granted", new Dictionary<string, object?> { ["text"] = text }, DateTimeOffset.UnixEpoch);
    }
}
