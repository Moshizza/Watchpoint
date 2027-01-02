using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Time;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Reports.Contracts;
using Watchpoint.Reports.Internal;
using Watchpoint.Reports.Internal.Rendering;
using Watchpoint.Reports.Internal.Runs;
using Watchpoint.Reports.Internal.Schedules;
using Watchpoint.Reports.Internal.Storage;
using Watchpoint.Scheduling.Contracts;
using Watchpoint.Testing.Identity;
using Watchpoint.Testing.Time;
using Xunit;
using TestIds = Watchpoint.Testing.Ids.TestIds;

namespace Watchpoint.Reports.Tests;

/// <summary>Schedules (spec RPT §8). It is 24 December 2026, 21:00 in Paris.</summary>
public sealed class ScheduleTests : IDisposable
{
    private static readonly string[] _all = ["reports.run", "reports.schedule", "alarms.view"];

    private readonly FakeSource _source = new("test", R.Columns, "alarms.view") { Rows = [[null, "Door 1", null, 1L, 1L, null]] };
    private readonly MemoryTemplates _db = new();
    private readonly TestClock _clock = new(R.Now);
    private readonly Files _files = new();
    private readonly People _people = new();
    private readonly FakeAudit _audit = new();
    private readonly Calendars _calendars = new();
    private readonly Pause _pause = new();
    private readonly Contacts _contacts = new();
    private readonly Outbox _outbox = new();
    private readonly ReportDelivery _delivery;
    private readonly ReportQueue _queue = new();
    private readonly ScheduleSignal _signal = new();
    private readonly TemplateStore _templates;
    private readonly ReportService _reports;
    private readonly RunStore _runs;
    private readonly RunService _maker;
    private readonly ScheduleStore _store;
    private readonly ScheduleService _service;

    public ScheduleTests()
    {
        foreach (var rights in _people.Rights.Values)
        {
            rights.UnionWith(_all);
        }

        _people.Rights[TestIds.User(9)].Add("reports.schedule.manage");
        _db.Add(TestIds.User(50).Value, R.Template(new TableBlock("t", R.Data())));
        _templates = new TemplateStore(_db);
        var executor = R.Executor([_source], _clock, new OpeningHours());
        var audit = new ReportAudit(executor, _audit, new FakeUserNames());
        _reports = new ReportService(_templates, executor, new HtmlRenderer(new ReportTexts()), _clock, audit);
        _runs = new RunStore(_db);
        var node = new ReportsNode(TestIds.User(99).Value);
        _maker = new RunService(_reports, executor, new HtmlRenderer(new ReportTexts()), new CsvRenderer(new ReportTexts()), new XlsxRenderer(new ReportTexts()), PdfTests.New("none"), audit, _queue, _runs, _files, new Jobs(),
            _people, _people, _clock, node, NullLogger<RunService>.Instance);
        _store = new ScheduleStore(_db);
        _service = new ScheduleService(_store, _runs, _reports, executor, new ScheduleTimes(new OpeningHours()), _signal, _people, _people, new FakeUserNames(), _audit, node, _clock, NullLogger<ScheduleService>.Instance, _calendars, _pause, _contacts);
        _delivery = new ReportDelivery(_runs, _store, _files, executor, new ReportTexts(), _people, _people, _audit, _clock, NullLogger<ReportDelivery>.Instance, _outbox, _contacts);
    }

    public void Dispose()
    {
        _reports.Dispose();
        _templates.Dispose();
        _queue.Dispose();
        _signal.Dispose();
        _db.Dispose();
    }

    private static ScheduleDocument Daily(params int[] recipients) => new("Every morning", "site.test", new() { ["range"] = R.Json("""{"relative":"yesterday"}""") }, new CronTrigger("0 6 * * *"),
        [ReportFormat.Csv], null, "Europe/Paris", [.. (recipients is [] ? [1] : recipients).Select(n => TestIds.User(n).Value)]);

    private async Task<Schedule> CreateAsync(ScheduleDocument? document = null, int user = 1) => (await _service.CreateAsync(document ?? Daily(), true, _people.Reader(user), R.Ct)).ShouldBeSuccess();

    private Task DueAsync(Schedule schedule, DateTimeOffset at, bool catchUp = false) =>
        _service.DueAsync(schedule.Id, new ScheduleDue(at, _clock.GetUtcNow(), catchUp), R.Ct);

    private async Task<List<RunRecord>> RunsAsync(Schedule schedule) => [.. (await _runs.OfScheduleAsync(schedule.Id, R.Ct)).OrderBy(r => r.ScheduledAt).ThenBy(r => r.Reader)];

    private async Task MakeAllAsync()
    {
        while (await _runs.NextScheduledAsync(R.Ct) is { } run)
        {
            await _maker.MakeAsync(run, R.Ct);
        }
    }

    [Fact]
    public async Task RPT_U_085_Schedules_are_used_when_one_is_switched_on()
    {
        (await _store.AnyEnabledAsync(R.Ct)).ShouldBeFalse();
        await _store.AddAsync((await CreateAsync()) with { Id = Guid.NewGuid(), Enabled = false }, R.Ct);
        (await _store.AnyEnabledAsync(R.Ct)).ShouldBeTrue();
        await _db.CreateDbContext().Schedules.Where(s => s.Enabled).ExecuteDeleteAsync(R.Ct);
        (await _store.AnyEnabledAsync(R.Ct)).ShouldBeFalse();
    }

    [Theory]
    [InlineData("0 6 * * *", "Europe/Paris", "2026-12-25T05:00:00Z")]
    [InlineData("0 6 * * *", "UTC", "2026-12-25T06:00:00Z")]
    [InlineData("30 7 * * MON", "Europe/Paris", "2026-12-28T06:30:00Z")]
    public void RPT_U_033_A_cron_expression_is_in_the_time_zone_of_the_schedule(string expression, string zone, string expected) =>
        new ScheduleTimes().Next(new CronTrigger(expression), zone, R.Now).ShouldBe(DateTimeOffset.Parse(expected, System.Globalization.CultureInfo.InvariantCulture));

    [Fact]
    public void RPT_U_033_The_edges_of_a_calendar()
    {
        var times = new ScheduleTimes(new OpeningHours());
        var today = new DateTimeOffset(2026, 12, 24, 0, 0, 0, TimeSpan.Zero);
        times.Next(new CalendarTrigger("opening", PeriodEdge.Start), "UTC", today).ShouldBe(today.AddHours(8));
        times.Next(new CalendarTrigger("opening", PeriodEdge.End), "UTC", today).ShouldBe(today.AddHours(18));
        times.Latest(new CalendarTrigger("opening", PeriodEdge.End), "UTC", today.AddDays(-3), today.AddHours(12)).ShouldBe(today.AddDays(-1).AddHours(18));
        times.Next(new CalendarTrigger("gone", PeriodEdge.End), "UTC", today).ShouldBeNull();
    }

    [Theory]
    [InlineData("0 6 * * *", null)]
    [InlineData("0 * * * *", null)]
    [InlineData("0 2,3 * * *", null)]
    [InlineData("0,30 6 * * *", "too_often")]
    [InlineData("* * * * *", "too_often")]
    [InlineData("0 0 31 2 *", "never")]
    [InlineData("0 0 6 * * *", "cron")]
    [InlineData("at six", "cron")]
    public void RPT_U_033_A_schedule_makes_at_most_one_report_per_hour(string expression, string? problem) => ScheduleTimes.Problem(expression, R.Now).ShouldBe(problem);

    [Fact]
    public async Task RPT_U_048_Each_recipient_gets_a_run_with_their_own_rights_once()
    {
        var schedule = await CreateAsync(Daily(1, 2, 3), user: 9);
        _people.Rights[TestIds.User(2)].Remove("alarms.view");
        var due = R.Now.AddHours(9);
        _clock.Advance(TimeSpan.FromHours(9));
        await DueAsync(schedule, due);
        await DueAsync(schedule, due); // SCH may bring a time twice.
        await MakeAllAsync();
        await DueAsync(schedule, due);

        var runs = await RunsAsync(schedule);
        runs.Select(r => (r.Reader, (ReportRunStatus)r.Status, r.Error, r.ScheduledAt)).ShouldBe(
        [
            (TestIds.User(1).Value, ReportRunStatus.Succeeded, null, due), (TestIds.User(2).Value, ReportRunStatus.Failed, "reports.datasource.forbidden", due),
            (TestIds.User(3).Value, ReportRunStatus.Succeeded, null, due),
        ]);
        _files.Stored.Select(f => f.New.CreatedBy).ShouldBe([TestIds.User(1), TestIds.User(3)], ignoreOrder: true);
        _source.Contexts.Select(c => c.Reader.UserId).ShouldBe([TestIds.User(1), TestIds.User(3)], ignoreOrder: true);
        var after = (await _store.FindAsync(schedule.Id, R.Ct))!;
        (after.LastRunAt, after.Problem, after.Version).ShouldBe((due, null, 1));
    }

    [Fact]
    public async Task RPT_U_034_A_missed_time_is_made_up_for_once_with_its_own_range()
    {
        // The node was down for three days.
        var schedule = await CreateAsync();
        _clock.Advance(TimeSpan.FromDays(3));
        await DueAsync(schedule, new DateTimeOffset(2026, 12, 25, 5, 0, 0, TimeSpan.Zero), catchUp: true);
        var run = (await RunsAsync(schedule)).ShouldHaveSingleItem();
        run.ScheduledAt.ShouldBe(new DateTimeOffset(2026, 12, 27, 5, 0, 0, TimeSpan.Zero));
        var range = R.Json(run.Parameters).GetProperty("range");
        range.GetProperty("from").GetDateTimeOffset().ShouldBe(new DateTimeOffset(2026, 12, 25, 23, 0, 0, TimeSpan.Zero));
        range.GetProperty("to").GetDateTimeOffset().ShouldBe(new DateTimeOffset(2026, 12, 26, 23, 0, 0, TimeSpan.Zero));

        // Older than a day, or before it was set: not made.
        var weekly = await CreateAsync(Daily() with { Trigger = new CronTrigger("0 6 * * MON") });
        _clock.Advance(TimeSpan.FromDays(6));
        await DueAsync(weekly, new DateTimeOffset(2026, 12, 28, 5, 0, 0, TimeSpan.Zero), catchUp: true);
        (await RunsAsync(weekly)).ShouldBeEmpty();
        var late = await CreateAsync();
        await DueAsync(late, _clock.GetUtcNow().AddHours(-1), catchUp: true);
        await DueAsync(late, _clock.GetUtcNow().AddHours(-1));
        (await RunsAsync(late)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("reports.run")]
    [InlineData("reports.schedule")]
    [InlineData("reports.schedule.manage")]
    [InlineData("alarms.view")]
    public async Task RPT_U_035_A_schedule_stops_when_its_owner_lacks_a_right(string lost)
    {
        var schedule = await CreateAsync(Daily(1, 9), user: 9);
        if (lost == "disabled")
        {
            _people.Disabled.Add(TestIds.User(9));
        }
        else
        {
            _people.Rights[TestIds.User(9)].Remove(lost);
        }

        _clock.Advance(TimeSpan.FromHours(9));
        await DueAsync(schedule, _clock.GetUtcNow());
        (await RunsAsync(schedule)).ShouldBeEmpty();
        var after = (await _store.FindAsync(schedule.Id, R.Ct))!;
        (after.Enabled, after.Problem, after.Version).ShouldBe((false, "reports.schedule.owner_rights", 2));
        _audit.Written.Select(a => a.Action.Value).ShouldBe(["reports.scheduleCreated", "reports.scheduleStopped"]);

        // Who has the rights again switches it on; what was due meanwhile is not made up for.
        _people.Disabled.Clear();
        _people.Rights[TestIds.User(9)].Add(lost);
        var on = (await _service.UpdateAsync(schedule.Id, schedule.Document, true, 2, _people.Reader(9), R.Ct)).ShouldBeSuccess();
        (on.Enabled, on.Problem, on.ArmedAt).ShouldBe((true, null, _clock.GetUtcNow()));
    }

    [Fact]
    public async Task RPT_U_039_Own_schedules_and_those_of_everybody()
    {
        var mine = await CreateAsync();
        var other = await CreateAsync(Daily(2) with { Name = "Second" }, user: 2);
        (await _service.ListAsync(false, _people.Reader(1), R.Ct)).ShouldBeSuccess().Select(s => s.Id).ShouldBe([mine.Id]);
        (await _service.ListAsync(true, _people.Reader(1), R.Ct)).ShouldFailWith("common.forbidden");
        (await _service.ListAsync(true, _people.Reader(9), R.Ct)).ShouldBeSuccess().Select(s => s.Id).ShouldBe([mine.Id, other.Id]);
        (await _service.GetAsync(other.Id, _people.Reader(1), R.Ct)).ShouldFailWith("reports.schedule.not_found");
        (await _service.UpdateAsync(other.Id, Daily(), true, 1, _people.Reader(1), R.Ct)).ShouldFailWith("reports.schedule.not_found");
        (await _service.DeleteAsync(other.Id, _people.Reader(1), R.Ct)).ShouldFailWith("reports.schedule.not_found");
        (await _service.RunNowAsync(other.Id, _people.Reader(1), R.Ct)).ShouldFailWith("reports.schedule.not_found");
        (await _service.RunsAsync(other.Id, _people.Reader(1), R.Ct)).ShouldFailWith("reports.schedule.not_found");

        // For other people only with the right to manage all.
        (await _service.CreateAsync(Daily(1, 2), true, _people.Reader(1), R.Ct)).ShouldFailWith("common.forbidden").Args["permission"]!.ToString().ShouldBe("reports.schedule.manage");
        (await _service.UpdateAsync(mine.Id, Daily(1, 2), true, 1, _people.Reader(1), R.Ct)).ShouldFailWith("common.forbidden");

        // Switching it off leaves the owner; any other change makes the person who made it the owner.
        var off = (await _service.UpdateAsync(other.Id, other.Document, false, 1, _people.Reader(9), R.Ct)).ShouldBeSuccess();
        (off.Owner, off.Enabled, off.Version).ShouldBe((TestIds.User(2), false, 2));
        var taken = (await _service.UpdateAsync(other.Id, other.Document with { Formats = [ReportFormat.Html] }, true, 2, _people.Reader(9), R.Ct)).ShouldBeSuccess();
        (taken.Owner, taken.Version).ShouldBe((TestIds.User(9), 3));
        (await _service.UpdateAsync(other.Id, other.Document, true, 2, _people.Reader(9), R.Ct)).ShouldFailWith("common.version.conflict");
        (await _service.GetAsync(other.Id, _people.Reader(2), R.Ct)).ShouldFailWith("reports.schedule.not_found");

        (await _service.DeleteAsync(other.Id, _people.Reader(9), R.Ct)).IsSuccess.ShouldBeTrue();
        (await _store.FindAsync(other.Id, R.Ct)).ShouldBeNull();
        _audit.Written.Select(a => a.Action.Value).ShouldBe(["reports.scheduleCreated", "reports.scheduleCreated", "reports.scheduleChanged", "reports.scheduleChanged", "reports.scheduleDeleted"]);
    }

    [Fact]
    public async Task RPT_U_039_A_wrong_schedule_is_refused()
    {
        async Task Refused(ScheduleDocument document, string code, int user = 9) => (await _service.CreateAsync(document, true, _people.Reader(user), R.Ct)).ShouldFailWith(code);
        await Refused(Daily() with { Name = " " }, "common.validation.failed");
        await Refused(Daily() with { Name = new string('x', 101) }, "common.validation.failed");
        await Refused(Daily() with { Formats = [] }, "common.validation.failed");
        await Refused(Daily() with { Recipients = [] }, "common.validation.failed");
        await Refused(Daily([.. Enumerable.Range(1, 21)]), "common.validation.failed");
        await Refused(Daily() with { Recipients = [People.Unknown.Value] }, "common.not_found");
        await Refused(Daily() with { TimeZone = "Mars" }, "reports.parameter.invalid");
        await Refused(Daily() with { Trigger = new CronTrigger("* * * * *") }, "reports.schedule.invalid");
        await Refused(Daily() with { Trigger = new CalendarTrigger("gone", PeriodEdge.End) }, "reports.schedule.calendar_unknown");
        await Refused(Daily() with { Parameters = new() { ["range"] = R.Json("""{"relative":"previousCalendarPeriod:gone"}""") } }, "reports.schedule.calendar_unknown");
        await Refused(Daily() with { Parameters = new() { ["range"] = R.Json("1") } }, "reports.parameter.invalid");
        await Refused(Daily() with { Template = "site.none" }, "reports.template.not_found");
        _people.Rights[TestIds.User(4)].Remove("alarms.view");
        await Refused(Daily(4), "reports.datasource.forbidden", 4);
        _calendars.Held.ShouldBe(0);
        (await _store.ListAsync(null, R.Ct)).ShouldBeEmpty();

        for (var i = 0; i < ScheduleService.MaxPerOwner; i++)
        {
            await CreateAsync();
        }

        await Refused(Daily(), "reports.schedule.too_many", 1);
    }

    [Fact]
    public async Task RPT_U_049_The_calendars_of_schedules_are_kept()
    {
        var schedule = await CreateAsync(Daily() with { Trigger = new CalendarTrigger("opening", PeriodEdge.End), Parameters = new() { ["range"] = R.Json("""{"relative":"previousCalendarPeriod:shifts"}""") } });
        await CreateAsync();
        (await new ScheduleCalendars(_store).GetReferencesAsync(R.Ct)).Select(r => (r.Calendar, r.Kind, r.Id, r.Name, r.PersonalTo))
            .ShouldBe([("opening", "reports.schedule", schedule.Id, "Every morning", null), ("shifts", "reports.schedule", schedule.Id, "Every morning", null)]);
        _calendars.Held.ShouldBe(0);
    }

    [Fact]
    public async Task RPT_U_040_Run_now()
    {
        var schedule = await CreateAsync(Daily(1, 2), user: 9);
        await _service.UpdateAsync(schedule.Id, schedule.Document, false, 1, _people.Reader(9), R.Ct);
        (await _service.RunNowAsync(schedule.Id, _people.Reader(9), R.Ct)).ShouldBeSuccess().Count.ShouldBe(2);
        _clock.Advance(TimeSpan.FromSeconds(5));
        (await _service.RunNowAsync(schedule.Id, _people.Reader(9), R.Ct)).ShouldFailWith("reports.busy");
        await MakeAllAsync();
        (await _service.RunNowAsync(schedule.Id, _people.Reader(9), R.Ct)).ShouldBeSuccess().Count.ShouldBe(2);
        (await _service.RunsAsync(schedule.Id, _people.Reader(9), R.Ct)).ShouldBeSuccess().Count.ShouldBe(4);

        // Deleted: what waits is not made, what is made stays.
        (await _service.DeleteAsync(schedule.Id, _people.Reader(9), R.Ct)).IsSuccess.ShouldBeTrue();
        (await _runs.NextScheduledAsync(R.Ct)).ShouldBeNull();
        (await RunsAsync(schedule)).ShouldAllBe(r => r.Status == (short)ReportRunStatus.Succeeded);
        _files.Stored.Count.ShouldBe(2);
    }

    [Fact]
    public async Task RPT_U_052_The_licence_pauses_the_schedules()
    {
        var schedule = await CreateAsync();
        _pause.Paused = true;
        _clock.Advance(TimeSpan.FromHours(9));
        await DueAsync(schedule, _clock.GetUtcNow());
        (await RunsAsync(schedule)).ShouldBeEmpty();
        var after = (await _store.FindAsync(schedule.Id, R.Ct))!;
        (after.Enabled, after.Problem, after.LastRunAt).ShouldBe((true, "reports.schedule.paused", _clock.GetUtcNow()));

        // By hand it goes on.
        _clock.Advance(TimeSpan.FromMinutes(1));
        (await _service.RunNowAsync(schedule.Id, _people.Reader(1), R.Ct)).ShouldBeSuccess().Count.ShouldBe(1);
        await MakeAllAsync();

        _pause.Paused = false;
        _clock.Advance(TimeSpan.FromDays(1));
        await DueAsync(schedule, _clock.GetUtcNow());
        (await RunsAsync(schedule)).Count.ShouldBe(2);
        (await _store.FindAsync(schedule.Id, R.Ct))!.Problem.ShouldBeNull();
    }

    [Fact]
    public async Task RPT_U_048_What_cannot_be_made_is_noted_and_the_schedule_goes_on()
    {
        var schedule = await CreateAsync();
        await using (var db = _db.CreateDbContext())
        {
            await db.Templates.ExecuteDeleteAsync(R.Ct);
        }

        await _templates.LoadAsync(R.Ct);
        _clock.Advance(TimeSpan.FromHours(9));
        await DueAsync(schedule, _clock.GetUtcNow());
        var after = (await _store.FindAsync(schedule.Id, R.Ct))!;
        (after.Enabled, after.Problem, after.LastRunAt).ShouldBe((true, "reports.template.not_found", _clock.GetUtcNow()));
        (await RunsAsync(schedule)).ShouldBeEmpty();
    }

    [Fact]
    public async Task RPT_U_050_A_node_that_stops_leaves_its_reports_to_the_next()
    {
        var schedule = await CreateAsync(Daily(1, 2), user: 9);
        var asked = new TaskCompletionSource();
        _source.Answer = R.Never(asked);
        await _service.RunNowAsync(schedule.Id, _people.Reader(9), R.Ct);
        await using (var first = Worker())
        {
            first.Start();
            await asked.Task.WaitAsync(R.Ct);
        }

        (await RunsAsync(schedule)).Select(r => ((ReportRunStatus)r.Status, r.Attempt)).ShouldBe([(ReportRunStatus.Running, 1), (ReportRunStatus.Queued, 0)], ignoreOrder: true);

        // A restart ends the runs of people, not these.
        await _runs.CleanAsync(TestIds.User(99).Value, _clock.GetUtcNow(), RunService.Retention, R.Ct);
        _source.Answer = null;
        var idle = new IdleClock(_clock);
        await using (var second = Worker(idle))
        {
            second.Start();
            await idle.Idle.WaitAsync(R.Ct);
        }

        (await RunsAsync(schedule)).ShouldAllBe(r => r.Status == (short)ReportRunStatus.Succeeded && r.Error == null);
        _files.Stored.Count.ShouldBe(2);
    }

    [Fact]
    public async Task RPT_U_050_A_report_begun_too_often_ends_and_a_late_node_changes_nothing()
    {
        var schedule = await CreateAsync();
        await _service.RunNowAsync(schedule.Id, _people.Reader(1), R.Ct);
        RunRecord? slow = null;
        for (var i = 1; i <= ScheduleWorker.MaxAttempts; i++)
        {
            var run = (await _runs.NextScheduledAsync(R.Ct)).ShouldNotBeNull();
            (await _runs.StartedAsync(run, TestIds.User(i).Value, _clock.GetUtcNow(), R.Ct)).ShouldBeTrue();
            (await _runs.StartedAsync(run, TestIds.User(i).Value, _clock.GetUtcNow(), R.Ct)).ShouldBeFalse();
            slow ??= run;
            await _runs.RequeueAsync(ScheduleWorker.MaxAttempts, _clock.GetUtcNow(), R.Ct);
        }

        await _runs.FinishedAsync(slow!, _clock.GetUtcNow(), [], 1, null, R.Ct);
        (await _runs.NextScheduledAsync(R.Ct)).ShouldBeNull();
        var end = (await RunsAsync(schedule)).ShouldHaveSingleItem();
        ((ReportRunStatus)end.Status, end.Error, end.Attempt).ShouldBe((ReportRunStatus.Failed, "reports.interrupted", 3));
    }

    [Fact]
    public async Task RPT_U_050_Two_nodes_that_get_the_same_time_make_it_once()
    {
        var schedule = await CreateAsync();
        RunRecord Row() => new() { Id = Guid.CreateVersion7(), Template = "site.test", Reader = TestIds.User(1).Value, Schedule = schedule.Id, ScheduledAt = R.Now, QueuedAt = R.Now };
        var first = Row();
        (await _runs.AddScheduledAsync([first], R.Ct)).ShouldBe([first.Id]);
        (await _runs.AddScheduledAsync([Row()], R.Ct)).ShouldBe([first.Id]);
    }

    [Fact]
    public async Task RPT_U_051_The_triggers_follow_the_schedules()
    {
        var triggers = new Triggers();
        using var owner = new ScheduleTriggers(_store, _service, triggers);
        var schedule = await CreateAsync();
        await owner.RegisterAsync(R.Ct);
        await owner.RegisterAsync(R.Ct);
        triggers.Log.ShouldBe(["+0 6 * * *"]);
        var changed = (await _service.UpdateAsync(schedule.Id, schedule.Document with { Trigger = new CronTrigger("0 7 * * *") }, true, 1, _people.Reader(1), R.Ct)).ShouldBeSuccess();
        triggers.Log.ShouldBe(["+0 6 * * *", "+0 7 * * *"]);
        await _service.UpdateAsync(schedule.Id, changed.Document with { Name = "Other" }, true, 2, _people.Reader(1), R.Ct);
        await owner.RegisterAsync(R.Ct);
        triggers.Log.ShouldBe(["+0 6 * * *", "+0 7 * * *"]);

        _clock.Advance(TimeSpan.FromHours(10));
        await triggers.Callback!(new ScheduleDue(_clock.GetUtcNow(), _clock.GetUtcNow(), false), R.Ct);
        (await RunsAsync(schedule)).Count.ShouldBe(1);
        await _service.UpdateAsync(schedule.Id, changed.Document with { Name = "Other" }, false, 3, _people.Reader(1), R.Ct);
        triggers.Log[^1].ShouldBe("-");
    }

    private async Task<Schedule> SendAsync(ScheduleDocument document, int user = 9)
    {
        var schedule = await CreateAsync(document, user);
        _clock.Advance(TimeSpan.FromHours(9));
        await DueAsync(schedule, _clock.GetUtcNow());
        await MakeAllAsync();
        await _delivery.SendAsync(R.Ct);
        return schedule;
    }

    [Fact]
    public async Task RPT_U_053_Each_user_gets_a_message_with_a_link_once()
    {
        var schedule = await SendAsync(Daily(1, 2));
        var runs = await RunsAsync(schedule);
        _outbox.Sent.Select(s => (s.Kind, s.Recipients.ShouldHaveSingleItem(), s.Context.Page, s.Attachments)).ShouldBe(runs.Select(r =>
            (NotificationKind.ReportReady, (RecipientRef)new RecipientRef.User(UserId.From(r.Reader)), (string?)("/reports/runs/" + r.Id), (IReadOnlyList<FileId>?)null)), ignoreOrder: true);
        var model = _outbox.Sent[0].Model;
        (model.GetProperty("report").GetProperty("name").GetString(), model.GetProperty("report").GetProperty("period").GetString(), model.TryGetProperty("link", out _)).ShouldBe(("Every morning", "24 Dec 2026", false));

        // A node that stopped before it wrote down that it was sent: the next one asks again, with the same ids.
        await using (var db = _db.CreateDbContext())
        {
            await db.Runs.ExecuteUpdateAsync(s => s.SetProperty(r => r.DeliveredAt, (DateTimeOffset?)null), R.Ct);
        }

        await _delivery.SendAsync(R.Ct);
        _outbox.Sent.Count.ShouldBe(2);
        (await _runs.UndeliveredAsync(R.Ct)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(ReportDelivery.MaxAttached, true)]
    [InlineData(ReportDelivery.MaxAttached + 1, false)]
    public async Task RPT_U_036_The_files_are_attached_when_asked_for_and_not_too_large(long size, bool attached)
    {
        _files.Size = size;
        await SendAsync(Daily(1) with { Attach = true });
        (_outbox.Sent.ShouldHaveSingleItem().Attachments?.Count).ShouldBe(attached ? 1 : null);
        _outbox.Sent[0].Context.Page.ShouldNotBeNull();
    }

    [Fact]
    public async Task RPT_U_054_External_contacts_get_the_report_of_the_owner_by_e_mail()
    {
        var schedule = await SendAsync(Daily(1) with { Contacts = [Contacts.Insurer, Contacts.Landlord] });
        (await RunsAsync(schedule)).Select(r => r.Reader).ShouldBe([TestIds.User(1).Value, TestIds.User(9).Value]);
        var outside = _outbox.Sent.Where(s => s.Recipients[0] is RecipientRef.Contact).ToList();
        outside.Select(s => ((RecipientRef.Contact)s.Recipients.ShouldHaveSingleItem()).Id.Value).ShouldBe([Contacts.Insurer, Contacts.Landlord]);
        _outbox.Sent.Count.ShouldBe(3); // The owner is not a recipient.
        var own = _files.Stored.Single(f => f.New.CreatedBy == TestIds.User(9)).Info.Id;
        foreach (var message in outside)
        {
            message.Attachments.ShouldBe([own]);
            message.Channels.ShouldBe([ChannelKind.Email]);
            message.Context.Page.ShouldBeNull();
            message.Model.GetProperty("link").EnumerateObject().ShouldBeEmpty();
            message.Model.GetProperty("report").GetProperty("period").GetString().ShouldBe("24/12/2026");
        }

        var records = _audit.Written.Where(a => a.Action.Value == "reports.sentExternal").ToList();
        records.Select(a => a.Objects[1].Id).ShouldBe([Contacts.Insurer, Contacts.Landlord]);
        records[0].Details!.Value.GetProperty("owner").GetGuid().ShouldBe(TestIds.User(9).Value);
        (await _store.FindAsync(schedule.Id, R.Ct))!.Problem.ShouldBeNull();
    }

    [Theory]
    [InlineData("large", "reports.delivery.too_large")]
    [InlineData("gone", "reports.delivery.not_sent")]
    [InlineData("channel", "reports.delivery.not_sent")]
    [InlineData("source", null)]
    [InlineData("manage", "reports.schedule.owner_rights")]
    public async Task RPT_U_054_What_does_not_reach_a_contact_is_told_to_the_owner(string what, string? problem)
    {
        var schedule = await CreateAsync(Daily(1) with { Contacts = [Contacts.Insurer] }, 9);
        _clock.Advance(TimeSpan.FromHours(9));
        await DueAsync(schedule, _clock.GetUtcNow());
        await MakeAllAsync();
        switch (what)
        {
            case "large":
                _files.Size = ReportDelivery.MaxAttached + 1;
                break;
            case "gone":
                _contacts.Known.Clear();
                break;
            case "channel":
                _outbox.NoChannel = true;
                break;
            default:
                _people.Rights[TestIds.User(9)].Remove(what == "source" ? "alarms.view" : "reports.schedule.manage");
                break;
        }

        await _delivery.SendAsync(R.Ct);
        _outbox.Sent.Count(s => s.Recipients[0] is RecipientRef.Contact).ShouldBe(what == "channel" ? 1 : 0);
        var told = _outbox.Sent.Single(s => s.Kind == NotificationKind.ReportFailed);
        (told.Recipients.ShouldHaveSingleItem(), told.Context.Page).ShouldBe((new RecipientRef.User(TestIds.User(9)), "/reports/schedules/" + schedule.Id));
        (await _store.FindAsync(schedule.Id, R.Ct))!.Problem.ShouldBe(problem);
    }

    [Fact]
    public async Task RPT_U_037_A_report_with_sensitive_data_or_about_persons_does_not_go_to_a_contact()
    {
        var document = Daily(1) with { Contacts = [Contacts.Insurer] };
        _source.Sensitive = true;
        (await _service.CreateAsync(document, true, _people.Reader(9), R.Ct)).ShouldFailWith("reports.delivery.personal_data_external");

        // One that became so later: the users get theirs, the contact nothing, also when it was made before.
        _source.Sensitive = false;
        var schedule = await CreateAsync(document, 9);
        _source.Sensitive = true;
        _clock.Advance(TimeSpan.FromHours(9));
        await DueAsync(schedule, _clock.GetUtcNow());
        (await RunsAsync(schedule)).ShouldHaveSingleItem().Reader.ShouldBe(TestIds.User(1).Value);
        (await _store.FindAsync(schedule.Id, R.Ct))!.Problem.ShouldBe("reports.delivery.personal_data_external");
        await MakeAllAsync();
        _source.Sensitive = false;
        _clock.Advance(TimeSpan.FromDays(1));
        await DueAsync(schedule, _clock.GetUtcNow());
        await MakeAllAsync();
        _source.Sensitive = true;
        await _delivery.SendAsync(R.Ct);
        _outbox.Sent.ShouldNotContain(s => s.Recipients[0] is RecipientRef.Contact);
        _outbox.Sent.Count(s => s.Kind == NotificationKind.ReportFailed).ShouldBe(1);
        (await _store.FindAsync(schedule.Id, R.Ct))!.Problem.ShouldBe("reports.delivery.personal_data_external");
    }

    [Fact]
    public async Task RPT_U_037_Contacts_need_the_right_to_manage_and_an_address()
    {
        async Task Refused(ScheduleDocument document, string code, int user = 9) => (await _service.CreateAsync(document, true, _people.Reader(user), R.Ct)).ShouldFailWith(code);
        await Refused(Daily(1) with { Contacts = [Contacts.Insurer] }, "common.forbidden", 1);
        await Refused(Daily(1) with { Contacts = [Contacts.NoEmail] }, "notifications.recipient.no_address");
        await Refused(Daily(1) with { Contacts = [TestIds.User(250).Value] }, "common.not_found");
        await Refused(Daily([.. Enumerable.Range(1, 20)]) with { Contacts = [Contacts.Insurer] }, "common.validation.failed");
        await CreateAsync(Daily() with { Recipients = [], Contacts = [Contacts.Insurer] }, 9);
    }

    [Fact]
    public async Task RPT_U_035_The_owner_is_told_once_a_day_that_a_report_is_missing()
    {
        _people.Rights[TestIds.User(2)].Remove("alarms.view");
        var schedule = await SendAsync(Daily(1, 2));
        _outbox.Sent.Select(s => (s.Kind.Value, s.Recipients[0])).ShouldBe([("report.ready", new RecipientRef.User(TestIds.User(1))), ("report.failed", new RecipientRef.User(TestIds.User(9)))]);
        _clock.Advance(TimeSpan.FromHours(1));
        await DueAsync(schedule, _clock.GetUtcNow());
        await MakeAllAsync();
        await _delivery.SendAsync(R.Ct);
        _outbox.Sent.Count(s => s.Kind == NotificationKind.ReportFailed).ShouldBe(1);
        (await _store.NoticesAsync(R.Ct)).ShouldBeEmpty();
        _clock.Advance(TimeSpan.FromDays(1));
        await DueAsync(schedule, _clock.GetUtcNow());
        await MakeAllAsync();
        await _delivery.SendAsync(R.Ct);
        _outbox.Sent.Count(s => s.Kind == NotificationKind.ReportFailed).ShouldBe(2);
    }

    [Fact]
    public async Task RPT_U_035_Who_manages_the_schedules_is_told_that_one_stopped()
    {
        _people.Rights[TestIds.User(8)].Add("reports.schedule.manage");
        var schedule = await CreateAsync();
        _people.Rights[TestIds.User(1)].Remove("alarms.view");
        _clock.Advance(TimeSpan.FromHours(9));
        await DueAsync(schedule, _clock.GetUtcNow());
        await _delivery.SendAsync(R.Ct);
        await _delivery.SendAsync(R.Ct);
        var told = _outbox.Sent.ShouldHaveSingleItem();
        told.Kind.ShouldBe(NotificationKind.ReportStopped);
        told.Recipients.ShouldBe([new RecipientRef.User(TestIds.User(1)), new RecipientRef.User(TestIds.User(8)), new RecipientRef.User(TestIds.User(9))], ignoreOrder: true);
    }

    [Fact]
    public async Task RPT_U_053_A_message_that_cannot_be_sent_waits_and_keeps_no_other_back()
    {
        _outbox.Down = s => s.Recipients[0] == new RecipientRef.User(TestIds.User(1));
        await SendAsync(Daily(1, 2));
        _outbox.Sent.ShouldHaveSingleItem().Recipients[0].ShouldBe(new RecipientRef.User(TestIds.User(2)));
        (await _runs.UndeliveredAsync(R.Ct)).ShouldHaveSingleItem().Reader.ShouldBe(TestIds.User(1).Value);
        _outbox.Down = _ => false;
        await _delivery.SendAsync(R.Ct);
        _outbox.Sent.Count.ShouldBe(2);
    }

    [Fact]
    public async Task RPT_U_053_A_message_that_is_refused_for_good_is_given_up_after_a_day()
    {
        _outbox.Down = s => s.Recipients[0] == new RecipientRef.User(TestIds.User(1));
        var schedule = await SendAsync(Daily(1, 2));
        _clock.Advance(ReportDelivery.GiveUp);
        await _delivery.SendAsync(R.Ct);
        (await _runs.UndeliveredAsync(R.Ct)).ShouldHaveSingleItem();
        _clock.Advance(TimeSpan.FromSeconds(1));
        await _delivery.SendAsync(R.Ct);
        (await _runs.UndeliveredAsync(R.Ct)).ShouldBeEmpty();
        (await _store.FindAsync(schedule.Id, R.Ct))!.Problem.ShouldBe("reports.delivery.not_sent");
        _outbox.Sent.Select(s => (s.Kind.Value, s.Recipients[0])).ShouldBe([("report.ready", new RecipientRef.User(TestIds.User(2))), ("report.failed", new RecipientRef.User(TestIds.User(9)))]);
    }

    [Fact]
    public async Task RPT_U_053_The_worker_sends_what_it_made()
    {
        var schedule = await CreateAsync();
        await _service.RunNowAsync(schedule.Id, _people.Reader(1), R.Ct);
        var idle = new IdleClock(_clock);
        await using (var worker = Worker(idle))
        {
            worker.Start();
            await idle.Idle.WaitAsync(R.Ct);
        }

        _outbox.Sent.ShouldHaveSingleItem().Kind.ShouldBe(NotificationKind.ReportReady);
    }

    [Fact]
    public async Task RPT_U_055_The_people_to_choose_have_a_name_and_no_address()
    {
        var recipients = new ScheduleRecipients(_people, _clock, _contacts);
        async Task<Page<ScheduleRecipient>> Ask(string? text = null, Guid[]? ids = null, int limit = 100, string? cursor = null) =>
            (await recipients.ListAsync(text, ids ?? [], new PageRequest(limit, cursor), R.Ct)).ShouldBeSuccess();
        _people.Disabled.Add(TestIds.User(4));
        var all = (await Ask()).Items;
        all.Count.ShouldBe(29 + 3);
        all.ShouldNotContain(r => r.Id == TestIds.User(4).Value);
        all.Where(r => r.Kind == "contact").Select(r => (r.Name, r.HasEmail)).ShouldBe([("Landlord", true), ("Nobody", false), ("Émile, insurer", true)], ignoreOrder: true);

        (await Ask("emile")).Items.ShouldHaveSingleItem().Id.ShouldBe(Contacts.Insurer);
        (await Ask("site.test")).Items.ShouldBeEmpty(); // An address is not searched either.
        (await Ask(ids: [TestIds.User(1).Value, TestIds.User(4).Value, Contacts.Landlord])).Items.Select(r => r.Id).ShouldBe([TestIds.User(1).Value, Contacts.Landlord], ignoreOrder: true);

        List<Guid> paged = [];
        string? next = null;
        do
        {
            var page = await Ask(limit: 10, cursor: next);
            paged.AddRange(page.Items.Select(r => r.Id));
            next = page.NextCursor;
        }
        while (next is not null);
        paged.ShouldBe(all.Select(r => r.Id));
        (await recipients.ListAsync(null, [], new PageRequest(10, "x"), R.Ct)).ShouldFailWith("common.cursor.invalid");
    }

    [Fact]
    public void RPT_U_068_The_persons_and_groups_a_report_can_be_about_have_a_name_and_no_more()
    {
        var groups = new FakeGroups();
        var night = groups.Add(R.Text("Night shift", "Équipe de nuit"), TestIds.User(1));
        groups.Add(R.Text("Day shift", "Équipe de jour"));
        var people = new ReportPeople(_people, groups);
        people.Users(null, [], new PageRequest(100)).ShouldBeSuccess().Items.Count.ShouldBe(30);
        people.Users(null, [TestIds.User(3).Value], new PageRequest(100)).ShouldBeSuccess().Items.ShouldHaveSingleItem().ShouldBe(new ReportPerson(TestIds.User(3).Value, "U"));
        people.Groups("fr", "equipe de nuit", [], new PageRequest(100)).ShouldBeSuccess().Items.ShouldHaveSingleItem().ShouldBe(new ReportPerson(night, "Équipe de nuit"));
        people.Groups("en", null, [], new PageRequest(1)).ShouldBeSuccess().ShouldSatisfyAllConditions(p => p.Items[0].Name.ShouldBe("Day shift"), p => p.NextCursor.ShouldNotBeNull());
        new ReportPeople(_people).Groups("en", null, [], new PageRequest(1)).ShouldBeSuccess().Items.ShouldBeEmpty();
    }

    private ScheduleWorker Worker(TimeProvider? time = null) => new(new AlwaysHeldLeaseGate(), _runs, _maker, _delivery, _signal, time ?? _clock, NullLogger<ScheduleWorker>.Instance);

    /// <summary>Says when the worker has nothing to do: it waits for its interval.</summary>
    private sealed class IdleClock(TimeProvider clock) : TimeProvider
    {
        private readonly TaskCompletionSource _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Idle => _idle.Task;

        public override DateTimeOffset GetUtcNow() => clock.GetUtcNow();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = clock.CreateTimer(callback, state, dueTime, period);
            if (dueTime == ScheduleWorker.Interval)
            {
                _idle.TrySetResult();
            }

            return timer;
        }
    }

    private sealed class Triggers : IScheduleTriggers
    {
        public List<string> Log { get; } = [];

        public Func<ScheduleDue, CancellationToken, ValueTask>? Callback { get; private set; }

        public IDisposable Register(string key, ScheduleTrigger trigger, string timeZone, Func<ScheduleDue, CancellationToken, ValueTask> due)
        {
            Log.Add("+" + ((CronTrigger)trigger).Expression);
            Callback = due;
            return new Registration(Log);
        }

        private sealed class Registration(List<string> log) : IDisposable
        {
            public void Dispose() => log.Add("-");
        }
    }

    private sealed class Pause : ISchedulePause
    {
        public bool Paused { get; set; }
    }

    /// <summary>The calendars <c>opening</c> and <c>shifts</c> exist.</summary>
    private sealed class Calendars : ICalendarUsage
    {
        public int Held { get; private set; }

        public bool Exists(string calendarKey, IReadOnlyCollection<DraftEntry> draft) => calendarKey is "opening" or "shifts";

        public Result<IDisposable> Begin(IEnumerable<string> calendarKeys, IReadOnlyCollection<DraftEntry> draft)
        {
            if (calendarKeys.FirstOrDefault(k => !Exists(k, draft)) is { } gone)
            {
                return Error.NotFound("scheduling.calendar.not_found", ("calendar", gone));
            }

            Held++;
            return new Lease(this);
        }

        private sealed class Lease(Calendars calendars) : IDisposable
        {
            public void Dispose() => calendars.Held--;
        }
    }
}
