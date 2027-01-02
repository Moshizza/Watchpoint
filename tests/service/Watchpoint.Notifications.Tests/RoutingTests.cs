using System.Diagnostics.CodeAnalysis;
using Shouldly;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Maintenance.Contracts;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Subscriptions;
using Watchpoint.Notifications.Internal;
using Watchpoint.Notifications.Internal.Storage;
using Watchpoint.Rights.Contracts;
using Xunit;
using static Watchpoint.Notifications.Tests.NotificationsHarness;

namespace Watchpoint.Notifications.Tests;

/// <summary>Router: validation, dedup, recipients, visibility, subscriptions, quiet hours, maintenance, culture, verification (spec NOT §4, §5).</summary>
[Trait("layer", "U")]
[Trait("spec", "NOT")]
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
public sealed class RoutingTests : IDisposable
{
    private readonly NotificationsHarness _h = new();

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task NOT_U_001_Request_validation_and_dedup_window()
    {
        await _h.AddChannelsAsync();
        var user = await _h.VerifiedUserAsync("Ada");

        var invalid = await _h.Router.SendAsync(Request(new NotificationKind("Bad Kind"), [new RecipientRef.User(user)]), Ct);
        invalid.IsSuccess.ShouldBeFalse();
        invalid.Error.Code.Value.ShouldBe(NotificationErrors.RequestInvalid);
        (await _h.Router.SendAsync(Request(NotificationKind.Custom, [new RecipientRef.User(user)], model: "[1]"), Ct)).Error.Code.Value.ShouldBe(NotificationErrors.RequestInvalid);

        var first = (await _h.Router.SendAsync(Request(NotificationKind.Custom, [new RecipientRef.User(user)], dedup: "k1"), Ct)).Value;
        first.Messages.ShouldBe(1);
        var second = (await _h.Router.SendAsync(Request(NotificationKind.Custom, [new RecipientRef.User(user)], dedup: "k1"), Ct)).Value;
        second.Duplicate.ShouldBeTrue();
        second.Messages.ShouldBe(0);

        _h.Clock.Advance(TimeSpan.FromMinutes(11));
        (await _h.Router.SendAsync(Request(NotificationKind.Custom, [new RecipientRef.User(user)], dedup: "k1"), Ct)).Value.Duplicate.ShouldBeFalse();
        (await _h.MessagesAsync()).Count.ShouldBe(2);
    }

    [Fact]
    public async Task NOT_U_002_Recipient_expansion_users_groups_contacts_addresses_with_permission()
    {
        await _h.AddChannelsAsync();
        var ada = await _h.VerifiedUserAsync("Ada");
        var bob = await _h.VerifiedUserAsync("Bob");
        var group = _h.Groups.Add(ada, bob);
        var contact = ContactId.New();
        await _h.Config.SaveContactAsync(contact, new ContactDocument("Carl", "carl@example.org", null, "fr", null, [ChannelKind.Email], null), null, Ct);

        RecipientRef[] recipients = [new RecipientRef.User(ada), new RecipientRef.Group(group), new RecipientRef.Contact(contact), new RecipientRef.Address(ChannelKind.Email, "ops@example.net")];
        var caller = UserId.New();
        var context = new NotificationContext(Guid.NewGuid(), new NotificationIssuer("Scripts", caller, Configured: false));

        var denied = await _h.Router.SendAsync(Request(NotificationKind.Custom, recipients, context: context), Ct);
        denied.Error.Code.Value.ShouldBe(NotificationErrors.AddressForbidden);

        _h.Rights.Grant(caller, "config.notifications.edit");
        var ticket = (await _h.Router.SendAsync(Request(NotificationKind.Custom, recipients, context: context), Ct)).Value;
        ticket.Messages.ShouldBe(4); // Ada once (direct and via the group), Bob, Carl, the ad-hoc address
        (await _h.MessagesAsync()).Select(m => m.Address).Order().ShouldBe(["ada@example.com", "bob@example.com", "carl@example.org", "ops@example.net"]);

        (await _h.Router.SendAsync(Request(NotificationKind.Custom, [new RecipientRef.Address(ChannelKind.Email, "not-an-address")]), Ct))
            .Error.Code.Value.ShouldBe(NotificationErrors.AddressInvalid);
    }

    [Fact]
    public async Task NOT_U_003_Disabled_and_template_users_are_excluded()
    {
        await _h.AddChannelsAsync();
        var active = await _h.VerifiedUserAsync("Ada");
        var disabled = _h.Users.Add("Off", email: "off@example.com", enabled: false);
        await _h.VerifyAsync(disabled, ChannelKind.Email, "off@example.com");
        var template = _h.Users.Add("Tpl", email: "tpl@example.com", kind: UserKind.Template);
        await _h.VerifyAsync(template, ChannelKind.Email, "tpl@example.com");

        var ticket = (await _h.Router.SendAsync(Request(NotificationKind.Custom, [new RecipientRef.Group(_h.Groups.Add(active, disabled, template))]), Ct)).Value;

        ticket.Messages.ShouldBe(1);
        (await _h.MessagesAsync()).Single().RecipientId.ShouldBe(active.Value);
    }

    [Fact]
    public async Task NOT_U_004_Alarm_visibility_per_user_scope_and_priority_range()
    {
        await _h.AddChannelsAsync();
        var device = DeviceId.New();
        var seesAll = await _h.VerifiedUserAsync("All");
        var seesDevice = await _h.VerifiedUserAsync("Scoped");
        var otherScope = await _h.VerifiedUserAsync("Other");
        var lowOnly = await _h.VerifiedUserAsync("Low");
        _h.Rights.Scopes[seesDevice] = [device];
        _h.Rights.Scopes[otherScope] = [DeviceId.New()];
        _h.Rights.Priorities[lowOnly] = new PriorityRange(300, 1000);

        var context = new NotificationContext(Guid.NewGuid(), new NotificationIssuer("Alarms"), AlarmId.New(), device, AlarmPriority: 50);
        var group = _h.Groups.Add(seesAll, seesDevice, otherScope, lowOnly);
        (await _h.Router.SendAsync(Request(NotificationKind.AlarmRaised, [new RecipientRef.Group(group)], NotificationPriority.Critical, AlarmModelJson(), context: context), Ct))
            .Value.Messages.ShouldBe(2);
        (await _h.MessagesAsync()).Select(m => m.RecipientId).ShouldBe([seesAll.Value, seesDevice.Value], ignoreOrder: true);

        // Non-alarm kinds are not filtered by alarm rights; external contacts never are.
        (await _h.Router.SendAsync(Request(NotificationKind.Custom, [new RecipientRef.Group(group)], context: context), Ct)).Value.Messages.ShouldBe(4);
    }

    [Fact]
    public async Task NOT_U_005_Subscriptions_match_kinds_priority_locations_categories_types_intersected_with_rights()
    {
        await _h.AddChannelsAsync();
        var building = LocationId.New();
        var room = LocationId.New();
        _h.Parents[room] = [building];
        var device = DeviceId.New();
        var all = await _h.VerifiedUserAsync("All");
        var highOnly = await _h.VerifiedUserAsync("High");
        var elsewhere = await _h.VerifiedUserAsync("Elsewhere");
        var categories = await _h.VerifiedUserAsync("Cat");
        var types = await _h.VerifiedUserAsync("Type");
        var blind = await _h.VerifiedUserAsync("Blind");
        _h.Rights.Scopes[blind] = [];

        async Task Subscribe(UserId user, SubscriptionFilter filter, params NotificationKind[] kinds) =>
            await _h.Config.SaveSubscriptionAsync(new Subscription(SubscriptionId.New(), user, kinds, filter, [ChannelKind.Email], null, true), Ct);
        await Subscribe(all, SubscriptionFilter.All, NotificationKind.AlarmRaised);
        await Subscribe(highOnly, SubscriptionFilter.All with { MinPriority = NotificationPriority.Critical }, NotificationKind.AlarmRaised);
        await Subscribe(elsewhere, SubscriptionFilter.All with { Locations = [LocationId.New()] }, NotificationKind.AlarmRaised);
        await Subscribe(categories, SubscriptionFilter.All with { Categories = ["fire"], Locations = [building] }, NotificationKind.AlarmRaised);
        await Subscribe(types, SubscriptionFilter.All with { DeviceTypes = ["acme.door"] }, NotificationKind.AlarmRaised);
        await Subscribe(blind, SubscriptionFilter.All, NotificationKind.AlarmRaised);
        await Subscribe(all, SubscriptionFilter.All, NotificationKind.ReportReady);

        var context = new NotificationContext(Guid.NewGuid(), new NotificationIssuer("Alarms"), AlarmId.New(), device, room, AlarmPriority: 150, Category: "intrusion", DeviceType: "acme.door");
        await _h.Router.SendAsync(Request(NotificationKind.AlarmRaised, [], NotificationPriority.High, AlarmModelJson(), context: context), Ct);

        (await _h.MessagesAsync()).Select(m => m.RecipientId).ShouldBe([all.Value, types.Value], ignoreOrder: true);
    }

    [Fact]
    public async Task NOT_U_096_Reports_and_verification_codes_are_for_their_recipients_alone()
    {
        await _h.AddChannelsAsync();
        var named = await _h.VerifiedUserAsync("Named");
        var subscriber = await _h.VerifiedUserAsync("Subscriber");
        await _h.Config.SaveSubscriptionAsync(new Subscription(SubscriptionId.New(), subscriber, NotificationKind.All, SubscriptionFilter.All, [ChannelKind.Email], null, true), Ct);
        NotificationKind[] own = [NotificationKind.ReportReady, NotificationKind.ReportFailed, NotificationKind.ReportStopped, NotificationKind.LicenceAnswered, NotificationKind.LicenceDue, NotificationKind.LicenceWarning, NotificationKind.LicenceTest, NotificationKind.ScriptMessage, NotificationKind.ContactVerification];
        foreach (var kind in own)
        {
            (await _h.Router.SendAsync(Request(kind, [new RecipientRef.User(named)]), Ct)).Value.Messages.ShouldBe(1, kind.Value);
        }

        (await _h.MessagesAsync()).ShouldAllBe(m => m.RecipientId == named.Value);
        (await _h.Router.SendAsync(Request(NotificationKind.Custom, [new RecipientRef.User(named)]), Ct)).Value.Messages.ShouldBe(2);
    }

    [Fact]
    public async Task NOT_U_097_A_request_with_a_known_id_is_not_sent_again_however_late()
    {
        await _h.AddChannelsAsync();
        var user = await _h.VerifiedUserAsync("Ada");
        var request = Request(NotificationKind.ReportReady, [new RecipientRef.User(user)]) with { Id = Guid.NewGuid() };
        (await _h.Router.SendAsync(request, Ct)).Value.ShouldBe(new NotificationTicket(request.Id.Value, 1));
        _h.Clock.Advance(TimeSpan.FromDays(2));
        (await _h.Router.SendAsync(request, Ct)).Value.ShouldBe(new NotificationTicket(request.Id.Value, 0, Duplicate: true));
        (await _h.MessagesAsync()).Count.ShouldBe(1);

        // Two nodes at the same moment: the database lets one in.
        (await _h.Outbox.EnqueueAsync(new RequestRecord { Id = request.Id.Value, Kind = "report.ready", CreatedAt = _h.Clock.GetUtcNow() }, [], Ct)).ShouldBeFalse();
    }

    [Fact]
    public async Task NOT_U_098_The_link_opens_the_page_of_the_request_or_is_left_out()
    {
        await _h.AddChannelsAsync();
        var user = await _h.VerifiedUserAsync("Ada");
        var context = new NotificationContext(Guid.NewGuid(), new NotificationIssuer("Reports"), Page: "/reports/runs/7");
        const string Model = """{"report":{"name":"Night shift","period":"24 Dec 2026","generatedAt":"2026-12-25T06:00:00Z"}}""";
        await _h.Router.SendAsync(Request(NotificationKind.ReportReady, [new RecipientRef.User(user)], model: Model, context: context), Ct);
        await _h.Router.SendAsync(Request(NotificationKind.ReportReady, [new RecipientRef.User(user)], model: Model[..^1] + ",\"link\":{}}"), Ct);
        var bodies = (await _h.MessagesAsync()).OrderBy(m => m.CreatedAt).ThenBy(m => m.Id).Select(m => m.Body).ToList();
        bodies[0].ShouldContain("href=\"https://wp.example.com/reports/runs/7\"");
        bodies[1].ShouldNotContain("href");
        bodies.ShouldAllBe(b => b.Contains("Night shift") && b.Contains("24 Dec 2026"));
    }

    [Fact]
    public async Task NOT_U_006_Quiet_hours_drop_or_delay_and_critical_always_delivered()
    {
        await _h.AddChannelsAsync();
        var user = await _h.VerifiedUserAsync("Ada");
        var now = _h.Clock.GetUtcNow();
        _h.Calendar.Periods["night"] = (now.AddHours(-1), now.AddHours(3));
        await _h.Config.SaveUserSettingsAsync(user, new UserNotificationSettings(QuietCalendar: "night"), Ct);

        var alarm = new NotificationContext(Guid.NewGuid(), new NotificationIssuer("Alarms"), AlarmId.New(), AlarmPriority: 400);
        (await _h.Router.SendAsync(Request(NotificationKind.AlarmRaised, [new RecipientRef.User(user)], NotificationPriority.Normal, AlarmModelJson(), context: alarm), Ct))
            .Value.Suppressed.ShouldBe(1);
        (await _h.Router.SendAsync(Request(NotificationKind.AlarmRaised, [new RecipientRef.User(user)], NotificationPriority.Critical, AlarmModelJson(), context: alarm), Ct))
            .Value.Messages.ShouldBe(1);
        (await _h.Router.SendAsync(Request(NotificationKind.ReportReady, [new RecipientRef.User(user)]), Ct)).Value.Messages.ShouldBe(1);

        var rows = await _h.MessagesAsync();
        rows.Single(m => m.Status == (short)MessageStatus.Suppressed).Error.ShouldBe("quiet_hours");
        rows.Single(m => m.Kind == "alarm.raised" && m.Status == (short)MessageStatus.Queued).NextAttemptAt.ShouldBe(now);
        rows.Single(m => m.Kind == "report.ready").NextAttemptAt.ShouldBe(now.AddHours(3));

        // "Deliver later" chosen by the user delays alarm kinds too; explicitly off drops reports.
        await _h.Config.SaveUserSettingsAsync(user, new UserNotificationSettings(QuietCalendar: "night", DeliverLater: false), Ct);
        (await _h.Router.SendAsync(Request(NotificationKind.ReportReady, [new RecipientRef.User(user)]), Ct)).Value.Suppressed.ShouldBe(1);
        await _h.Config.SaveUserSettingsAsync(user, new UserNotificationSettings(QuietCalendar: "night", DeliverLater: true), Ct);
        (await _h.Router.SendAsync(Request(NotificationKind.AlarmRaised, [new RecipientRef.User(user)], NotificationPriority.Normal, AlarmModelJson(), context: alarm), Ct))
            .Value.Messages.ShouldBe(1);
    }

    [Fact]
    public async Task NOT_U_007_Maintenance_policy_suppress_and_critical_only()
    {
        await _h.AddChannelsAsync();
        var user = await _h.VerifiedUserAsync("Ada");
        var alarm = new NotificationContext(Guid.NewGuid(), new NotificationIssuer("Alarms"), AlarmId.New(), AlarmPriority: 50);
        Task<Kernel.Results.Result<NotificationTicket>> Send(NotificationKind kind, NotificationPriority priority) =>
            _h.Router.SendAsync(Request(kind, [new RecipientRef.User(user)], priority, kind.IsAlarm ? AlarmModelJson() : "{}", context: kind.IsAlarm ? alarm : null), Ct);

        var suppress = _h.Maintenance.Start(MaintenanceNotificationMode.Suppress);
        (await Send(NotificationKind.AlarmRaised, NotificationPriority.Critical)).Value.Messages.ShouldBe(0);
        (await Send(NotificationKind.ReportReady, NotificationPriority.Normal)).Value.Messages.ShouldBe(0);
        (await Send(NotificationKind.MaintenanceStarted, NotificationPriority.Normal)).Value.Messages.ShouldBe(1);
        (await Send(NotificationKind.SystemEvent, NotificationPriority.Normal)).Value.Messages.ShouldBe(1);
        _h.Maintenance.End(suppress);

        _h.Maintenance.Start(MaintenanceNotificationMode.CriticalOnly);
        (await Send(NotificationKind.AlarmRaised, NotificationPriority.High)).Value.Messages.ShouldBe(0);
        (await Send(NotificationKind.AlarmRaised, NotificationPriority.Critical)).Value.Messages.ShouldBe(1);
        (await Send(NotificationKind.ReportReady, NotificationPriority.Low)).Value.Messages.ShouldBe(1);
    }

    [Fact]
    public async Task NOT_U_008_Language_and_time_zone_per_recipient()
    {
        await _h.AddChannelsAsync();
        var en = await _h.VerifiedUserAsync("Ada", "en", "America/New_York");
        var fr = await _h.VerifiedUserAsync("Bea", "fr", "Europe/Paris");
        var ar = await _h.VerifiedUserAsync("Cyd", "ar", "Asia/Riyadh");
        var context = new NotificationContext(Guid.NewGuid(), new NotificationIssuer("Alarms"), AlarmId.New(), AlarmPriority: 50);

        await _h.Router.SendAsync(Request(NotificationKind.AlarmRaised, [new RecipientRef.User(en), new RecipientRef.User(fr), new RecipientRef.User(ar)],
            NotificationPriority.Critical, AlarmModelJson(), context: context), Ct);

        var rows = (await _h.MessagesAsync()).ToDictionary(m => m.RecipientId!.Value);
        rows[en.Value].Subject.ShouldBe("[Critical] Door forced");
        rows[en.Value].Body.ShouldContain("3:30"); // 08:30Z in New York
        rows[fr.Value].Subject.ShouldBe("[Critique] Door forced");
        rows[fr.Value].Body.ShouldContain("09:30"); // Paris
        rows[fr.Value].Culture.ShouldBe("fr");
        rows[ar.Value].Subject.ShouldBe("[حرجة] Door forced");
        rows[ar.Value].TimeZone.ShouldBe("Asia/Riyadh");
    }

    [Fact]
    public async Task NOT_U_009_Unverified_addresses_are_skipped_except_for_verification()
    {
        await _h.AddChannelsAsync();
        var user = _h.Users.Add("Ada", email: "ada@example.com");

        (await _h.Router.SendAsync(Request(NotificationKind.Custom, [new RecipientRef.User(user)]), Ct)).Value.Messages.ShouldBe(0);

        (await _h.Verification.StartAsync(user, ChannelKind.Email, Ct)).IsSuccess.ShouldBeTrue();
        var rows = await _h.MessagesAsync();
        rows.Single().Kind.ShouldBe("contact.verification");
        rows.Single().Address.ShouldBe("ada@example.com");

        // Verified, then the address changes: unverified again.
        await _h.VerifyAsync(user, ChannelKind.Email, "ada@example.com");
        (await _h.Router.SendAsync(Request(NotificationKind.Custom, [new RecipientRef.User(user)]), Ct)).Value.Messages.ShouldBe(1);
        _h.Users.SetEmail(user, "ada@new.example.com");
        (await _h.Router.SendAsync(Request(NotificationKind.Custom, [new RecipientRef.User(user)]), Ct)).Value.Messages.ShouldBe(0);
    }
}
