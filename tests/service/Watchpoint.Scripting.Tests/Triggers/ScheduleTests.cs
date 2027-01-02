using Shouldly;
using Watchpoint.Registry.Contracts;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.Internal.Triggers;
using Watchpoint.Scripting.Tests.Gateway;
using Xunit;

namespace Watchpoint.Scripting.Tests.Triggers;

/// <summary>Times that start a script (SCR §8).</summary>
[Trait("layer", "U")]
[Trait("spec", "SCR")]
public sealed class ScheduleTests : IDisposable
{
    private static readonly object _evening = new { cron = "0 20 * * 1-5" };

    private readonly TriggerHarness _h = new();
    private readonly FakeTimes _times = new();
    private readonly FakeLogger<ScheduleTriggers> _log = new();
    private readonly ScheduleTriggers _schedules;

    public ScheduleTests() => _schedules = new ScheduleTriggers(_h.Table, _h.Calls, _times, _h.Site.Calendars, new SiteZone(_h.Site.Registry), _log);

    public void Dispose()
    {
        _schedules.Dispose();
        _h.Dispose();
    }

    [Fact]
    public void SCR_U_149_A_time_starts_the_handlers_with_the_planned_time_and_the_edge()
    {
        _h.Site.Calendars.Active["office"] = true;
        _h.Script(("schedule", _evening), ("schedule", new { calendar = "office", edge = "both" }), ("schedule", new { calendar = "office", edge = "end" }), ("schedule", _evening));

        _times.Registered.Values.Select(r => r.Times).ShouldBe([new ScriptTimes.Cron("0 20 * * 1-5", "Europe/Paris"), new ScriptTimes.Calendar("office", "both"), new ScriptTimes.Calendar("office", "end")]);
        var at = _h.Site.Time.GetUtcNow().AddMinutes(-1);
        _times.Come(new ScriptTimes.Cron("0 20 * * 1-5", "Europe/Paris"), at);
        var started = _h.Host.Take();
        started.Select(s => (s.Handler, s.Depth)).ShouldBe([("h0", 1), ("h3", 1)]);
        started[0].Told.GetRawText().ShouldBe("""{"time":"2026-12-24T11:59:00.000Z","edge":null}""");

        // Where one period ends and the next begins at once, each handler still hears what it asked for.
        _times.Come(new ScriptTimes.Calendar("office", "end"), at);
        _times.Come(new ScriptTimes.Calendar("office", "both"), at);
        _h.Site.Calendars.Active["office"] = false;
        _times.Come(new ScriptTimes.Calendar("office", "both"), at);
        _h.Host.Take().Select(s => (s.Handler, s.Told.GetProperty("edge").GetString())).ShouldBe([("h2", "end"), ("h1", "start"), ("h1", "end")]);
    }

    [Fact]
    public void SCR_U_150_Another_version_keeps_the_schedules_it_shares_and_a_script_that_is_gone_keeps_none()
    {
        var script = _h.Script(("schedule", _evening), ("schedule", new { cron = "5 * * * *" }));
        var before = _times.Registered.ToDictionary();

        // The same schedule in another place, and a new one.
        _h.Table.Set(script with { Version = 2 }, ["""{"id":"n0","kind":"schedule","args":[{"cron":"7 * * * *"}]}""", """{"id":"n1","kind":"schedule","args":[{"cron":"0 20 * * 1-5"}]}"""]);
        _times.Registered.Count.ShouldBe(2);
        var shared = _times.Registered.Keys.Intersect(before.Keys).ShouldHaveSingleItem();
        _times.Registered[shared].ShouldBe(before[shared], "the clock goes on with what it knows of it");
        _times.Come(new ScriptTimes.Cron("0 20 * * 1-5", "Europe/Paris"), _h.Site.Time.GetUtcNow());
        _h.Host.Take().ShouldHaveSingleItem().Handler.ShouldBe("n1");

        _h.Table.Remove(script.ScriptId);
        _times.Registered.ShouldBeEmpty();
        _h.Script(("schedule", _evening));
        _times.Registered.Keys.ShouldNotContain(shared, "each script has its own");
        _schedules.Dispose();
        _times.Registered.ShouldBeEmpty();
    }

    [Fact]
    public void SCR_U_151_A_new_time_zone_of_the_site_moves_the_schedules()
    {
        _h.Script(("schedule", _evening));
        var key = _times.Registered.Keys.ShouldHaveSingleItem();

        _h.Site.Registry.Site = _h.Site.Registry.Site with { DefaultTimezone = "Africa/Casablanca" };
        _schedules.Register();

        var (after, registered) = _times.Registered.ShouldHaveSingleItem();
        (after, registered.Times).ShouldBe((key, new ScriptTimes.Cron("0 20 * * 1-5", "Africa/Casablanca")));
    }

    [Fact]
    public void SCR_U_152_A_schedule_that_never_comes_and_an_unknown_calendar_are_told_once()
    {
        _times.Refused = "0 0 30 2 *";
        _h.Script(("schedule", new { cron = "0 0 30 2 *" }), ("schedule", new { calendar = "none", edge = "start" }), ("schedule", _evening));
        _schedules.Register();

        _log.Entries.Select(e => e[(e.IndexOf('v', StringComparison.Ordinal))..]).ShouldBe(["v1: its handler on.schedule never starts: never", "v1: its handler on.schedule does not start until the site has what it names: there is no calendar none"]);
        // The calendar can still come: the clock looks for it.
        _times.Registered.Values.Select(r => r.Times).ShouldBe([new ScriptTimes.Calendar("none", "start"), new ScriptTimes.Cron("0 20 * * 1-5", "Europe/Paris")]);
    }
}

/// <summary>A clock whose times come when the test says so.</summary>
internal sealed class FakeTimes : IScriptTimes
{
    public Dictionary<string, (ScriptTimes Times, Action<DateTimeOffset> Came)> Registered { get; } = [];

    public string? Refused { get; set; }

    public void Come(ScriptTimes times, DateTimeOffset at) => Registered.Values.Single(r => r.Times == times).Came(at);

    public string? Refusal(ScriptTimes times) => times is ScriptTimes.Cron cron && cron.Expression == Refused ? "never" : null;

    public IDisposable Register(string key, ScriptTimes times, Action<DateTimeOffset> came)
    {
        Registered.Add(key, (times, came));
        return new Registration(this, key);
    }

    private sealed class Registration(FakeTimes times, string key) : IDisposable
    {
        public void Dispose() => times.Registered.Remove(key).ShouldBeTrue();
    }
}
