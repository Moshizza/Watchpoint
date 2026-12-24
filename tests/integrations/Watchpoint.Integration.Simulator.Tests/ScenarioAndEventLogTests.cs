using System.Text.Json;
using Shouldly;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Simulator.Engine;
using Watchpoint.Integration.Simulator.Engine.Scenario;
using Watchpoint.Kernel.Testing;
using Xunit;

namespace Watchpoint.Integration.Simulator.Tests;

public sealed class ScenarioAndEventLogTests
{
    [Fact]
    public void SIM_U_023_Scenario_timeline_executes_in_order_and_loops()
    {
        string json = """
        {
          "loop": true,
          "steps": [
            { "at": "PT1S", "device": "door-0001", "set": { "doorPosition.position": "forced" } },
            { "at": "PT2S", "device": "door-0001", "event": "doorPosition.forced" },
            { "at": "PT3S", "device": "door-0001", "set": { "doorPosition.position": "closed" } }
          ]
        }
        """;

        var player = ScenarioPlayer.TryParse(json);
        player.ShouldNotBeNull();

        var step1 = player.Advance(TimeSpan.FromSeconds(1));
        step1.Count.ShouldBe(1);
        step1[0].Set!["doorPosition.position"].ShouldBe("forced");

        var step2 = player.Advance(TimeSpan.FromSeconds(1));
        step2.Count.ShouldBe(1);
        step2[0].Event.ShouldBe("doorPosition.forced");

        var step3 = player.Advance(TimeSpan.FromSeconds(1));
        step3.Count.ShouldBe(1);
        step3[0].Set!["doorPosition.position"].ShouldBe("closed");

        var step4 = player.Advance(TimeSpan.FromSeconds(1));
        step4.Count.ShouldBe(1);
        step4[0].Set!["doorPosition.position"].ShouldBe("forced");
    }

    [Fact]
    public void SIM_U_024_Scenario_disables_random_activity_unless_withRandom()
    {
        string noRandomJson = """
        { "steps": [{ "at": "PT10S", "device": "door-0001", "set": { "doorPosition.position": "open" } }] }
        """;
        var playerNoRandom = ScenarioPlayer.TryParse(noRandomJson);
        playerNoRandom!.WithRandom.ShouldBeFalse();

        string withRandomJson = """
        { "withRandom": true, "steps": [] }
        """;
        var playerWithRandom = ScenarioPlayer.TryParse(withRandomJson);
        playerWithRandom!.WithRandom.ShouldBeTrue();
    }

    [Fact]
    public async Task SIM_U_032_Scenario_without_random_keeps_deterministic_timers_running()
    {
        // A scenario that never fires within the test: it only switches random activity off.
        var scenario = """{ "steps": [{ "at": "PT24H", "device": "door-0001", "event": "doorPosition.forced" }] }""";
        var site = new SimulatedSite(new SimulatorSettings(Activity: SiteActivity.Stress, Scenario: scenario));
        var events = new List<SimEventRecord>();
        site.EventEmitted += events.Add;
        var now = new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero); // a busy hour

        (await site.ExecuteCommandAsync("area-001", "armable.arm", new Dictionary<string, object?> { ["mode"] = "full" }, now, CancellationToken.None))
            .Success.ShouldBeTrue();
        (await site.ExecuteCommandAsync("door-0001", "openable.open", new Dictionary<string, object?>(), now, CancellationToken.None))
            .Success.ShouldBeTrue();
        site.GetDeviceState("area-001")!.Properties["armable.armState"].ShouldBe("arming");
        site.GetDeviceState("door-0001")!.Properties["doorPosition.position"].ShouldBe("open");

        for (var second = 1; second <= 31; second++)
        {
            site.Tick(TimeSpan.FromSeconds(1), now.AddSeconds(second));
        }

        // The exit delay (30 s) and the door's close timer (5 s) ran; besides the command's own event, no random activity.
        site.GetDeviceState("area-001")!.Properties["armable.armState"].ShouldBe("full");
        site.GetDeviceState("door-0001")!.Properties["doorPosition.position"].ShouldBe("closed");
        events.Select(e => (e.Device, e.Event)).ShouldBe([("door-0001", "openable.opened"), ("area-001", "armable.armed")]);
    }

    [Fact]
    public async Task SIM_U_033_Zones_open_message_arguments_are_names_and_a_count()
    {
        var site = new SimulatedSite(new SimulatorSettings(Scenario: """{ "steps": [] }"""));
        site.GetDeviceState("zone-001-01")!.Properties["zoneInput.state"] = "active";
        site.GetDeviceState("zone-001-03")!.Properties["zoneInput.state"] = "active";

        var result = await site.ExecuteCommandAsync("area-001", "armable.arm", new Dictionary<string, object?> { ["mode"] = "full" },
            DateTimeOffset.UtcNow, CancellationToken.None);

        result.Success.ShouldBeFalse();
        result.MessageKey.ShouldBe("sim.errors.zonesOpen");
        result.MessageArgs!["zones"].ShouldBe("Zone 001-01, Zone 001-03");
        result.MessageArgs["count"].ShouldBe(2);
    }

    [Fact]
    public void SIM_U_025_Event_sequence_numbers_strictly_increasing()
    {
        var settings = new SimulatorSettings(Profile: SiteProfile.Custom, Doors: 1);
        var site = new SimulatedSite(settings);

        ulong seq1 = site.EmitEvent("door-0001", "ev1", new Dictionary<string, object?>(), DateTimeOffset.UtcNow);
        ulong seq2 = site.EmitEvent("door-0001", "ev2", new Dictionary<string, object?>(), DateTimeOffset.UtcNow);
        ulong seq3 = site.EmitEvent("door-0001", "ev3", new Dictionary<string, object?>(), DateTimeOffset.UtcNow);

        seq2.ShouldBeGreaterThan(seq1);
        seq3.ShouldBeGreaterThan(seq2);
    }

    [Fact]
    public async Task SIM_U_026_Catch_up_returns_events_after_cursor_once()
    {
        var time = TestTime.CreateProvider();
        var json = JsonSerializer.SerializeToElement(new { mode = "embedded", doors = 1 });
        var context = new TestConnectorContext(json, time);

        var connector = new SimulatorConnector();
        await connector.InitializeAsync(context, CancellationToken.None);
        // No StartAsync: the background connect loop runs its own catch-up, which would race with
        // the explicit CatchUpAsync below and report ev2/ev3 twice. Catch-up needs only InitializeAsync.

        var site = connector.EmbeddedSite!;
        ulong seq1 = site.EmitEvent("door-0001", "ev1", new Dictionary<string, object?>(), time.GetUtcNow());
        ulong seq2 = site.EmitEvent("door-0001", "ev2", new Dictionary<string, object?>(), time.GetUtcNow());
        ulong seq3 = site.EmitEvent("door-0001", "ev3", new Dictionary<string, object?>(), time.GetUtcNow());

        context.Sink.Events.Clear();
        await context.Store.SetAsync("cursor", BitConverter.GetBytes(seq1), CancellationToken.None);

        await connector.CatchUpAsync(CancellationToken.None);

        context.Sink.Events.Count(e => e.EventPath == "ev2").ShouldBe(1);
        context.Sink.Events.Count(e => e.EventPath == "ev3").ShouldBe(1);
        context.Sink.Events.Any(e => e.EventPath == "ev1").ShouldBeFalse();

        var newCursor = await context.Store.GetAsync("cursor", CancellationToken.None);
        BitConverter.ToUInt64(newCursor!).ShouldBe(seq3);

        var eventsAfterOld = site.GetEventsAfter(0);
        eventsAfterOld.Count.ShouldBe(3);
    }

    [Fact]
    public async Task SIM_U_027_Cursor_saved_only_after_flush()
    {
        var time = TestTime.CreateProvider();
        var json = JsonSerializer.SerializeToElement(new { mode = "embedded", doors = 1 });
        var context = new TestConnectorContext(json, time);

        var connector = new SimulatorConnector();
        await connector.InitializeAsync(context, CancellationToken.None);
        await connector.StartAsync(CancellationToken.None);

        connector.EmbeddedSite!.EmitEvent("door-0001", "ev1", new Dictionary<string, object?>(), time.GetUtcNow());

        await connector.CatchUpAsync(CancellationToken.None);

        context.Store.FlushCountAtLastSave.ShouldBeGreaterThan(0);
        context.Store.FlushCountAtLastSave.ShouldBe(context.Sink.FlushCount);
    }

    [Fact]
    public async Task SIM_U_041_Embedded_reports_before_the_import_name_the_server_of_their_device()
    {
        var ct = TestContext.Current.CancellationToken;
        var site = new SimulatedSite(new SimulatorSettings(Profile: SiteProfile.Custom, Doors: 101, Areas: 1));
        Emit(site, "door-0101", "first");
        var (connector, context) = await EmbeddedAsync(site);

        await connector.RefreshAsync(RefreshScope.All, ct);
        await connector.CatchUpAsync(ct);

        context.Sink.Events.Single().Device.ShouldBe(new DeviceKey("sim-ctrl-02", "door-0101"));
        var known = (await connector.DescribeAsync(ct)).Devices.Select(d => new DeviceKey(d.ServerNativeId, d.NativeId)).ToHashSet();
        context.Sink.Properties.ShouldNotBeEmpty();
        context.Sink.Properties.Select(r => r.Device).Distinct().ShouldBeSubsetOf(known);
    }

    [Fact]
    public async Task SIM_U_039_Events_held_when_the_connection_stops_are_caught_up_once_and_no_other()
    {
        var ct = TestContext.Current.CancellationToken;
        var site = new SimulatedSite(new SimulatorSettings(Profile: SiteProfile.Custom, Doors: 2));

        // Before the connector exists: it reports live events itself.
        Emit(site, "door-0001", "held1");
        Emit(site, "door-0002", "known1");
        Emit(site, "door-0001", "held2");
        var last = Emit(site, "door-0002", "known2");
        var (first, context) = await EmbeddedAsync(site);
        context.Sink.Hold(_newDoor);

        await first.CatchUpAsync(ct);

        context.Sink.Events.Select(e => e.EventPath).ShouldBe(["held1", "known1", "held2", "known2"]);
        BitConverter.ToUInt64((await context.Store.GetAsync(EventCursor.Key, ct))!).ShouldBe(last, "one unknown device does not hold back the cursor");
        await first.CatchUpAsync(ct);
        context.Sink.Events.Count.ShouldBe(4, "still held by this sink: not reported again");

        // Stop (or crash) within the hold: the sink drops what it holds.
        context.Sink.Close();
        await first.DisposeAsync();
        context.Sink.Events.Clear();
        Emit(site, "door-0002", "known3");
        var (second, _) = await EmbeddedAsync(site, context);
        await second.CatchUpAsync(ct);

        context.Sink.Events.Select(e => e.EventPath).ShouldBe(["held1", "held2", "known3"], "the lost events once, the delivered ones not again");
        (await context.Store.GetAsync(EventCursor.HeldKey, ct)).ShouldBe([]);
        var (third, _) = await EmbeddedAsync(site, context);
        await third.CatchUpAsync(ct);
        context.Sink.Events.Count.ShouldBe(3);
    }

    [Fact]
    public async Task SIM_U_040_Held_events_that_settle_are_not_caught_up_again()
    {
        var ct = TestContext.Current.CancellationToken;
        var site = new SimulatedSite(new SimulatorSettings(Profile: SiteProfile.Custom, Doors: 2));
        var held = Emit(site, "door-0001", "held1");
        var (first, context) = await EmbeddedAsync(site);
        context.Sink.Hold(_newDoor);
        await first.CatchUpAsync(ct);
        (await context.Store.GetAsync(EventCursor.HeldKey, ct)).ShouldBe(BitConverter.GetBytes(held));

        // Imported, or dropped as unknown for good: done either way.
        context.Sink.Settle(_newDoor);

        (await context.Store.GetAsync(EventCursor.HeldKey, ct)).ShouldBe([]);
        var (second, _) = await EmbeddedAsync(site, context);
        await second.CatchUpAsync(ct);
        context.Sink.Events.Count.ShouldBe(1);
    }

    private static readonly DeviceKey _newDoor = new("sim-ctrl-01", "door-0001");

    private static ulong Emit(SimulatedSite site, string device, string name) =>
        site.EmitEvent(device, name, new Dictionary<string, object?>(), TestTime.CreateProvider().GetUtcNow());

    private static async Task<(SimulatorConnector Connector, TestConnectorContext Context)> EmbeddedAsync(SimulatedSite site, TestConnectorContext? context = null)
    {
        context ??= new TestConnectorContext(JsonSerializer.SerializeToElement(new { mode = "embedded", doors = 2 }), TestTime.CreateProvider());
        var connector = new SimulatorConnector(site);
        (await connector.InitializeAsync(context, CancellationToken.None)).IsSuccess.ShouldBeTrue();
        return (connector, context);
    }
}
