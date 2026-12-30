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
}
