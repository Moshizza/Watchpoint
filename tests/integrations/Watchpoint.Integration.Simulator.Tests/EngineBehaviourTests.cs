using System.Text.Json;
using Shouldly;
using Watchpoint.Integration.Simulator.Engine;
using Watchpoint.Integration.Simulator.Engine.Behaviours;
using Watchpoint.Kernel.Testing;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.Integration.Simulator.Tests;

public sealed class EngineBehaviourTests
{
    [Fact]
    public void SIM_U_007_Door_passage_sequence()
    {
        var settings = new SimulatorSettings(Profile: SiteProfile.Custom, Doors: 1, Activity: SiteActivity.Stress);
        var site = new SimulatedSite(settings);

        var events = new List<SimEventRecord>();
        var changes = new List<SimChangeRecord>();
        site.EventEmitted += e => events.Add(e);
        site.ChangeEmitted += c => changes.Add(c);

        var time = TestTime.CreateProvider();
        bool granted = false;
        for (int i = 0; i < 50; i++)
        {
            time.Advance(TimeSpan.FromMilliseconds(250));
            site.Tick(TimeSpan.FromMilliseconds(250), time.GetUtcNow());
            if (events.Any(e => e.Event == "accessEvents.granted"))
            {
                granted = true;
                break;
            }
        }

        granted.ShouldBeTrue();
        changes.Any(c => c.Props.TryGetValue("doorPosition.position", out var pos) && (string?)pos == "open").ShouldBeTrue();

        time.Advance(TimeSpan.FromSeconds(10));
        site.Tick(TimeSpan.FromSeconds(10), time.GetUtcNow());

        var doorState = site.GetDeviceState("door-0001");
        doorState!.Properties["doorPosition.position"].ShouldBe("closed");
    }

    [Fact]
    public void SIM_U_034_Reader_battery_low_is_a_health_fault_not_a_property()
    {
        var settings = new SimulatorSettings(Profile: SiteProfile.Custom, Doors: 300, ReadersPerDoor: 1, Seed: 7);
        var site = new SimulatedSite(settings);
        var health = new List<SimHealthRecord>();
        site.HealthEmitted += h => health.Add(h);

        var time = TestTime.CreateProvider();
        time.Advance(TimeSpan.FromMilliseconds(250));
        site.Tick(TimeSpan.FromMilliseconds(250), time.GetUtcNow());

        // About 2 % of 300 readers report the health fault batteryLow at once; no reader has a battery property.
        var batteryLow = health.Where(h => h.Faults?.Contains("batteryLow") == true).ToList();
        batteryLow.Count.ShouldBeInRange(1, 20);
        batteryLow.ShouldAllBe(h => !h.IsServer && h.NativeId.Contains("-r", StringComparison.Ordinal) && h.Connectivity == "connected");
        site.GetSnapshot().Values.SelectMany(p => p.Keys).ShouldNotContain(k => k.StartsWith("battery.", StringComparison.Ordinal));

        // The fault is reported once, not at every tick.
        time.Advance(TimeSpan.FromMilliseconds(250));
        site.Tick(TimeSpan.FromMilliseconds(250), time.GetUtcNow());
        health.Count(h => h.Faults?.Contains("batteryLow") == true).ShouldBe(batteryLow.Count);
    }

    [Fact]
    public void SIM_U_008_Held_open_after_heldOpenAfter()
    {
        var settings = new SimulatorSettings(Profile: SiteProfile.Custom, Doors: 1);
        var site = new SimulatedSite(settings);

        var events = new List<SimEventRecord>();
        site.EventEmitted += e => events.Add(e);

        var time = TestTime.CreateProvider();
        var doorState = site.GetDeviceState("door-0001")!;
        doorState.IsHeldOpen = true;
        doorState.HeldOpenTimer = TimeSpan.FromSeconds(40);
        doorState.Properties["doorPosition.position"] = "heldOpen";
        site.EmitEvent("door-0001", "doorPosition.heldOpen", new Dictionary<string, object?>(), time.GetUtcNow());

        events.Any(e => e.Event == "doorPosition.heldOpen").ShouldBeTrue();
        doorState.Properties["doorPosition.position"].ShouldBe("heldOpen");

        time.Advance(TimeSpan.FromSeconds(45));
        site.Tick(TimeSpan.FromSeconds(45), time.GetUtcNow());

        doorState.Properties["doorPosition.position"].ShouldBe("closed");
    }

    [Fact]
    public void SIM_U_009_Forced_without_grant()
    {
        var settings = new SimulatorSettings(Profile: SiteProfile.Custom, Doors: 1);
        var site = new SimulatedSite(settings);

        var events = new List<SimEventRecord>();
        site.EventEmitted += e => events.Add(e);

        var time = TestTime.CreateProvider();
        var doorState = site.GetDeviceState("door-0001")!;
        doorState.IsForced = true;
        doorState.DoorCloseTimer = TimeSpan.FromSeconds(10);
        doorState.Properties["doorPosition.position"] = "forced";
        site.EmitEvent("door-0001", "doorPosition.forced", new Dictionary<string, object?>(), time.GetUtcNow());

        events.Any(e => e.Event == "doorPosition.forced").ShouldBeTrue();
        doorState.Properties["doorPosition.position"].ShouldBe("forced");

        time.Advance(TimeSpan.FromSeconds(15));
        site.Tick(TimeSpan.FromSeconds(15), time.GetUtcNow());

        doorState.Properties["doorPosition.position"].ShouldBe("closed");
    }

    [Fact]
    public void SIM_U_010_Activity_rates_within_tolerance()
    {
        var settings = new SimulatorSettings(Profile: SiteProfile.Custom, Doors: 50, Activity: SiteActivity.Busy, Seed: 12345);
        var site = new SimulatedSite(settings);

        int passages = 0;
        site.EventEmitted += e =>
        {
            if (e.Event == "accessEvents.granted") passages++;
        };

        var time = new DateTimeOffset(2026, 11, 10, 10, 0, 0, TimeSpan.Zero);
        var delta = TimeSpan.FromSeconds(1);
        int totalSeconds = 3600 * 2;

        for (int i = 0; i < totalSeconds; i++)
        {
            site.Tick(delta, time);
            time += delta;
        }

        double expected = 60.0 * 2 * 50;
        passages.ShouldBeInRange((int)(expected * 0.70), (int)(expected * 1.30));
    }

    [Fact]
    public void SIM_U_011_Busy_hours_vs_off_hours()
    {
        var settings = new SimulatorSettings(Profile: SiteProfile.Office, TimeZone: "UTC");
        var site = new SimulatedSite(settings);

        var busyTime = new DateTimeOffset(2026, 11, 10, 10, 0, 0, TimeSpan.Zero);
        var offTime = new DateTimeOffset(2026, 11, 10, 22, 0, 0, TimeSpan.Zero);

        site.IsBusyHour(busyTime).ShouldBeTrue();
        site.IsBusyHour(offTime).ShouldBeFalse();
    }

    [Fact]
    public void SIM_U_049_Stress_is_the_same_load_at_any_time()
    {
        var workday = new DateTimeOffset(2026, 11, 10, 10, 0, 0, TimeSpan.Zero);
        var sundayNight = new DateTimeOffset(2026, 11, 8, 2, 0, 0, TimeSpan.Zero);

        // The same seed: the same site twice.
        Passages(SiteActivity.Stress, sundayNight).ShouldBe(Passages(SiteActivity.Stress, workday));
        Passages(SiteActivity.Stress, sundayNight).ShouldBeGreaterThan(1000);
        Passages(SiteActivity.Busy, sundayNight).ShouldBeLessThan(Passages(SiteActivity.Busy, workday) / 3, "the others follow the hours");

        static int Passages(SiteActivity activity, DateTimeOffset start)
        {
            var site = new SimulatedSite(new SimulatorSettings(Profile: SiteProfile.Custom, Doors: 20, Activity: activity, TimeZone: "UTC", Seed: 12345));
            var passages = 0;
            site.EventEmitted += e => passages += e.Event == "accessEvents.granted" ? 1 : 0;
            for (var second = 0; second < 1800; second++)
            {
                site.Tick(TimeSpan.FromSeconds(1), start.AddSeconds(second));
            }

            return passages;
        }
    }

    [Fact]
    public void SIM_U_012_Area_arming_schedule()
    {
        var settings = new SimulatorSettings(Profile: SiteProfile.Office, Activity: SiteActivity.Calm);
        var site = new SimulatedSite(settings);
        site.PauseActivity();

        var areaState = site.GetDeviceState("area-001")!;
        areaState.AreaState = "arming";
        areaState.ExitDelayTimer = TimeSpan.FromSeconds(30);

        IntrusionBehaviour.TickArea(areaState, TimeSpan.FromSeconds(31), DateTimeOffset.UtcNow, ActivityRates.ForActivity(SiteActivity.Calm), 1.0, site);

        areaState.AreaState.ShouldBe("full");
        areaState.Properties["armable.armState"].ShouldBe("full");
    }

    [Fact]
    public void SIM_U_013_Zone_activation_while_armed_triggers_area_alarm()
    {
        var settings = new SimulatorSettings(Profile: SiteProfile.Office);
        var site = new SimulatedSite(settings);

        var areaState = site.GetDeviceState("area-001")!;
        areaState.AreaState = "full";
        areaState.Properties["armable.armState"] = "full";

        var events = new List<SimEventRecord>();
        site.EventEmitted += e => events.Add(e);

        var zoneState = site.GetDeviceState("zone-001-01")!;
        var time = TestTime.CreateProvider();
        var rates = ActivityRates.ForActivity(SiteActivity.Stress);

        // An hour-long tick makes the activation certain.
        IntrusionBehaviour.TickZone(zoneState, TimeSpan.FromHours(1), time.GetUtcNow(), rates, 1.0, site);

        areaState.AreaState.ShouldBe("alarm");
        areaState.Properties["armable.armState"].ShouldBe("alarm");
        events.Select(e => e.Event).ShouldBe(["zoneInput.activated"]);

        // Activations last at most 10 s.
        IntrusionBehaviour.TickZone(zoneState, TimeSpan.FromSeconds(11), time.GetUtcNow(), rates, 1.0, site);

        zoneState.Properties["zoneInput.state"].ShouldBe("normal");
        events.Select(e => e.Event).ShouldBe(["zoneInput.activated", "zoneInput.restored"]);
    }

    [Fact]
    public void SIM_U_014_Analog_thresholds_reached_by_heat_spike()
    {
        var settings = new SimulatorSettings(Profile: SiteProfile.Custom, Analogs: 1);
        var site = new SimulatedSite(settings);

        var anaState = site.GetDeviceState("ana-0001")!;
        anaState.HeatSpikeTimer = TimeSpan.FromMinutes(5);

        var time = new DateTimeOffset(2026, 11, 10, 14, 0, 0, TimeSpan.Zero);
        var rates = ActivityRates.ForActivity(SiteActivity.Normal);

        AnalogBehaviour.Tick(anaState, TimeSpan.FromSeconds(15), time, rates, 1.0, site);

        anaState.AnalogValue.ShouldBeGreaterThan(32.0);
        anaState.AnalogValue.ShouldBeGreaterThan(28.0);
    }

    [Fact]
    public async Task SIM_U_053_A_site_in_which_nothing_happens_leaves_no_silence_one_that_does_not_tick_does()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = TestTime.CreateProvider();
        var context = new TestConnectorContext(JsonSerializer.SerializeToElement(new { mode = "embedded", doors = 1, profile = "custom" }), time);
        await using var connector = new SimulatorConnector();
        await connector.InitializeAsync(context, ct);
        await connector.StartAsync(ct);
        var health = (TestConnectionHealth)context.Health;
        await Eventually.UntilAsync(() => health.Connected == 1, because: "connected", ct: ct);

        await Eventually.UntilAsync(async () =>
        {
            await ((TestConnectorScheduler)context.Scheduler).TriggerAsync(TimeSpan.FromMinutes(1), ct);
            return health.Connected >= 5;
        }, because: "signs of life", ct: ct);

        var before = health.Connected;
        for (var minute = 0; minute < 40; minute++)
        {
            time.Advance(TimeSpan.FromMinutes(1));
        }

        health.Connected.ShouldBe(before);
    }
}
