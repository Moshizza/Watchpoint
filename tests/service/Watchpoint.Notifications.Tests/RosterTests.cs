using System.Text.Json;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Channels;
using Watchpoint.Notifications.Internal;
using Watchpoint.Notifications.Internal.Adapters;
using Watchpoint.Notifications.Internal.Configuration;
using Watchpoint.Notifications.Internal.Outbox;
using Watchpoint.Notifications.Internal.Rosters;
using Xunit;
using static Watchpoint.Notifications.Tests.NotificationsHarness;

namespace Watchpoint.Notifications.Tests;

/// <summary>On-call rosters (spec NOT §10).</summary>
[Trait("layer", "U")]
[Trait("spec", "NOT")]
public sealed class RosterTests : IDisposable
{
    private static readonly DayOfWeek[] _everyDay = Enum.GetValues<DayOfWeek>();
    private readonly NotificationsHarness _h = new();
    private readonly UserId _actor = UserId.New();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _h.Dispose();

    [Fact]
    public void NOT_U_053_On_duty_by_calendar_ranges_dates_and_swaps_across_midnight_and_the_change_of_the_clock()
    {
        var (day, night, swap, holiday, boss) = (User(), User(), User(), User(), User());
        var roster = new RosterDocument("Guards", null,
        [
            new RosterEntryDocument(20, null, [new RosterShift([DayOfWeek.Monday, DayOfWeek.Friday], new(8, 0), new(20, 0))], null, null, [day]),
            new RosterEntryDocument(20, null, [new RosterShift([DayOfWeek.Friday, DayOfWeek.Saturday], new(20, 0), new(8, 0))], null, null, [night, day]),
            new RosterEntryDocument(10, null, [new RosterShift([DayOfWeek.Friday], new(20, 0), new(8, 0))], new(2026, 12, 18), new(2026, 12, 18), [swap]),
            new RosterEntryDocument(5, "holidays", null, null, null, [holiday]),
        ], [boss]);
        RecipientRef[] At(string local) => [.. _h.Duty.At(roster, DateTimeOffset.Parse(local, System.Globalization.CultureInfo.InvariantCulture)).OnDuty];
        RecipientRef[] Are(params RecipientDocument[] who) => [.. who.Select(w => w.ToRef()!)];

        // The site is in Paris; Friday 11 December 2026.
        At("2026-12-11T07:59:59+01:00").ShouldBeEmpty();
        At("2026-12-11T08:00:00+01:00").ShouldBe(Are(day));
        At("2026-12-11T19:59:59+01:00").ShouldBe(Are(day));
        At("2026-12-11T20:00:00+01:00").ShouldBe(Are(night, day));
        At("2026-12-12T07:59:59+01:00").ShouldBe(Are(night, day), "the shift that began on Friday");
        At("2026-12-12T08:00:00+01:00").ShouldBeEmpty();
        _h.Duty.At(roster, DateTimeOffset.UnixEpoch).Fallback.ShouldBe(Are(boss));

        // The swap of the 18th covers the whole night and nothing else.
        At("2026-12-18T19:00:00+01:00").ShouldBe(Are(day));
        At("2026-12-18T23:00:00+01:00").ShouldBe(Are(swap));
        At("2026-12-19T07:00:00+01:00").ShouldBe(Are(swap));
        At("2026-12-19T21:00:00+01:00").ShouldBe(Are(night, day));

        // A calendar adds its people; it has no dates, so it replaces nobody.
        _h.Calendar.Periods["holidays"] = (new(2026, 12, 25, 0, 0, 0, TimeSpan.FromHours(1)), new(2026, 12, 26, 0, 0, 0, TimeSpan.FromHours(1)));
        At("2026-12-25T10:00:00+01:00").ShouldBe(Are(holiday, day));

        // 28 March 2027, 02:00 becomes 03:00; the night of the 27th still ends at 08:00 local.
        At("2027-03-28T07:59:00+02:00").ShouldBe(Are(night, day));
        At("2027-03-28T08:00:00+02:00").ShouldBeEmpty();
        var shortShift = roster with { Entries = [new RosterEntryDocument(1, null, [new RosterShift(_everyDay, new(2, 0), new(3, 0))], null, null, [day])] };
        _h.Duty.At(shortShift, new(2026, 10, 25, 2, 30, 0, TimeSpan.FromHours(2))).OnDuty.Count.ShouldBe(1, "the hour that comes twice counts twice");
        _h.Duty.At(shortShift, new(2026, 10, 25, 2, 30, 0, TimeSpan.FromHours(1))).OnDuty.Count.ShouldBe(1);

        // Its own time zone; 24 hours from an equal start and end.
        var far = new RosterDocument("Far", "Asia/Tokyo", [new RosterEntryDocument(1, null, [new RosterShift([DayOfWeek.Monday], new(6, 0), new(6, 0))], null, null, [day])], [boss]);
        _h.Duty.At(far, new(2026, 12, 13, 21, 0, 0, TimeSpan.Zero)).OnDuty.Count.ShouldBe(1);
        _h.Duty.At(far, new(2026, 12, 14, 21, 0, 0, TimeSpan.Zero)).OnDuty.ShouldBeEmpty();
    }

    [Fact]
    public async Task NOT_U_054_One_after_the_other_until_somebody_acknowledges_and_the_fallback_last()
    {
        await _h.AddChannelsAsync();
        var (ada, bob, eve) = (await _h.VerifiedUserAsync("Ada"), await _h.VerifiedUserAsync("Bob"), await _h.VerifiedUserAsync("Eve"));
        var roster = await RosterAsync([ada, bob], eve);
        var alarm = FakeAlarmQuery.Alarm("Door forced", 20, _h.Clock.GetUtcNow(), DeviceId.New());
        _h.Alarms.Add(alarm);

        (await Hook().NotifyAsync(Asked(alarm, roster, "00:05:00"), Ct)).ShouldBeTrue();
        (await ToldAsync()).ShouldBe(["Ada"]);
        await _h.Calls.RunOnceAsync(Ct);
        (await ToldAsync()).ShouldBe(["Ada"], "five minutes are not over");

        // Two nodes look at the same time; one of them had died after it stored the messages.
        _h.Clock.Advance(TimeSpan.FromMinutes(5));
        var same = (await _h.CallsAsync()).ShouldHaveSingleItem();
        await _h.Calls.RunOnceAsync(Ct);
        await using (var db = await _h.Factory.CreateDbContextAsync(Ct))
        {
            db.RosterCalls.Add(same);
            await db.SaveChangesAsync(Ct);
        }

        await _h.Calls.RunOnceAsync(Ct);
        (await ToldAsync()).ShouldBe(["Ada", "Bob"]);
        var second = (await _h.MessagesAsync()).Single(m => m.RecipientLabel == "Bob");
        second.Subject.ShouldBe("[Critical] Door forced");

        _h.Clock.Advance(TimeSpan.FromMinutes(5));
        await _h.Calls.RunOnceAsync(Ct);
        (await ToldAsync()).ShouldBe(["Ada", "Bob", "Eve"]);
        (await _h.CallsAsync()).ShouldBeEmpty();

        // Acknowledged, shelved or closed: nobody else is called.
        Alarm[] over = [alarm with { Id = AlarmId.New(), State = AlarmState.Acknowledged }, alarm with { Id = AlarmId.New(), State = AlarmState.Shelved }, alarm with { Id = AlarmId.New(), State = AlarmState.Closed }];
        foreach (var other in over)
        {
            await Hook().NotifyAsync(Asked(other with { State = AlarmState.Active }, roster, "00:05:00"), Ct);
            _h.Alarms.Add(other);
        }

        _h.Clock.Advance(TimeSpan.FromMinutes(5));
        await _h.Calls.RunOnceAsync(Ct);
        (await ToldAsync()).ShouldBe(["Ada", "Ada", "Ada", "Ada", "Bob", "Eve"]);
        (await _h.CallsAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task NOT_U_055_Who_is_on_duty_is_answered_with_who_can_be_reached()
    {
        await _h.AddChannelsAsync();
        var (ada, eve) = (await _h.VerifiedUserAsync("Ada"), await _h.VerifiedUserAsync("Eve"));
        var unverified = _h.Users.Add("Bob", email: "bob@example.com");
        var id = RosterId.New();
        var document = new RosterDocument("Guards", null, [new RosterEntryDocument(1, null, [new RosterShift([DayOfWeek.Thursday], new(8, 0), new(18, 0))], null, null, [Of(unverified), Of(ada)])], [Of(eve)]);
        (await _h.Rosters.SaveAsync(id, document, 0, _actor, Ct)).IsSuccess.ShouldBeTrue();

        // Thursday 17 December 2026, 10:00 in Paris.
        var now = (await _h.Rosters.OnDutyAsync(id, null, Ct)).Value;
        now.OnDuty.Select(p => (p.Name, p.Reachable)).ShouldBe([("Bob", false), ("Ada", true)], ignoreOrder: true);
        (now.UsesFallback, now.Fallback.Single().Name).ShouldBe((false, "Eve"));
        (await _h.Rosters.OnDutyAsync(id, _h.Clock.GetUtcNow().AddDays(1), Ct)).Value.UsesFallback.ShouldBeTrue();
        (await _h.Rosters.OnDutyAsync(RosterId.New(), null, Ct)).Error.Code.Value.ShouldBe(NotificationErrors.RosterNotFound);
    }

    [Fact]
    public async Task NOT_U_123_The_plan_of_some_days_has_every_change_and_the_gaps()
    {
        await _h.AddChannelsAsync();
        var (ada, eve, swap) = (await _h.VerifiedUserAsync("Ada"), await _h.VerifiedUserAsync("Eve"), await _h.VerifiedUserAsync("Sam"));
        var unverified = _h.Users.Add("Bob", email: "bob@example.com");
        var id = RosterId.New();
        var document = new RosterDocument("Guards", null,
        [
            new RosterEntryDocument(20, null, [new RosterShift(_everyDay, new(20, 0), new(8, 0))], null, null, [Of(ada)]),
            new RosterEntryDocument(10, null, [new RosterShift(_everyDay, new(20, 0), new(8, 0))], new(2026, 12, 19), new(2026, 12, 19), [Of(swap)]),
            new RosterEntryDocument(5, "holidays", null, null, null, [Of(unverified)]),
        ], [Of(eve)]);
        _h.Calendar.Periods["holidays"] = (new(2026, 12, 18, 12, 0, 0, TimeSpan.FromHours(1)), new(2026, 12, 18, 13, 30, 0, TimeSpan.FromHours(1)));
        (await _h.Rosters.SaveAsync(id, document, 0, _actor, Ct)).IsSuccess.ShouldBeTrue();

        async Task<List<string>> PlanAsync(DateOnly from, DateOnly to)
        {
            var plan = (await _h.Rosters.PlanAsync(id, from, to, Ct)).Value;
            (plan.TimeZone, plan.Fallback.Single().Name).ShouldBe(("Europe/Paris", "Eve"));
            var zone = TimeZoneInfo.FindSystemTimeZoneById(plan.TimeZone);
            return [.. plan.Days.Select(d => $"{d.Date:MM-dd} " + string.Join(", ", d.Spans.Select(s =>
                $"{TimeZoneInfo.ConvertTime(s.From, zone):HH:mm}-{TimeZoneInfo.ConvertTime(s.To, zone):HH:mm} {string.Join("+", s.OnDuty.Select(p => p.Name))}{(s.UsesFallback ? "!" : null)}")))];
        }

        // Nights belong to the day on which they begin, the days show what is of them; "!" = only the fallback is told.
        (await PlanAsync(new(2026, 12, 18), new(2026, 12, 20))).ShouldBe(
        [
            "12-18 00:00-08:00 Ada, 08:00-12:00 !, 12:00-13:30 Bob!, 13:30-20:00 !, 20:00-00:00 Ada",
            "12-19 00:00-08:00 Ada, 08:00-20:00 !, 20:00-00:00 Sam",
            "12-20 00:00-08:00 Sam, 08:00-20:00 !, 20:00-00:00 Ada",
        ]);

        // The day the clock goes forward has 23 hours, and none of them is missing.
        var spring = (await _h.Rosters.PlanAsync(id, new(2027, 3, 28), new(2027, 3, 28), Ct)).Value.Days.Single();
        (spring.Spans[^1].To - spring.Spans[0].From).ShouldBe(TimeSpan.FromHours(23));
        (spring.Spans[0].To - spring.Spans[0].From).ShouldBe(TimeSpan.FromHours(7));
    }

    [Fact]
    public async Task NOT_U_123_The_plan_of_the_hour_that_comes_twice_and_the_limit_of_its_days()
    {
        await _h.AddChannelsAsync();
        var ada = await _h.VerifiedUserAsync("Ada");
        var id = RosterId.New();
        var document = new RosterDocument("Guards", null, [new RosterEntryDocument(1, null, [new RosterShift(_everyDay, new(2, 0), new(2, 30))], null, null, [Of(ada)])], [Of(ada)]);
        (await _h.Rosters.SaveAsync(id, document, 0, _actor, Ct)).IsSuccess.ShouldBeTrue();
        var autumn = (await _h.Rosters.PlanAsync(id, new(2026, 10, 25), new(2026, 10, 25), Ct)).Value.Days.Single();
        autumn.Spans.Count(s => s.OnDuty.Count == 1).ShouldBe(2, "as for a single instant (NOT-U-053)");
        foreach (var span in autumn.Spans)
        {
            foreach (var at in new[] { span.From, span.To.AddSeconds(-1) })
            {
                (await _h.Rosters.OnDutyAsync(id, at, Ct)).Value.OnDuty.Count.ShouldBe(span.OnDuty.Count, $"{at}");
            }
        }

        var first = new DateOnly(2026, 12, 1);
        (await _h.Rosters.PlanAsync(id, first, first.AddDays(61), Ct)).Value.Days.Count.ShouldBe(62);
        (await _h.Rosters.PlanAsync(id, first, first.AddDays(62), Ct)).Error.Code.Value.ShouldBe(NotificationErrors.RosterInvalid);
        (await _h.Rosters.PlanAsync(id, first, first.AddDays(-1), Ct)).Error.Code.Value.ShouldBe(NotificationErrors.RosterInvalid);
        (await _h.Rosters.PlanAsync(id, DateOnly.MaxValue, DateOnly.MaxValue, Ct)).Error.Code.Value.ShouldBe(NotificationErrors.RosterInvalid);
        (await _h.Rosters.PlanAsync(RosterId.New(), first, first, Ct)).Error.Code.Value.ShouldBe(NotificationErrors.RosterNotFound);
    }

    [Fact]
    public async Task NOT_U_089_Nobody_on_duty_or_nobody_who_can_be_reached_goes_to_the_fallback()
    {
        await _h.AddChannelsAsync();
        var (ada, eve) = (await _h.VerifiedUserAsync("Ada"), await _h.VerifiedUserAsync("Eve"));
        var noAddress = _h.Users.Add("Bob", email: "bob@example.com");
        var empty = await RosterAsync([], eve);
        var unreachable = await RosterAsync([noAddress], eve);
        var blind = await RosterAsync([ada], eve);

        foreach (var roster in new[] { empty, unreachable })
        {
            await Hook().NotifyAsync(Asked(Alarm(), roster), Ct);
        }

        (await ToldAsync()).ShouldBe(["Eve", "Eve"]);

        // With steps the turn of one who cannot be reached does not cost five minutes.
        await Hook().NotifyAsync(Asked(Alarm(), unreachable, "00:05:00"), Ct);
        (await ToldAsync()).ShouldBe(["Eve", "Eve", "Eve"]);

        // One on duty who may not see the alarm is not told of it.
        _h.Rights.Scopes[ada] = [];
        await Hook().NotifyAsync(Asked(Alarm(), blind), Ct);
        (await ToldAsync()).ShouldBe(["Eve", "Eve", "Eve", "Eve"]);

        // Nobody at all: said, as for every message about an alarm.
        _h.Rights.Scopes[eve] = [];
        await Hook().NotifyAsync(Asked(Alarm(), blind), Ct);
        await Hook().NotifyAsync(Asked(Alarm(), RosterId.New()), Ct);
        (await _h.RequestsAsync()).Count(r => r.Unreached == UnreachedReport.NoRecipient).ShouldBe(2);
        (await _h.CallsAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task NOT_U_090_Who_is_on_duty_has_no_quiet_hours_and_is_told_once()
    {
        await _h.AddChannelsAsync();
        var (ada, eve) = (await _h.VerifiedUserAsync("Ada"), await _h.VerifiedUserAsync("Eve"));
        var now = _h.Clock.GetUtcNow();
        _h.Calendar.Periods["night"] = (now.AddHours(-1), now.AddHours(3));
        await _h.Config.SaveUserSettingsAsync(ada, new UserNotificationSettings("night"), Ct);
        var roster = await RosterAsync([ada], eve);
        var alarm = Alarm(priority: 400);

        var both = JsonOf($$"""{"recipients":[{"user":"{{ada.Value}}"},{"roster":"{{roster.Value}}"},{"roster":"{{roster.Value}}"}]}""");
        await Hook().NotifyAsync(new AlarmNotification(Guid.NewGuid(), alarm, "action", [], AlarmActionOn.Raised, now) { Parameters = both }, Ct);
        (await ToldAsync()).ShouldBe(["Ada"]);

        // One who sleeps and a roster that reaches nobody: said, the quiet hours do not hide it.
        _h.Rights.Scopes[eve] = [];
        var nobody = await RosterAsync([], eve);
        var quiet = JsonOf($$"""{"recipients":[{"user":"{{ada.Value}}"},{"roster":"{{nobody.Value}}"}]}""");
        await Hook().NotifyAsync(new AlarmNotification(Guid.NewGuid(), Alarm(priority: 400), "action", [], AlarmActionOn.Raised, now) { Parameters = quiet }, Ct);
        (await _h.RequestsAsync()).Count(r => r.Unreached is not null).ShouldBe(1);
    }

    [Fact]
    public async Task NOT_U_091_A_call_that_cannot_be_made_does_not_stop_the_others_and_is_said_in_the_end()
    {
        await _h.AddChannelsAsync();
        var (ada, eve) = (await _h.VerifiedUserAsync("Ada"), await _h.VerifiedUserAsync("Eve"));
        var roster = await RosterAsync([ada], eve);
        Alarm[] alarms = [Alarm(), Alarm()];
        foreach (var alarm in alarms)
        {
            _h.Alarms.Add(alarm);
            await Hook().NotifyAsync(Asked(alarm, roster, "00:05:00"), Ct);
        }

        var bad = (await _h.CallsAsync()).Single(c => c.AlarmId == alarms[0].Id.Value);
        _h.Interceptor.Refuses = r => r.Id == bad.Id;
        _h.Clock.Advance(TimeSpan.FromMinutes(5));
        await _h.Calls.RunOnceAsync(Ct);
        (await ToldAsync()).ShouldBe(["Ada", "Ada", "Eve"]);
        (await _h.CallsAsync()).ShouldHaveSingleItem().Id.ShouldBe(bad.Id, "tried again");

        _h.Clock.Advance(TimeSpan.FromMinutes(61));
        await _h.Calls.RunOnceAsync(Ct);
        (await _h.CallsAsync()).ShouldBeEmpty();
        _h.Log.Records.Count(r => r.Envelope.Kind == History.Contracts.HistoryRecordKinds.AlarmNotificationStatus).ShouldBe(1);
    }

    [Fact]
    public async Task NOT_U_092_An_alarm_the_node_does_not_know_yet_is_waited_for_and_then_the_call_is_made()
    {
        await _h.AddChannelsAsync();
        var (ada, eve) = (await _h.VerifiedUserAsync("Ada"), await _h.VerifiedUserAsync("Eve"));
        await Hook().NotifyAsync(Asked(Alarm(), await RosterAsync([ada], eve), "00:05:00"), Ct);

        _h.Clock.Advance(TimeSpan.FromMinutes(5));
        await _h.Calls.RunOnceAsync(Ct);
        (await ToldAsync()).ShouldBe(["Ada"]);

        // The content of the first request is needed as long as a call waits, whatever the retention.
        await using (var db = await _h.Factory.CreateDbContextAsync(Ct))
        {
            db.Messages.RemoveRange(db.Messages);
            await db.SaveChangesAsync(Ct);
        }

        await _h.Outbox.PurgeAsync(_h.Clock.GetUtcNow().AddMinutes(1), _h.Clock.GetUtcNow().AddMinutes(1), Ct);
        _h.Clock.Advance(TimeSpan.FromMinutes(6));
        await _h.Calls.RunOnceAsync(Ct);
        (await _h.MessagesAsync()).ShouldHaveSingleItem().Subject.ShouldBe("[Critical] Door forced");
    }

    [Theory]
    [InlineData("\"00:00:05\"", 60)]
    [InlineData("\"2.00:00:00\"", 14_400)]
    [InlineData("true", 300)]
    [InlineData("\"soon\"", 300)]
    [InlineData("null", null)]
    public void NOT_U_093_The_step_of_a_notify_action_is_kept_within_its_limits(string step, int? seconds)
    {
        var parameters = JsonOf($$"""{"recipients":[{"roster":"{{Guid.NewGuid()}}","step":{{step}}}]}""");
        var request = Hook().ToRequest(new AlarmNotification(Guid.NewGuid(), Alarm(), "action", [], AlarmActionOn.Raised, _h.Clock.GetUtcNow()) { Parameters = parameters });
        request.Recipients.ShouldHaveSingleItem().ShouldBeOfType<RecipientRef.Roster>().Step.ShouldBe(seconds is { } s ? TimeSpan.FromSeconds(s) : null);
    }

    [Fact]
    public async Task NOT_U_094_A_roster_is_only_stored_with_known_people_and_a_fallback_that_can_be_reached()
    {
        await _h.AddChannelsAsync();
        var ada = await _h.VerifiedUserAsync("Ada");
        var unverified = _h.Users.Add("Bob", email: "bob@example.com");
        async Task<string[]> Problems(RosterDocument document) => [.. (await _h.Rosters.ValidateAsync(document, null, Ct)).Select(p => p.Path + ":" + p.Reason)];

        var good = new RosterDocument("Guards", "Europe/Paris", [new RosterEntryDocument(1, "night", null, null, null, [Of(ada)])], [Of(ada)]);
        (await Problems(good)).ShouldBeEmpty();
        (await Problems(good with { Name = " " })).ShouldBe(["/name:missing"]);
        (await Problems(good with { TimeZone = "Mars/Base" })).ShouldBe(["/timeZone:time_zone"]);
        (await Problems(good with { Fallback = null })).ShouldBe(["/fallback:missing"]);
        (await Problems(good with { Fallback = [Of(unverified)] })).ShouldBe(["/fallback:no_usable_address"]);
        (await Problems(good with { Fallback = [new RecipientDocument(Group: _h.Groups.Add().Value)] })).ShouldBe(["/fallback:no_usable_address"]);
        (await Problems(good with { Fallback = [new RecipientDocument(Address: new AddressDocument(ChannelKind.Webhook, "gone"))] })).ShouldBe(["/fallback/0:recipient"]);
        (await Problems(good with
        {
            Entries =
            [
                new RosterEntryDocument(1, "gone", [new RosterShift([], default, default)], new(2026, 12, 2), new(2026, 12, 1), [Of(UserId.New())]),
                new RosterEntryDocument(1, null, null, null, null, []),
                new RosterEntryDocument(1, null, null, null, null, [new RecipientDocument(User: ada.Value, Contact: Guid.NewGuid()), new RecipientDocument(Group: _h.Groups.Add(ada).Value)]),
            ],
        })).ShouldBe(["/entries/0/to:before_from", "/entries/0/calendar:calendar", "/entries/0/ranges/0/days:missing", "/entries/0/recipients/0:recipient", "/entries/1/recipients:missing",
            "/entries/2/recipients/0:recipient", "/entries/2/recipients/1:recipient"]);

        // Versions, audit without addresses, the calendar it uses.
        var id = RosterId.New();
        var withAddress = good with { Fallback = [new RecipientDocument(Address: new AddressDocument(ChannelKind.Email, "boss@example.com"))] };
        (await _h.Rosters.SaveAsync(id, withAddress, 0, _actor, Ct)).Value.Version.ShouldBe(1);
        (await _h.Rosters.SaveAsync(id, good, 7, _actor, Ct)).IsSuccess.ShouldBeFalse();
        (await _h.Rosters.SaveAsync(id, good, 1, _actor, Ct)).Value.Version.ShouldBe(2);
        _h.Audit.Records.Select(r => r.Action.Value).ShouldBe(["notifications.roster.created", "notifications.roster.updated"]);
        _h.Audit.Records.ShouldAllBe(r => !r.Details!.Value.GetRawText().Contains("boss", StringComparison.Ordinal));
        (await _h.Rosters.GetReferencesAsync(Ct)).ShouldHaveSingleItem().Calendar.ShouldBe("night");

        // The one who can be reached goes: health names the roster.
        (await _h.Rosters.WithoutFallbackAsync(Ct)).ShouldBeEmpty();
        _h.Users.SetEmail(ada, "new@example.com");
        (await _h.Rosters.WithoutFallbackAsync(Ct)).ShouldBe(["Guards"]);
        (await _h.Rosters.DeleteAsync(id, _actor, Ct)).IsSuccess.ShouldBeTrue();
        (await _h.Rosters.DeleteAsync(id, _actor, Ct)).Error.Code.Value.ShouldBe(NotificationErrors.RosterNotFound);
    }

    [Fact]
    public async Task NOT_U_095_Rosters_and_contacts_are_published_together_and_a_contact_in_a_roster_stays()
    {
        await _h.AddChannelsAsync();
        var (rosterId, contact) = (Guid.NewGuid(), Guid.NewGuid());
        var rosterType = new RosterObjectType(_h.Config, _h.Rosters);
        var contactType = new ContactObjectType(_h.Config, _h.Rosters);
        DraftEntry Entry(string type, Guid id, EntryOperation operation, JsonElement? content) => new(Guid.NewGuid(), new ConfigObjectRef(type, id), operation, null, content, _h.Clock.GetUtcNow());
        var addContact = Entry(contactType.Type, contact, EntryOperation.Create, NotificationsJson.ToElement(new ContactDocument("Guard", "guard@example.com", null, null, null, null, null)));
        var addRoster = Entry(rosterType.Type, rosterId, EntryOperation.Create,
            NotificationsJson.ToElement(new RosterDocument("Guards", null, [new RosterEntryDocument(1, "night", null, null, null, [new RecipientDocument(Contact: contact)])], [new RecipientDocument(Contact: contact)])));

        rosterType.Type.ShouldBe("notifications.roster");
        (await rosterType.ValidateAsync(addRoster, new Draft(addRoster), Ct)).ShouldNotBeEmpty("the contact does not exist");
        (await rosterType.ValidateAsync(addRoster, new Draft(addRoster, addContact), Ct)).ShouldBeEmpty();

        await using (var db = await _h.Factory.CreateDbContextAsync(Ct))
        {
            await contactType.WriteAsync(db, addContact, Ct);
            await rosterType.WriteAsync(db, addRoster, Ct);
            await db.SaveChangesAsync(Ct);
        }

        await _h.Config.LoadAsync(Ct);
        (await rosterType.LoadAsync(rosterId, Ct))!.Ref.ShouldBe(addRoster.Ref);
        var refused = (await _h.Contacts.DeleteAsync(new ContactId(contact), _actor, Ct)).Error;
        refused.Code.Value.ShouldBe(NotificationErrors.ContactInUse);
        refused.Args["reason"].ShouldBe("Guards", "the rosters to change first");
        var remove = Entry(contactType.Type, contact, EntryOperation.Delete, null);
        var problem = (await contactType.ValidateAsync(remove, new Draft(remove), Ct)).ShouldHaveSingleItem();
        (problem.Code, problem.Args["reason"]).ShouldBe((NotificationErrors.ContactInUse, "Guards"));
        (await contactType.ValidateAsync(remove, new Draft(remove, Entry(rosterType.Type, rosterId, EntryOperation.Delete, null)), Ct)).ShouldBeEmpty();

        // The erasure of a person is not held up; health says that the roster has no fallback any more.
        await _h.Contacts.EraseAsync(new ContactId(contact), _actor, Ct);
        (await _h.Rosters.WithoutFallbackAsync(Ct)).ShouldBe(["Guards"]);
    }

    [Fact]
    public async Task NOT_U_099_Every_message_to_the_people_on_duty_fails_for_good_then_the_fallback_is_told()
    {
        await _h.AddChannelsAsync();
        var (ada, bob, eve, zoe) = (await _h.VerifiedUserAsync("Ada"), await _h.VerifiedUserAsync("Bob"), await _h.VerifiedUserAsync("Eve"), await _h.VerifiedUserAsync("Zoe"));
        var roster = await RosterAsync([ada, bob], eve);
        HashSet<string> broken = ["Ada"];
        _h.Outcome = (_, m) => broken.Contains(m.RecipientLabel) ? DeliveryResult.Permanent("no such mailbox") : DeliveryResult.Sent("p");
        async Task<string[]> SendAsync(AlarmNotification asked)
        {
            await using (var db = await _h.Factory.CreateDbContextAsync(Ct))
            {
                db.Messages.RemoveRange(db.Messages);
                await db.SaveChangesAsync(Ct);
            }

            _h.Alarms.Add(asked.Alarm);
            (await Hook().NotifyAsync(asked, Ct)).ShouldBeTrue();
            await _h.Worker.RunOnceAsync("email-default", Ct);
            await _h.Calls.RunOnceAsync(Ct);
            await _h.Worker.RunOnceAsync("email-default", Ct);
            return [.. (await _h.MessagesAsync()).Where(m => m.Status == (short)MessageStatus.Sent).Select(m => m.RecipientLabel!).Order(StringComparer.Ordinal)];
        }

        // One of the two on duty heard of it. The call for the other case goes.
        (await SendAsync(Asked(Alarm(50), roster))).ShouldBe(["Bob"]);
        (await _h.CallsAsync()).ShouldHaveSingleItem().DueAt.ShouldBeNull();
        _h.Clock.Advance(TimeSpan.FromMinutes(2));
        await _h.Calls.RunOnceAsync(Ct);
        (await _h.CallsAsync()).ShouldBeEmpty();
        _h.Events.Kinds.ShouldBeEmpty();

        // None of them: the fallback, although somebody who is not on duty got the message. Nobody says "nobody reached": Eve was.
        broken.Add("Bob");
        (await SendAsync(Asked(Alarm(50), roster))).ShouldBe(["Eve"]);
        var both = Asked(Alarm(50), roster) with { Parameters = JsonOf($$"""{"recipients":[{"user":"{{zoe.Value}}"},{"roster":"{{roster.Value}}"}]}""") };
        (await SendAsync(both)).ShouldBe(["Eve", "Zoe"]);
        (await _h.CallsAsync()).ShouldBeEmpty();
        _h.Events.Kinds.ShouldBeEmpty();

        // With a step nobody waits for its end: Ada and Bob fail, Eve is next.
        (await SendAsync(Asked(Alarm(50), roster, "04:00:00"))).ShouldBeEmpty();
        await _h.Calls.RunOnceAsync(Ct);
        await _h.Worker.RunOnceAsync("email-default", Ct);
        (await _h.MessagesAsync()).Single(m => m.Status == (short)MessageStatus.Sent).RecipientLabel.ShouldBe("Eve");

        // The fallback fails too: that is said, once.
        broken.Add("Eve");
        (await SendAsync(Asked(Alarm(50), roster))).ShouldBeEmpty();
        _h.Events.Kinds.ShouldBe(["notifications.nobodyReached"]);
        (await _h.Outbox.UnreachedAsync(_h.Clock.GetUtcNow().AddHours(-1), Ct)).Count.ShouldBe(1);

        // Somebody acknowledged it meanwhile: the fallback is left alone.
        var alarm = Alarm(50);
        (await Hook().NotifyAsync(Asked(alarm, roster), Ct)).ShouldBeTrue();
        _h.Alarms.Add(alarm with { State = AlarmState.Acknowledged });
        await _h.Worker.RunOnceAsync("email-default", Ct);
        (await _h.CallsAsync()).ShouldHaveSingleItem().DueAt.ShouldNotBeNull();
        await _h.Calls.RunOnceAsync(Ct);
        (await _h.CallsAsync()).ShouldBeEmpty();
        (await _h.MessagesAsync()).ShouldNotContain(m => m.AlarmId == alarm.Id.Value && m.RecipientLabel == "Eve");
    }

    [Fact]
    public async Task NOT_U_100_A_node_that_dies_after_the_last_failure_does_not_keep_the_fallback_from_being_told()
    {
        await _h.AddChannelsAsync();
        var (ada, eve) = (await _h.VerifiedUserAsync("Ada"), await _h.VerifiedUserAsync("Eve"));
        var alarm = Alarm(50);
        _h.Alarms.Add(alarm);
        await Hook().NotifyAsync(Asked(alarm, await RosterAsync([ada], eve)), Ct);

        // Still waiting to be sent, however long: no fallback.
        _h.Clock.Advance(TimeSpan.FromHours(1));
        await _h.Calls.RunOnceAsync(Ct);
        (await ToldAsync()).ShouldBe(["Ada"]);

        var claimed = (await _h.Outbox.ClaimAsync("email-default", _h.Clock.GetUtcNow(), 10, TimeSpan.FromMinutes(1), Ct)).ShouldHaveSingleItem();
        await _h.Outbox.CompleteAsync(claimed.Id, claimed.ClaimedUntil, MessageStatus.DeadLetter, 1, null, null, "no such mailbox", _h.Clock.GetUtcNow(), Ct);
        await _h.Calls.RunOnceAsync(Ct);
        (await ToldAsync()).ShouldBeEmpty("a message on another channel may follow");
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        await _h.Calls.RunOnceAsync(Ct);
        (await ToldAsync()).ShouldBe(["Eve"]);
    }

    [Fact]
    public async Task NOT_U_101_A_roster_that_an_alarm_rule_names_is_not_deleted()
    {
        await _h.AddChannelsAsync();
        var roster = await RosterAsync([], await _h.VerifiedUserAsync("Eve"));
        AlarmNotifyAction Action(string name, RosterId id) => new(AlarmRuleId.New(), name, JsonOf($$"""{"recipients":[{"roster":"{{id.Value}}"}]}"""));
        _h.NotifyActions.Live = [Action("Fire", roster), Action("Door", roster), Action("Door", roster), Action("Pump", RosterId.New())];
        var refused = (await _h.Rosters.DeleteAsync(roster, _actor, Ct)).Error;
        (refused.Code.Value, refused.Kind, refused.Args["reason"]).ShouldBe((NotificationErrors.RosterInUse, Watchpoint.Kernel.Results.ErrorKind.Conflict, (object?)"Door, Fire"));

        // In a draft its own entries count: the rule that lets the roster go is published with it.
        var type = new RosterObjectType(_h.Config, _h.Rosters);
        var remove = new DraftEntry(Guid.NewGuid(), new ConfigObjectRef(type.Type, roster.Value), EntryOperation.Delete, null, null, _h.Clock.GetUtcNow());
        var problem = (await type.ValidateAsync(remove, new Draft(remove), Ct)).ShouldHaveSingleItem();
        (problem.Code, problem.Args["reason"]).ShouldBe((NotificationErrors.RosterInUse, (object?)"Door, Fire"));
        _h.NotifyActions.WithDraft = [];
        (await type.ValidateAsync(remove, new Draft(remove), Ct)).ShouldBeEmpty();

        _h.NotifyActions.Live = [];
        (await _h.Rosters.DeleteAsync(roster, _actor, Ct)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void NOT_U_131_Documents_are_read_in_both_spellings_and_written_in_the_one_of_the_API()
    {
        // As they were stored before: the names of the code.
        var roster = NotificationsJson.Deserialize<RosterDocument>("""{"name":"Nights","entries":[{"order":1,"ranges":[{"days":["Monday","friday"],"start":"20:00:00","end":"08:00:00"}]}]}""")!;
        roster.Entries![0].Ranges![0].Days.ShouldBe([DayOfWeek.Monday, DayOfWeek.Friday]);
        NotificationsJson.Serialize(roster).ShouldContain("""["monday","friday"]""", Case.Sensitive);
        var channel = NotificationsJson.Deserialize<ChannelDocument>("""{"instanceId":"m","kind":"Email","email":{"host":"h","from":"f","security":"SslOnConnect","authentication":"OAuth2"}}""")!;
        (channel.Kind, channel.Email!.Security, channel.Email.Authentication).ShouldBe((ChannelKind.Email, SmtpSecurity.SslOnConnect, SmtpAuthentication.OAuth2));
        var written = NotificationsJson.Serialize(channel);
        written.ShouldContain("\"kind\":\"email\"", Case.Sensitive);
        written.ShouldContain("\"security\":\"sslOnConnect\"", Case.Sensitive);
        written.ShouldContain("\"authentication\":\"oAuth2\"", Case.Sensitive);

        // The document of a draft takes only the spelling: a name, a member that is not known and one that is missing stay.
        var type = new RosterObjectType(_h.Config, _h.Rosters);
        type.Respell(JsonOf("""{"name":"Monday","later":"Friday","entries":[{"order":1,"ranges":[{"days":["Monday","Friday"],"start":"20:00"}]}]}""")).GetRawText()
            .ShouldBe("""{"name":"Monday","later":"Friday","entries":[{"order":1,"ranges":[{"days":["monday","friday"],"start":"20:00"}]}]}""", StringCompareShould.IgnoreLineEndings);
        type.Respell(JsonOf("""{"name":"Nights","entries":[{"order":1,"ranges":[{"days":["someday"]}]}]}""")).GetRawText().ShouldContain("someday");
    }

    private static RecipientDocument User() => Of(UserId.New());

    private static RecipientDocument Of(UserId user) => new(User: user.Value);

    private AlarmNotificationHook Hook() => new(_h.Router, new AlarmModel(null), _h.Outbox, _h.Unreached, _h.Clock, maintenance: _h.Maintenance);

    private Alarm Alarm(int priority = 20) => FakeAlarmQuery.Alarm("Door forced", priority, _h.Clock.GetUtcNow(), DeviceId.New());

    private AlarmNotification Asked(Alarm alarm, RosterId roster, string? step = null) => new(Guid.NewGuid(), alarm, "action", [], AlarmActionOn.Raised, _h.Clock.GetUtcNow())
    {
        Parameters = JsonOf(step is null ? $$"""{"recipients":[{"roster":"{{roster.Value}}"}]}""" : $$"""{"recipients":[{"roster":"{{roster.Value}}","step":"{{step}}"}]}"""),
    };

    private async Task<RosterId> RosterAsync(UserId[] onDuty, UserId fallback)
    {
        var id = RosterId.New();
        await _h.Config.SaveRosterAsync(id, new RosterDocument("Guards", null, onDuty.Length == 0 ? [] : [new RosterEntryDocument(1, null, null, null, null, [.. onDuty.Select(Of)])], [Of(fallback)]), 0, null, Ct);
        return id;
    }

    private async Task<List<string>> ToldAsync() => [.. (await _h.MessagesAsync()).Where(m => m.Status == (short)MessageStatus.Queued).Select(m => m.RecipientLabel!).Order(StringComparer.Ordinal)];

    private sealed class Draft(params DraftEntry[] entries) : IDraftView
    {
        public IReadOnlyCollection<DraftEntry> Entries => entries;

        public ValueTask<DraftObjectState> GetAsync(ConfigObjectRef reference, CancellationToken ct) => throw new NotSupportedException();
    }
}
