using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using NodaTime;
using Shouldly;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Engine;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Scheduling;
using Xunit;

namespace Watchpoint.Automations.Tests;

/// <summary>Starts by the clock and by maintenance (spec AUT §6).</summary>
public sealed class ScheduleTests : IDisposable
{
    private readonly EngineSite _s = new();
    private readonly CalendarService _calendars = new(NullLogger<CalendarService>.Instance);
    private readonly InMemoryTriggerStateStore _state = new();
    private readonly List<IDisposable> _open = [];

    private Harness H => _s.Harness;

    public void Dispose()
    {
        _open.ForEach(o => o.Dispose());
        _s.Dispose();
    }

    private static DateTimeOffset At(int day, int hour, int minute = 0, int month = 12, int year = 2026) => new(year, month, day, hour, minute, 0, TimeSpan.Zero);

    private Task<AutomationId> PublishAsync(string trigger, Action<JsonObject>? change = null, string key = "clock", AutomationId? replaces = null) => _s.PublishAsync(d =>
    {
        d["trigger"] = JsonNode.Parse(trigger);
        d["nodes"] = JsonNode.Parse("""[ { "id": "done", "type": "end", "message": "{{trigger.time}}" } ]""");
        d["edges"] = new JsonArray();
        change?.Invoke(d);
    }, key, replaces);

    /// <summary>The time triggers of a node: they fire at once.</summary>
    private Task<TimeTriggerService> ClockAsync(EngineNode node)
    {
        var triggers = new TimeTriggerService(H.Time, _calendars, _state, new DefaultLocationGeoProvider(), NullLogger<TimeTriggerService>.Instance, new Inline());
        var schedules = node.Schedules(new Times(triggers), new Calendars(_calendars), H.Registry);
        _open.AddRange([schedules, triggers]);
        schedules.Register();
        return Task.FromResult(triggers);
    }

    /// <summary>The callbacks run at once on the thread of the test.</summary>
    private sealed class Inline : ITriggerDispatcher
    {
        public bool TryDispatch(string owner, Func<Task> work)
        {
            _ = work();
            return true;
        }
    }

    private List<StartRequestedBody> Asked() => _s.Bodies<StartRequestedBody>(AutomationRecords.StartRequested);

    private List<DateTimeOffset> Times() => [.. Asked().Select(a => a.At)];

    [Fact]
    public async Task AUT_U_152_Times_are_read_and_what_never_comes_is_refused()
    {
        List<string> Problems(string trigger) => [.. H.Compile(H.Document(d =>
        {
            d["trigger"] = JsonNode.Parse(trigger);
            d["concurrency"] = JsonNode.Parse("""{"policy":"skipIfRunning"}""");
            d["nodes"] = JsonNode.Parse("""[ { "id": "done", "type": "end", "message": "{{trigger.time}}" } ]""");
            d["edges"] = new JsonArray();
        })).Problems.Lines()];

        Problems("""{"kind":"schedule","when":"cron","cron":"0 18 * * 1-5"}""").ShouldBeEmpty();
        Problems("""{"kind":"schedule","when":"calendar","calendar":"office-hours","edge":"both"}""").ShouldBeEmpty();
        Problems("""{"kind":"schedule","when":"sun","event":"sunset","offset":"-PT15M","latitude":33.57,"longitude":-7.59}""").ShouldBeEmpty();
        Problems("""{"kind":"maintenance","changes":["started","ended"]}""").ShouldBeEmpty();

        Problems("""{"kind":"schedule","when":"cron","cron":"every day"}""").ShouldHaveSingleItem().ShouldEndWith("/trigger/cron");
        Problems("""{"kind":"schedule","when":"cron","cron":"0 0 30 2 *"}""").ShouldBe(["aut.trigger.never /trigger/cron"]);
        Problems("""{"kind":"schedule","when":"sun","event":"sunrise","latitude":90,"longitude":0}""").ShouldBe(["aut.trigger.never /trigger/latitude"]);
        Problems("""{"kind":"schedule","when":"calendar","calendar":"gone","edge":"start"}""").ShouldBe(["aut.calendar.unknown /trigger/calendar"]);
        Problems("""{"kind":"schedule","when":"sun","event":"sunset","offset":"PT13H","latitude":91,"longitude":"west"}""").Count.ShouldBe(3);
        Problems("""{"kind":"schedule","when":"cron","cron":"0 18 * * *","calendar":"office-hours"}""").ShouldHaveSingleItem().ShouldEndWith("/trigger/calendar");
        Problems("""{"kind":"schedule"}""").ShouldNotBeEmpty();
        Problems("""{"kind":"maintenance","changes":[]}""").ShouldNotBeEmpty();

        // No device is behind such a start.
        var document = H.Document(d =>
        {
            d["trigger"] = JsonNode.Parse("""{"kind":"schedule","when":"calendar","calendar":"office-hours","edge":"both"}""");
            d["concurrency"] = JsonNode.Parse("""{"policy":"skipIfRunning"}""");
            d["nodes"] = JsonNode.Parse("""
                [ { "id": "ask", "type": "if", "condition": "trigger.edge == 'end' && device.name == 'x'" }, { "id": "done", "type": "end", "message": "{{trigger.deviceName}}" } ]
                """);
            d["edges"] = JsonNode.Parse("""[ { "from": "ask", "to": "done", "branch": "then" } ]""");
        });
        H.Compile(document).Problems.Lines().ShouldBe(["aut.placeholder.unknown /nodes/0/condition", "aut.placeholder.unknown /nodes/1/message"], ignoreOrder: true);

        // A calendar an automation starts by is in use like one it names in an expression.
        document["nodes"] = JsonNode.Parse("""[ { "id": "done", "type": "end" } ]""");
        document["edges"] = new JsonArray();
        H.Uses.ReferencesIn(Harness.Entry(document)).ShouldHaveSingleItem().Calendar.ShouldBe("office-hours");
        (await H.ValidateAsync(document)).Lines().ShouldBeEmpty();
    }

    [Fact]
    public async Task AUT_U_153_A_time_comes_and_the_automation_runs_once_whoever_fires_it()
    {
        H.Registry.Site = H.Registry.Site with { DefaultTimezone = "Europe/Paris" };
        var id = await PublishAsync("""{"kind":"schedule","when":"cron","cron":"5 13 * * *"}""");
        await using var engine = await EngineNode.CreateAsync(_s);
        await using var other = await EngineNode.CreateAsync(_s);
        engine.WriteHistoryWithLease();
        await ClockAsync(engine);
        await ClockAsync(other);
        await _s.PassAsync(TimeSpan.FromMinutes(4), TimeSpan.FromSeconds(10));
        Asked().ShouldBeEmpty();
        await _s.PassAsync(TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(10));
        await _s.UntilAsync(() => _s.Ended().Count == 1, "it is 13:05 in Paris");

        var start = _s.Bodies<RunStartedBody>(AutomationRecords.RunStarted).ShouldHaveSingleItem().Start;
        (start.Automation, start.RequestedAt, start.Chain.Count).ShouldBe((id, At(24, 12, 5), 0));
        start.Trigger.ShouldBe(new Dictionary<string, WpValue> { ["time"] = WpValue.Timestamp(At(24, 12, 5)) });
        await _s.UntilAsync(() => _s.History.Runs.Values.Any(r => r.FinishedAt is not null), "it is in the list");
        (_s.History.Runs.Values.Single().Kind, _s.History.Runs.Values.Single().StartedBy).ShouldBe(("schedule", null));
    }

    [Theory]
    [InlineData("30 2 * * *", 2027, 3, 28, "2027-03-28T01:00")] // 02:30 does not exist: right after the gap, at 03:00
    [InlineData("30 2 * * *", 2027, 10, 31, "2027-10-31T00:30")] // 02:30 comes twice: the first one
    public async Task AUT_U_154_The_hour_that_is_missing_and_the_one_that_comes_twice(string cron, int year, int month, int day, string expected)
    {
        H.Registry.Site = H.Registry.Site with { DefaultTimezone = "Europe/Paris" };
        H.Time.SetUtcNow(At(day, 0, 0, month, year).AddHours(-1));
        await PublishAsync($$"""{"kind":"schedule","when":"cron","cron":"{{cron}}"}""");
        await using var node = await EngineNode.CreateAsync(_s);
        await ClockAsync(node);
        await _s.PassAsync(TimeSpan.FromHours(12), TimeSpan.FromMinutes(5));
        await _s.UntilAsync(() => Asked().Count > 0, "asked for");
        Times().ShouldBe([DateTimeOffset.Parse(expected + "Z", System.Globalization.CultureInfo.InvariantCulture)]);
    }

    [Fact]
    public async Task AUT_U_155_After_a_stop_only_what_is_young_runs_and_what_was_left_out_is_seen()
    {
        await PublishAsync("""{"kind":"schedule","when":"cron","cron":"0 * * * *"}""");
        await using var first = await EngineNode.CreateAsync(_s);
        await ClockAsync(first);
        Dispose(_open);

        // Two minutes after the hour: that one is young enough, the three before it are not.
        H.Time.Advance(new TimeSpan(4, 2, 0));
        await using var second = await EngineNode.CreateAsync(_s);
        second.WriteHistoryWithLease();
        await ClockAsync(second);
        await _s.UntilAsync(() => _s.Ended().Count == 1, "it runs");
        Times().ShouldBe([At(24, 16)]);
        var line = second.Logs.WithEventId(2918).ShouldHaveSingleItem().Properties;
        (line["Key"], line["Count"], line["Since"], line["At"]).ShouldBe(("auto-clock", 3, At(24, 13), At(24, 16)));
        Dispose(_open);

        // Half an hour after it: it does not run, and the list says which one it was.
        H.Time.SetUtcNow(At(24, 18, 30));
        await ClockAsync(second);
        await _s.UntilAsync(() => _s.History.Runs.Count == 2 && _s.History.Runs.Values.All(r => r.FinishedAt is not null), "in the list");
        _s.History.Runs.Values.Single(r => r.Error is not null).ShouldSatisfyAllConditions(
            r => r.Error.ShouldBe(AutomationErrors.StartTooOld), r => r.RequestedAt.ShouldBe(At(24, 18)), r => r.Kind.ShouldBe("schedule"));
        _s.Ended().Count.ShouldBe(1);
    }

    [Fact]
    public async Task AUT_U_156_What_is_off_changed_or_gone_does_not_start()
    {
        var hourly = """{"kind":"schedule","when":"cron","cron":"0 * * * *"}""";
        var id = await PublishAsync(hourly);
        await using var node = await EngineNode.CreateAsync(_s);
        var clock = await ClockAsync(node);
        clock.NextFire("automations", id.Value.ToString("D")).ShouldBe(At(24, 13));

        // Off for three hours, on again: the times of these hours are nobody's.
        await PublishAsync(hourly, d => d["enabled"] = false, replaces: id);
        await node.ReloadAsync();
        clock.NextFire("automations", id.Value.ToString("D")).ShouldBeNull();
        await _s.PassAsync(new TimeSpan(3, 30, 0), TimeSpan.FromMinutes(5));
        await PublishAsync(hourly, replaces: id);
        await node.ReloadAsync();
        await _s.PassAsync(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(1));
        Asked().ShouldBeEmpty();
        node.Logs.WithEventId(2918).ShouldBeEmpty();

        // Other times count at once, and another time zone too.
        await PublishAsync("""{"kind":"schedule","when":"cron","cron":"45 17 * * *"}""", replaces: id);
        await node.ReloadAsync();
        clock.NextFire("automations", id.Value.ToString("D")).ShouldBe(At(24, 17, 45));
        H.Registry.Site = H.Registry.Site with { DefaultTimezone = "Europe/Paris" };
        await node.ReloadAsync();
        clock.NextFire("automations", id.Value.ToString("D")).ShouldBe(At(24, 16, 45));

        H.Store.Rows.Remove(id.Value);
        await node.ReloadAsync();
        clock.NextFire("automations", id.Value.ToString("D")).ShouldBeNull();
    }

    [Fact]
    public async Task AUT_U_157_The_edges_of_a_calendar_and_the_sun_start_too()
    {
        _calendars.Upsert(new Calendar(CalendarId.New(), "office-hours", LocalizedName.Of("Office"), "UTC",
            new Dictionary<IsoDayOfWeek, IReadOnlyList<TimeRange>> { [IsoDayOfWeek.Thursday] = [new TimeRange(new LocalTime(13, 0), new LocalTime(14, 0))] }, [], [], null, null, 1)).IsSuccess.ShouldBeTrue();
        var office = await PublishAsync("""{"kind":"schedule","when":"calendar","calendar":"office-hours","edge":"both"}""", key: "office");
        var sun = await PublishAsync("""{"kind":"schedule","when":"sun","event":"sunset","offset":"-PT2H","latitude":33.5731,"longitude":-7.5898}""", key: "sun");
        await using var node = await EngineNode.CreateAsync(_s);
        await ClockAsync(node);
        await _s.PassAsync(TimeSpan.FromHours(4), TimeSpan.FromMinutes(2));
        await _s.UntilAsync(() => Asked().Count == 3, "three times");

        Asked().Where(a => a.Automation == office).Select(a => (a.At, a.Trigger["edge"].AsString())).ShouldBe([(At(24, 13), "start"), (At(24, 14), "end")]);

        // The sun sets in Casablanca at about 17:30 UTC that day.
        Asked().Single(a => a.Automation == sun).At.ShouldBe(At(24, 15, 30), TimeSpan.FromMinutes(3));
    }

    [Fact]
    public async Task AUT_U_158_Maintenance_starts_the_automations_it_concerns_once()
    {
        var room = LocationId.New();
        H.Registry.Parents[room] = H.BuildingA;
        async Task PublishFor(string key, LocationId? place, string changes = "\"started\",\"ended\"") => await PublishAsync($$"""{"kind":"maintenance","changes":[{{changes}}]}""", d =>
        {
            if (place is { } at)
            {
                d["location"] = at.Value.ToString();
            }

            d["nodes"] = JsonNode.Parse($$$"""[ { "id": "done", "type": "end", "message": "{{{key}}} {{trigger.change}} {{trigger.wholeSite}}" } ]""");
        }, key);
        await PublishFor("all", null);
        await PublishFor("a", H.BuildingA, "\"ended\"");
        await PublishFor("room", room);
        await PublishFor("b", H.BuildingB);
        List<string> Said() => [.. _s.Bodies<RunFinishedBody>(AutomationRecords.RunFinished).Select(f => f.Message!).Order(StringComparer.Ordinal)];

        // A period began while nobody ran the automations: the node that begins finds it.
        _s.Maintenance.Happened.Add(new MaintenanceHappened(Guid.NewGuid(), MaintenanceEdge.Started, H.Time.GetUtcNow().AddMinutes(-20), []));
        H.Time.Advance(TimeSpan.FromMinutes(1));
        var period = Guid.NewGuid();
        _s.Maintenance.Happened.Add(new MaintenanceHappened(period, MaintenanceEdge.Started, H.Time.GetUtcNow(), [H.BuildingA]));
        H.Time.Advance(TimeSpan.FromMinutes(1));
        await using var node = await EngineNode.CreateAsync(_s);
        node.WriteHistoryWithLease();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Harness.Ct);
        var starts = node.MaintenanceStarts(_s).RunAsync(stop.Token);
        await _s.UntilAsync(() => _s.Ended().Count == 2, "the whole site and the room");
        Said().ShouldBe(["all started false", "room started false"]);

        // It ends in the room only by name; the building is concerned all the same.
        _s.Maintenance.Happens(new MaintenanceHappened(period, MaintenanceEdge.Ended, H.Time.GetUtcNow(), [room]));
        await _s.UntilAsync(() => _s.Ended().Count == 5, "and those that wait for the end");
        Said().ShouldBe(["a ended false", "all ended false", "all started false", "room ended false", "room started false"]);

        // The next node looks at the same changes again: they had their runs.
        await stop.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(starts);
        await node.StopAsync();
        await using var next = await EngineNode.CreateAsync(_s);
        next.WriteHistoryWithLease();
        using var end = CancellationTokenSource.CreateLinkedTokenSource(Harness.Ct);
        starts = next.MaintenanceStarts(_s).RunAsync(end.Token);

        // The whole site, and paused: it does not start what it pauses.
        _s.Maintenance.Paused.Add(null);
        _s.Maintenance.Happens(new MaintenanceHappened(Guid.NewGuid(), MaintenanceEdge.Started, H.Time.GetUtcNow(), []));
        await _s.UntilAsync(() => _s.Skipped().Count == 3, "refused");
        _s.Skipped().Distinct().ShouldBe([AutomationErrors.StartMaintenance]);
        _s.Ended().Count.ShouldBe(5);
        await _s.UntilAsync(() => _s.History.Runs.Values.Count(r => r.FinishedAt is not null) == 8, "all in the list");
        _s.History.Runs.Values.Select(r => r.Kind).Distinct().ShouldBe(["maintenance"]);
        await end.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(starts);
    }

    private static void Dispose(List<IDisposable> open)
    {
        open.ForEach(o => o.Dispose());
        open.Clear();
    }

    private sealed class Calendars(CalendarService calendars) : IActiveCalendars
    {
        public bool IsActive(string calendar, DateTimeOffset at) => calendars.IsActive(calendar, at);
    }
}
