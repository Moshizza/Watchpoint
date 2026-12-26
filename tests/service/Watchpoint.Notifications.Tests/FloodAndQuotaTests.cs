using System.Diagnostics.CodeAnalysis;
using Shouldly;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Channels;
using Watchpoint.Notifications.Internal;
using Watchpoint.Notifications.Internal.Configuration;
using Watchpoint.Notifications.Internal.Outbox;
using Watchpoint.Notifications.Internal.Rosters;
using Xunit;
using static Watchpoint.Notifications.Tests.NotificationsHarness;

namespace Watchpoint.Notifications.Tests;

/// <summary>Many alarms at once become one message, and what goes beyond a quota waits: nothing disappears silently (spec NOT §11).</summary>
[Trait("layer", "U")]
[Trait("spec", "NOT")]
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
public sealed class FloodAndQuotaTests : IDisposable
{
    private const string Email = "email-default";

    private static readonly TimeSpan Window = TimeSpan.FromMinutes(2);

    private readonly NotificationsHarness _h = new();
    private readonly Dictionary<string, Guid> _channels = [];

    public void Dispose() => _h.Dispose();

    private async Task ChannelAsync(QuotaSettings? quota = null, ChannelKind kind = ChannelKind.Email, string? instance = null, WebhookSettings? webhook = null)
    {
        instance ??= kind == ChannelKind.Email ? Email : "sms";
        var id = _channels.TryGetValue(instance, out var known) ? known : _channels[instance] = Guid.CreateVersion7();
        await _h.Config.SaveChannelAsync(id, new ChannelDocument(instance, kind, Email: kind == ChannelKind.Email ? new EmailSettings("smtp.example.com", "wp@example.com") : null,
            Webhook: webhook, Quota: quota), Ct);
    }

    private async Task<Guid> AlarmAsync(string title, string band = "medium", NotificationPriority priority = NotificationPriority.Normal, string to = "guard@example.com",
        string path = "Site / Building A / Lobby", NotificationKind? kind = null, ChannelKind channel = ChannelKind.Email, DeviceId? device = null, RecipientRef? recipient = null)
    {
        var alarm = AlarmId.New();
        var model = AlarmModelJson(title).Replace("\"critical\"", "\"" + band + "\"", StringComparison.Ordinal).Replace("HQ / Lobby", path, StringComparison.Ordinal);
        (await _h.Router.SendAsync(Request(kind ?? NotificationKind.AlarmRaised, [recipient ?? new RecipientRef.Address(channel, to)], priority, model, [channel],
            new NotificationContext(Guid.CreateVersion7(), new NotificationIssuer("Alarms"), alarm, device)), Ct)).IsSuccess.ShouldBeTrue();
        _h.Clock.Advance(TimeSpan.FromMilliseconds(10));
        return alarm.Value;
    }

    private async Task<List<Guid>> AlarmsAsync(int count, NotificationPriority priority = NotificationPriority.Normal, string to = "guard@example.com")
    {
        var alarms = new List<Guid>();
        for (var i = 0; i < count; i++)
        {
            alarms.Add(await AlarmAsync("Alarm " + i, priority: priority, to: to));
        }

        return alarms;
    }

    /// <summary>Runs the worker until it finds nothing more to do.</summary>
    private async Task WorkAsync(string instance = Email)
    {
        while (await _h.Worker.RunOnceAsync(instance, Ct) > 0)
        {
        }
    }

    private async Task<Dictionary<MessageStatus, int>> StatusAsync() =>
        (await _h.MessagesAsync()).GroupBy(m => (MessageStatus)m.Status).ToDictionary(g => g.Key, g => g.Count());

    private List<(Guid Alarm, string Status, string? Why)> Timeline() => [.. _h.Log.Records
        .Select(r => _h.LogRegistry.DeserializeBody<AlarmNotificationStatusBody>(r.Envelope.Kind, r.Envelope.Body)).Select(b => (b.AlarmId, b.Status, b.Error))];

    private List<string> Sent() => [.. _h.Delivered.Select(d => d.Message.Subject ?? d.Message.Body)];

    private void NextHour() => _h.Clock.Advance(QuotaGate.NextHour(_h.Clock.GetUtcNow()) - _h.Clock.GetUtcNow());

    [Fact]
    public async Task NOT_U_056_Alarms_beyond_the_threshold_go_out_as_one_summary()
    {
        await ChannelAsync();
        var alarms = new List<Guid>();
        for (var i = 0; i < 17; i++)
        {
            alarms.Add(await AlarmAsync("Door " + i, i is 14 or 15 or 16 ? "high" : "medium", device: i % 2 == 0 ? DeviceId.New() : null,
                path: i % 2 == 0 ? "Site / Building A / Lobby" : "Site / Building A / Roof", kind: i == 13 ? NotificationKind.AlarmResolved : null));
        }

        var other = await AlarmAsync("Elsewhere", to: "other@example.com");
        await WorkAsync();
        _h.Delivered.Count.ShouldBe(6, "five one by one, and the one of the other person");
        (await StatusAsync()).ShouldBe(new Dictionary<MessageStatus, int> { [MessageStatus.Sent] = 6, [MessageStatus.Held] = 12 }, ignoreOrder: true);
        Timeline().Count.ShouldBe(6, "two minutes are not worth a line");

        _h.Clock.Advance(Window);
        await WorkAsync();

        var summary = _h.Delivered[6..].ShouldHaveSingleItem().Message;
        summary.Subject.ShouldBe("12 alarms in Site / Building A: 3 High, 9 Medium");
        summary.TextBody.ShouldNotBeNull();
        foreach (var said in new[] { "[High] Door 14 - Door 1", "[High] Door 16", "[Medium] Door 5", "[Medium] Door 6", "And 7 more", "Already over: 1", "https://wp.example.com/alarms" })
        {
            (summary.TextBody + summary.Body).ShouldContain(said);
        }

        summary.TextBody.ShouldNotContain("Door 7");
        summary.TextBody.ShouldNotContain("{{");
        (await StatusAsync()).ShouldBe(new Dictionary<MessageStatus, int> { [MessageStatus.Sent] = 19 });
        Timeline().Select(t => (t.Alarm, t.Status)).ShouldBe([.. alarms.Append(other).Select(a => (a, "sent"))], ignoreOrder: true);
        _h.Events.Kinds.ShouldBeEmpty();
    }

    [Fact]
    public async Task NOT_U_056_One_alarm_that_waited_goes_as_it_is_and_a_new_window_begins()
    {
        await ChannelAsync();
        await AlarmsAsync(6);
        await WorkAsync();
        _h.Clock.Advance(Window);
        await AlarmsAsync(5);
        await WorkAsync();
        Sent().Count.ShouldBe(11);
        Sent().ShouldNotContain(s => s.Contains("alarms", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("en", "7 alarms: 7 Medium - ")]
    [InlineData("fr", "7 alarmes : 7 Moyenne - ")]
    [InlineData("ar", "عدد الإنذارات 7: 7 متوسطة - ")]
    public async Task NOT_U_056_The_summary_is_in_the_language_of_the_reader(string language, string begins)
    {
        await ChannelAsync(kind: ChannelKind.Sms);
        var contact = ContactId.New();
        await _h.Config.SaveContactAsync(contact, new ContactDocument("Omar", null, "+212600000001", language, "UTC", [ChannelKind.Sms], null), null, Ct);
        for (var i = 0; i < 12; i++)
        {
            await AlarmAsync("Door " + i, path: "Building " + i, channel: ChannelKind.Sms, recipient: new RecipientRef.Contact(contact));
        }

        await WorkAsync("sms");
        _h.Clock.Advance(Window);
        await WorkAsync("sms");
        var text = _h.Delivered[^1].Message.Body;
        text.ShouldStartWith(begins);
        if (language != "ar")
        {
            Internal.Templates.SmsSegments.Of(text).Encoding.ShouldBe("gsm7", "one odd character would double the price");
        }
    }

    [Fact]
    public async Task NOT_U_057_Critical_alarms_go_one_by_one_and_count()
    {
        await ChannelAsync();
        await AlarmsAsync(8, NotificationPriority.Critical);
        var normal = await AlarmAsync("Normal");
        await AlarmAsync("Normal too");
        await WorkAsync();
        _h.Delivered.Count.ShouldBe(8);
        _h.Delivered.ShouldAllBe(d => d.Message.Priority == NotificationPriority.Critical);

        _h.Clock.Advance(Window);
        await WorkAsync();
        _h.Delivered.Count.ShouldBe(9);
        Timeline().ShouldContain((normal, "sent", null));
    }

    [Fact]
    public async Task NOT_U_058_A_message_beyond_the_quota_waits_for_room_and_the_alarm_says_so()
    {
        await ChannelAsync(new QuotaSettings(PerHour: 3));
        await AlarmsAsync(3, to: "a@example.com");
        await WorkAsync();
        var first = await AlarmAsync("First", to: "b@example.com");
        await WorkAsync();
        var second = await AlarmAsync("Second", to: "b@example.com");
        await WorkAsync();
        _h.Delivered.Count.ShouldBe(3);
        Timeline()[3..].ShouldBe([(first, "held", "quota"), (second, "held", "quota")]);
        (await _h.Gate.QuotaUseAsync(_h.Clock.GetUtcNow().AddDays(-1), Ct)).Waiting.ShouldBe(2);

        NextHour();
        await WorkAsync();
        _h.Delivered.Count.ShouldBe(4, "both in one message");
        Sent()[^1].ShouldStartWith("2 alarms");
        Timeline()[5..].ShouldBe([(first, "sent", null), (second, "sent", null)], ignoreOrder: true);
        (await _h.Gate.QuotaUseAsync(_h.Clock.GetUtcNow().AddDays(-1), Ct)).ShouldSatisfyAllConditions(u => u.Waiting.ShouldBe(0), u => u.Refused.ShouldBe(0), u => u.Exceeded.ShouldBe([]));
    }

    [Theory]
    [InlineData(NotificationPriority.Normal)]
    [InlineData(NotificationPriority.Critical)]
    public async Task NOT_U_058_A_counter_that_another_node_has_just_begun_has_room(NotificationPriority priority)
    {
        await ChannelAsync(new QuotaSettings(PerHour: 3, PerDay: 100, PerRecipientPerHour: 2));
        _h.OtherNode.Armed = true;
        var alarm = await AlarmAsync("Door", priority: priority);
        await WorkAsync();
        _h.OtherNode.Begun.Select(c => c.Split('|')[0]).ShouldBe(["flood", "day", "hour", "recipient"], ignoreOrder: true);
        Timeline().ShouldBe([(alarm, "sent", null)]);
        _h.Delivered.Count.ShouldBe(1);
    }

    [Fact]
    public async Task NOT_U_058_A_part_of_the_day_is_kept_for_critical()
    {
        await ChannelAsync(new QuotaSettings(PerDay: 25));
        for (var i = 0; i < 7; i++)
        {
            await AlarmAsync("Normal " + i, to: i + "@example.com");
        }

        await WorkAsync();
        _h.Delivered.Count.ShouldBe(5, "20 of 25 are kept");
        var late = await AlarmsAsync(21, NotificationPriority.Critical);
        await WorkAsync();
        _h.Delivered.Count.ShouldBe(25);
        Timeline().Where(t => t.Status == "failed").ShouldBe([(late[20], "failed", NotificationErrors.QuotaExceeded)]);
        Timeline().ShouldContain((late[20], "nobodyReached", UnreachedReport.NotDelivered));
        (await _h.Gate.QuotaUseAsync(_h.Clock.GetUtcNow().AddDays(-1), Ct)).ShouldSatisfyAllConditions(u => u.Waiting.ShouldBe(2), u => u.Refused.ShouldBe(1), u => u.Exceeded.ShouldBe([]));

        // Waiting ones go when the next day begins, not before.
        _h.Clock.Advance(TimeSpan.FromHours(14));
        await WorkAsync();
        _h.Delivered.Count.ShouldBe(25);
        _h.Clock.Advance(TimeSpan.FromHours(2));
        await WorkAsync();
        _h.Delivered.Count.ShouldBe(27);
    }

    [Fact]
    public async Task NOT_U_059_One_person_gets_at_most_so_many_critical_excepted()
    {
        await ChannelAsync(new QuotaSettings(PerRecipientPerHour: 2));
        await AlarmsAsync(4);
        await AlarmAsync("Other", to: "other@example.com");
        await WorkAsync();
        _h.Delivered.Count.ShouldBe(3);
        await AlarmsAsync(4, NotificationPriority.Critical);
        await WorkAsync();
        _h.Delivered.Count.ShouldBe(7);
        await AlarmAsync("Same person, other spelling", to: "Guard@Example.com");
        await WorkAsync();
        _h.Delivered.Count.ShouldBe(7);
    }

    [Fact]
    public async Task NOT_U_059_A_critical_message_without_room_goes_over_the_next_channel_at_once()
    {
        await ChannelAsync(new QuotaSettings(PerDay: 1), ChannelKind.Sms);
        await ChannelAsync();
        var contact = ContactId.New();
        await _h.Config.SaveContactAsync(contact, new ContactDocument("Omar", "omar@example.com", "+212600000001", "en", "UTC", [ChannelKind.Sms], null), null, Ct);
        await AlarmAsync("First", priority: NotificationPriority.Critical, channel: ChannelKind.Sms, recipient: new RecipientRef.Contact(contact));
        var second = await AlarmAsync("Second", priority: NotificationPriority.Critical, channel: ChannelKind.Sms, recipient: new RecipientRef.Contact(contact));
        await WorkAsync("sms");
        await WorkAsync();
        _h.Delivered.Select(d => d.Instance).ShouldBe(["sms", Email]);
        Timeline()[1..].ShouldBe([(second, "failed", NotificationErrors.QuotaExceeded), (second, "sent", null)]);
        (await _h.Gate.QuotaUseAsync(_h.Clock.GetUtcNow().AddDays(-1), Ct)).Refused.ShouldBe(1);
    }

    [Fact]
    public async Task NOT_U_059_A_site_can_let_critical_through_and_is_warned()
    {
        await ChannelAsync(new QuotaSettings(PerDay: 1, CriticalBeyondQuota: true));
        await AlarmsAsync(3, NotificationPriority.Critical);
        await AlarmAsync("Normal", to: "other@example.com");
        await WorkAsync();
        _h.Delivered.Count.ShouldBe(3);
        (await _h.Gate.QuotaUseAsync(_h.Clock.GetUtcNow().AddDays(-1), Ct)).ShouldSatisfyAllConditions(u => u.Waiting.ShouldBe(1), u => u.Refused.ShouldBe(0), u => u.Exceeded.ShouldBe([Email]));
    }

    [Fact]
    public async Task NOT_U_060_The_event_comes_once_an_hour_and_once_more_when_critical_stops()
    {
        await ChannelAsync(new QuotaSettings(PerDay: 20));
        await AlarmsAsync(4);
        await WorkAsync();
        _h.Events.Kinds.ShouldBe([QuotaGate.EventKind]);
        await AlarmsAsync(23, NotificationPriority.Critical);
        await WorkAsync();
        _h.Events.Kinds.ShouldBe([QuotaGate.EventKind, QuotaGate.EventKind, UnreachedReport.EventKind], ignoreOrder: true);
        var said = _h.Events.Payloads.Where(p => p.ContainsKey("limit")).ToList();
        said.Select(p => (p["channel"].AsString(), p["limit"].AsString(), p["critical"].AsBool())).ShouldBe([(Email, "day", false), (Email, "day", true)]);

        NextHour();
        await WorkAsync();
        _h.Events.Kinds.Count(k => k == QuotaGate.EventKind).ShouldBe(3, "still no room an hour later");
    }

    [Fact]
    public async Task NOT_U_102_A_summary_that_fails_is_said_for_every_alarm_and_tried_again_as_one()
    {
        await ChannelAsync();
        await AlarmsAsync(5);
        await WorkAsync();
        var held = await AlarmsAsync(4);
        await WorkAsync();
        _h.Clock.Advance(Window);
        _h.Outcome = (_, _) => DeliveryResult.Transient("busy");
        await WorkAsync();
        (await StatusAsync())[MessageStatus.Summarised].ShouldBe(4);
        for (var i = 0; i < 5; i++)
        {
            _h.Clock.Advance(TimeSpan.FromMinutes(31));
            await WorkAsync();
        }

        Timeline()[5..].ShouldBe([.. held.Select(a => (a, "failed", (string?)"busy")), .. held.Select(a => (a, "nobodyReached", (string?)UnreachedReport.NotDelivered))], ignoreOrder: true);
        _h.Events.Kinds.ShouldBe([UnreachedReport.EventKind], "one event, not one for each");
        (await _h.Outbox.UnreachedAsync(DateTimeOffset.MinValue, Ct)).Count.ShouldBe(4);

        var summary = (await _h.MessagesAsync()).Single(m => m.Kind == "alarm.summary");
        summary.Status.ShouldBe((short)MessageStatus.DeadLetter);
        _h.Outcome = (_, _) => DeliveryResult.Sent("p");
        (await _h.Admin.RetryAsync(summary.Id, UserId.New(), Ct)).IsSuccess.ShouldBeTrue();
        (await _h.Outbox.UnreachedAsync(DateTimeOffset.MinValue, Ct)).Count.ShouldBe(0);
        await WorkAsync();
        (await StatusAsync()).ShouldBe(new Dictionary<MessageStatus, int> { [MessageStatus.Sent] = 10 });
    }

    [Fact]
    public async Task NOT_U_102_A_summary_that_never_reaches_who_is_on_duty_calls_the_fallback()
    {
        await ChannelAsync();
        async Task<RecipientDocument> ContactAsync(string name)
        {
            var id = ContactId.New();
            await _h.Config.SaveContactAsync(id, new ContactDocument(name, name + "@example.com", null, "en", null, [ChannelKind.Email], null), null, Ct);
            return new(Contact: id.Value);
        }

        var roster = RosterId.New();
        await _h.Config.SaveRosterAsync(roster, new RosterDocument("Guards", null, [new RosterEntryDocument(1, null, null, null, null, [await ContactAsync("ada")])], [await ContactAsync("eve")]), 0, null, Ct);
        for (var i = 0; i < 8; i++)
        {
            await AlarmAsync("Alarm " + i, recipient: new RecipientRef.Roster(roster));
        }

        await WorkAsync();
        await _h.Calls.RunOnceAsync(Ct);
        _h.Outcome = (_, m) => m.Address == "ada@example.com" ? DeliveryResult.Permanent("no such mailbox") : DeliveryResult.Sent("p");
        _h.Clock.Advance(Window);
        await _h.Calls.RunOnceAsync(Ct);
        var waiting = await _h.CallsAsync();
        waiting.Count.ShouldBe(3, "the three that wait for the summary");
        waiting.ShouldAllBe(c => c.DueAt == null, "a message that waits may still arrive");
        await WorkAsync();

        // Nobody knows these alarms here, so the calls wait five minutes.
        _h.Clock.Advance(TimeSpan.FromMinutes(6));
        await _h.Calls.RunOnceAsync(Ct);
        await WorkAsync();
        _h.Delivered.Where(d => d.Message.Address == "eve@example.com").Select(d => d.Message.Subject!).Order(StringComparer.Ordinal).Select(x => x[^7..]).ShouldBe(["Alarm 5", "Alarm 6", "Alarm 7"]);
        (await _h.CallsAsync()).ShouldBeEmpty();
        _h.Events.Kinds.ShouldBeEmpty();
    }

    /// <summary>A roster with one person on duty and one as the fallback.</summary>
    private async Task<RosterId> RosterAsync(string? dutyPhone = null)
    {
        async Task<RecipientDocument> ContactAsync(string name, string? phone)
        {
            var id = ContactId.New();
            await _h.Config.SaveContactAsync(id, new ContactDocument(name, name + "@example.com", phone, "en", null, [ChannelKind.Email], null), null, Ct);
            return new(Contact: id.Value);
        }

        var roster = RosterId.New();
        await _h.Config.SaveRosterAsync(roster, new RosterDocument("Guards", null, [new RosterEntryDocument(1, null, null, null, null, [await ContactAsync("ada", dutyPhone)])], [await ContactAsync("eve", null)]), 0, null, Ct);
        return roster;
    }

    private List<(string To, string Title)> Told() => [.. _h.Delivered.Select(d => (d.Message.Address, (d.Message.Subject ?? d.Message.Body).Contains("Late", StringComparison.Ordinal) ? "Late" : "other"))];

    [Fact]
    public async Task NOT_U_106_Somebody_on_duty_does_not_wait_for_room()
    {
        // No room for e-mail in this hour: the SMS of the same person, at once.
        await ChannelAsync(new QuotaSettings(PerHour: 1));
        await ChannelAsync(kind: ChannelKind.Sms);
        await AlarmAsync("First", to: "other@example.com");
        await WorkAsync();
        await AlarmAsync("Late", recipient: new RecipientRef.Roster(await RosterAsync("+212600000001")));
        await WorkAsync();
        await WorkAsync("sms");
        Told()[1..].ShouldBe([("+212600000001", "Late")]);
        (await _h.Calls.RunOnceAsync(Ct)).ShouldBe(0, "somebody was told");
        _h.Events.Kinds.ShouldBe([QuotaGate.EventKind]);

        // Without another channel: the next turn, at once.
        _h.Delivered.Clear();
        var alarm = await AlarmAsync("Late", recipient: new RecipientRef.Roster(await RosterAsync()));
        await ChannelAsync(new QuotaSettings(PerHour: 1));
        await WorkAsync();
        await ChannelAsync(new QuotaSettings(PerHour: 100));
        _h.Clock.Advance(TimeSpan.FromMinutes(5.5));
        (await _h.Calls.RunOnceAsync(Ct)).ShouldBe(1);
        await WorkAsync();
        Told().ShouldBe([("eve@example.com", "Late")]);
        Timeline().Where(t => t.Alarm == alarm).Select(t => t.Status).ShouldBe(["failed", "sent"]);

        // What tells nobody to come (resolved) waits as before.
        await ChannelAsync(new QuotaSettings(PerHour: 1));
        await AlarmAsync("Over", kind: NotificationKind.AlarmResolved, recipient: new RecipientRef.Roster(await RosterAsync()));
        await WorkAsync();
        (await StatusAsync())[MessageStatus.Held].ShouldBe(1);
    }

    [Fact]
    public async Task NOT_U_107_The_time_of_a_roster_goes_on_during_a_flood_and_a_summary_without_room_calls_the_next()
    {
        await ChannelAsync(new QuotaSettings(PerHour: 5));
        var roster = await RosterAsync();
        await AlarmsAsync(5, to: "ada@example.com");
        await WorkAsync();
        await AlarmAsync("Late", recipient: new RecipientRef.Roster(roster) { Step = TimeSpan.FromMinutes(1) });
        await WorkAsync();
        (await StatusAsync())[MessageStatus.Held].ShouldBe(1);
        var call = (await _h.CallsAsync()).ShouldHaveSingleItem();
        call.DueAt.ShouldNotBeNull().ShouldBe(_h.Clock.GetUtcNow().AddMinutes(1), TimeSpan.FromSeconds(1), "the step does not wait for the summary");

        // Without a step: the window ends, there is no room, and nobody waits for the next hour.
        for (var i = 0; i < 3; i++)
        {
            await AlarmAsync("Late", recipient: new RecipientRef.Roster(roster));
        }

        await AlarmAsync("Not on duty", to: "ada@example.com");
        await WorkAsync();
        (await StatusAsync())[MessageStatus.Held].ShouldBe(5);
        _h.Clock.Advance(Window);
        await WorkAsync();
        var status = await StatusAsync();
        status[MessageStatus.Failed].ShouldBe(4);
        status[MessageStatus.Held].ShouldBe(1, "a message without a roster waits");
        (await _h.CallsAsync()).ShouldAllBe(c => c.DueAt <= _h.Clock.GetUtcNow());
        Timeline().Count(t => t == (t.Alarm, "held", QuotaGate.Quota)).ShouldBe(1);
    }

    [Fact]
    public async Task NOT_U_103_Other_messages_wait_a_day_at_most_and_a_code_does_not_wait()
    {
        await ChannelAsync(new QuotaSettings(PerDay: 20));
        await _h.Router.SendAsync(Request(NotificationKind.Custom, [new RecipientRef.Address(ChannelKind.Email, "a@example.com")], model: """{"message":{"subject":"S","text":"T"}}"""), Ct);
        await _h.Router.SendAsync(Request(NotificationKind.ContactVerification, [new RecipientRef.Address(ChannelKind.Email, "a@example.com")], model: """{"code":"123"}"""), Ct);
        await WorkAsync();
        async Task<List<(string, MessageStatus, string?)>> Rows() => [.. (await _h.MessagesAsync()).Select(m => (m.Kind, (MessageStatus)m.Status, m.Error)).Order()];
        (await Rows()).ShouldBe([("contact.verification", MessageStatus.Failed, NotificationErrors.QuotaExceeded), ("custom", MessageStatus.Queued, "quota")]);
        for (var i = 0; i < 24; i++)
        {
            NextHour();
            await WorkAsync();
        }

        (await Rows())[1].ShouldBe(("custom", MessageStatus.Queued, "quota"));
        NextHour();
        await WorkAsync();
        (await Rows())[1].ShouldBe(("custom", MessageStatus.Failed, NotificationErrors.QuotaExceeded));
        _h.Delivered.ShouldBeEmpty();
    }

    [Fact]
    public async Task NOT_U_103_A_program_gets_every_alarm_a_chat_gets_a_summary()
    {
        await ChannelAsync(kind: ChannelKind.Webhook, instance: "program", webhook: new WebhookSettings("https://hooks.example.com/a"));
        await ChannelAsync(kind: ChannelKind.Webhook, instance: "own", webhook: new WebhookSettings("https://hooks.example.com/b", BodyTemplate: "{}", Preset: "teams"));
        await ChannelAsync(kind: ChannelKind.Webhook, instance: "chat", webhook: new WebhookSettings("https://hooks.example.com/c", Preset: "teams"));
        foreach (var (instance, now, later) in new[] { ("program", 9, 9), ("own", 9, 9), ("chat", 5, 6) })
        {
            for (var i = 0; i < 9; i++)
            {
                await AlarmAsync("A" + i, to: instance, channel: ChannelKind.Webhook);
            }

            await WorkAsync(instance);
            _h.Delivered.Count(d => d.Instance == instance).ShouldBe(now, instance);
            _h.Clock.Advance(Window);
            await WorkAsync(instance);
            _h.Delivered.Count(d => d.Instance == instance).ShouldBe(later, instance);
        }

        using var card = System.Text.Json.JsonDocument.Parse(_h.Delivered[^1].Message.Body);
        card.RootElement.GetRawText().ShouldContain("4 alarms");
    }

    [Fact]
    public async Task NOT_U_104_A_message_is_counted_once_however_often_it_is_tried()
    {
        await ChannelAsync(new QuotaSettings(PerHour: 2));
        await AlarmAsync("First");
        _h.Outcome = (_, _) => DeliveryResult.Transient("busy");
        for (var i = 0; i < 3; i++)
        {
            await WorkAsync();
            _h.Clock.Advance(TimeSpan.FromMinutes(3));
        }

        _h.Delivered.Count.ShouldBe(3);
        _h.Outcome = (_, _) => DeliveryResult.Sent("p");
        await AlarmAsync("Second", to: "other@example.com");
        await WorkAsync();
        _h.Delivered[^1].Message.Address.ShouldBe("other@example.com");
    }

    [Fact]
    public async Task NOT_U_104_One_address_whose_summary_cannot_be_made_does_not_stop_the_others()
    {
        await ChannelAsync();
        await AlarmsAsync(7, to: "a@example.com");
        await AlarmsAsync(7, to: "b@example.com");
        await WorkAsync();
        _h.Clock.Advance(Window);
        _h.Interceptor.Refuses = r => r.Kind == "alarm.summary";
        await WorkAsync();
        (await StatusAsync())[MessageStatus.Held].ShouldBe(4, "still there");
        _h.Interceptor.Refuses = _ => false;
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        await WorkAsync();
        _h.Delivered.Count.ShouldBe(12);
    }

    [Fact]
    public async Task NOT_U_104_What_waits_is_not_purged_and_old_counters_are()
    {
        await ChannelAsync(new QuotaSettings(PerDay: 20));
        await AlarmsAsync(2);
        await WorkAsync();
        _h.Clock.Advance(TimeSpan.FromDays(100));
        await new RetentionPurger(_h.Outbox, _h.Options, _h.Clock, Microsoft.Extensions.Logging.Abstractions.NullLogger<RetentionPurger>.Instance).PurgeAsync(Ct);
        (await StatusAsync())[MessageStatus.Held].ShouldBe(2);
        await using var db = await _h.Factory.CreateDbContextAsync(Ct);
        db.QuotaCounters.ShouldBeEmpty();
    }

    [Fact]
    public async Task NOT_U_105_Limits_have_defaults_by_kind_and_are_validated()
    {
        static QuotaLimits Of(ChannelKind kind, QuotaSettings? quota = null) => QuotaLimits.Of(new ChannelDocument("x", kind, Quota: quota));
        Of(ChannelKind.Sms).ShouldBe(new QuotaLimits(100, 500, 20, false));
        Of(ChannelKind.Email).ShouldBe(new QuotaLimits(2000, null, null, false));
        Of(ChannelKind.Webhook).ShouldBe(new QuotaLimits(null, null, null, false));
        Of(ChannelKind.Sms, new QuotaSettings(PerDay: 1000)).ShouldBe(new QuotaLimits(100, 1000, 20, false));
        foreach (var (day, others) in new[] { (10, 0), (20, 0), (25, 5), (100, 80), (101, 80), (500, 400) })
        {
            Of(ChannelKind.Sms, new QuotaSettings(PerDay: day)).PerDayForOthers.ShouldBe(others);
        }

        var problems = await new ChannelValidator(_h.Vault).ValidateAsync(new ChannelDocument("mail", ChannelKind.Email, Email: new EmailSettings("h", "a@b.c"),
            Quota: new QuotaSettings(0, -1, 0)), Ct);
        problems.Select(p => p.Path + ":" + p.Reason).ShouldBe(["/quota/perHour:out_of_range", "/quota/perDay:out_of_range", "/quota/perRecipientPerHour:out_of_range"]);
    }
}
