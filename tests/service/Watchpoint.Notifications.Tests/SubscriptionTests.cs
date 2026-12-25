using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using NodaTime;
using Shouldly;
using Watchpoint.Api.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Subscriptions;
using Watchpoint.Notifications.Internal;
using Watchpoint.Notifications.Internal.Contacts;
using Watchpoint.Notifications.Internal.Routing;
using Watchpoint.Scheduling;
using Xunit;
using static Watchpoint.Notifications.Tests.NotificationsHarness;
using Calendar = Watchpoint.Scheduling.Calendar;

namespace Watchpoint.Notifications.Tests;

/// <summary>Subscriptions for oneself and for others, their filter, and quiet hours with real calendars (spec NOT §4.1, §4.2).</summary>
[Trait("layer", "U")]
[Trait("spec", "NOT")]
public sealed class SubscriptionTests : IDisposable
{
    private readonly NotificationsHarness _h = new();
    private readonly SubscriptionService _subscriptions;

    public SubscriptionTests() => _subscriptions = new SubscriptionService(_h.Config, _h.Rights, _h.Clock, new QuietCalendars(_h.Config, _h.Users, _h.Calendars));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task NOT_U_061_Own_subscriptions_need_one_permission_those_of_others_another()
    {
        var (ann, editor, stranger) = (UserId.New(), UserId.New(), UserId.New());
        _h.Rights.Grant(ann, SubscriptionService.SubscribePermission);
        _h.Rights.Grant(editor, SubscriptionService.EditPermission);

        (await _subscriptions.SaveAsync(ann, Of(ann), Ct)).IsSuccess.ShouldBeTrue();
        (await _subscriptions.SaveAsync(editor, Of(ann), Ct)).IsSuccess.ShouldBeTrue();
        (await _subscriptions.SaveAsync(editor, Of(editor), Ct)).IsSuccess.ShouldBeTrue("who may edit those of all may edit the own");
        (await _subscriptions.ListAsync(editor, ann, Ct)).Value.Count.ShouldBe(2);

        (await _subscriptions.SaveAsync(ann, Of(editor), Ct)).Error.Code.ShouldBe(CommonErrorCodes.Forbidden);
        (await _subscriptions.ListAsync(ann, editor, Ct)).Error.Code.ShouldBe(CommonErrorCodes.Forbidden);
        (await _subscriptions.SaveAsync(stranger, Of(stranger), Ct)).Error.Code.ShouldBe(CommonErrorCodes.Forbidden);
        (await _subscriptions.DeleteAsync(stranger, ann, SubscriptionId.New(), Ct)).Error.Code.ShouldBe(CommonErrorCodes.Forbidden);
    }

    [Fact]
    public async Task NOT_U_062_The_subscription_of_one_user_cannot_be_taken_or_deleted_through_another()
    {
        var (ann, bob, editor) = (UserId.New(), UserId.New(), UserId.New());
        _h.Rights.Grant(ann, SubscriptionService.SubscribePermission);
        _h.Rights.Grant(editor, SubscriptionService.EditPermission);
        var bobs = Of(bob);
        (await _subscriptions.SaveAsync(editor, bobs, Ct)).IsSuccess.ShouldBeTrue();

        (await _subscriptions.SaveAsync(ann, bobs with { User = ann }, Ct)).Error.Code.Value.ShouldBe(NotificationErrors.SubscriptionNotFound);
        (await _subscriptions.DeleteAsync(ann, ann, bobs.Id, Ct)).Error.Code.Value.ShouldBe(NotificationErrors.SubscriptionNotFound);
        (await _subscriptions.DeleteAsync(editor, ann, bobs.Id, Ct)).Error.Code.Value.ShouldBe(NotificationErrors.SubscriptionNotFound);
        (await _subscriptions.ListAsync(editor, bob, Ct)).Value.ShouldHaveSingleItem().Id.ShouldBe(bobs.Id);
        (await _subscriptions.DeleteAsync(editor, bob, bobs.Id, Ct)).IsSuccess.ShouldBeTrue();
        (await _subscriptions.ListAsync(editor, bob, Ct)).Value.ShouldBeEmpty();
    }

    [Fact]
    public async Task NOT_U_063_A_subscription_without_a_kind_or_channel_that_a_person_has_is_refused()
    {
        var ann = UserId.New();
        _h.Rights.Grant(ann, SubscriptionService.SubscribePermission);
        async Task<string[]> Paths(Subscription s) => [.. (await _subscriptions.SaveAsync(ann, s, Ct)).Error.FieldErrors.Select(f => f.Path)];

        (await Paths(Of(ann) with { Kinds = [] })).ShouldBe(["/kinds"]);
        (await Paths(Of(ann) with { Kinds = [new NotificationKind("not a kind")], Channels = [] })).ShouldBe(["/kinds", "/channels"]);
        (await Paths(Of(ann) with { Channels = [ChannelKind.Webhook] })).ShouldBe(["/channels"]);
        (await Paths(Of(ann) with { QuietCalendar = "gone" })).ShouldBe(["/quietCalendar"]);
    }

    [Fact]
    public void NOT_U_064_The_filter_of_the_API_has_the_names_and_values_the_user_interface_uses()
    {
        var location = Guid.Parse("0197a000-0000-7000-8000-000000000001");
        var json = """{"kinds":["alarm.raised"],"filter":{"minPriority":"high","locations":["0197a000-0000-7000-8000-000000000001"],"categories":["access"],"deviceTypes":["ac.door"]},"channels":["email","sms"],"quietCalendar":"night"}""";
        var body = System.Text.Json.JsonSerializer.Deserialize<NotificationsEndpoints.SubscriptionBody>(json, ApiJson.Options)!;
        var read = body.ToSubscription(SubscriptionId.New(), UserId.New());
        (read.Enabled, read.QuietCalendar, read.Filter.MinPriority).ShouldBe((true, "night", NotificationPriority.High));
        read.Filter.Locations.ShouldBe([LocationId.From(location)]);
        read.Channels.ShouldBe([ChannelKind.Email, ChannelKind.Sms]);

        var written = System.Text.Json.JsonSerializer.SerializeToElement(
            NotificationsEndpoints.SubscriptionDto.Of(read, new QuietCalendars(_h.Config, _h.Users, _h.Calendars)), ApiJson.Options);
        written.GetProperty("filter").GetRawText().ShouldBe(System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(json).GetProperty("filter").GetRawText());
        written.GetProperty("quietCalendarMissing").GetBoolean().ShouldBeFalse();

        // Left out: everything, by e-mail.
        var all = System.Text.Json.JsonSerializer.Deserialize<NotificationsEndpoints.SubscriptionBody>("""{"kinds":["alarm.raised"]}""", ApiJson.Options)!.ToSubscription(SubscriptionId.New(), UserId.New());
        (all.Filter.MinPriority, all.Filter.Locations.Count, all.Channels.Single()).ShouldBe((NotificationPriority.Low, 0, ChannelKind.Email));
    }

    [Theory]
    [InlineData("2026-12-17T21:59:00+01:00", null)]
    [InlineData("2026-12-17T22:00:00+01:00", "2026-12-18T06:00:00+01:00")]
    [InlineData("2026-12-18T00:00:00+01:00", "2026-12-18T06:00:00+01:00")]
    [InlineData("2027-03-27T23:00:00+01:00", "2027-03-28T06:00:00+02:00")] // one hour shorter
    [InlineData("2026-10-24T23:00:00+02:00", "2026-10-25T06:00:00+01:00")] // one hour longer
    [InlineData("2026-10-25T02:30:00+02:00", "2026-10-25T06:00:00+01:00")]
    [InlineData("2026-10-25T02:30:00+01:00", "2026-10-25T06:00:00+01:00")]
    public void NOT_U_065_Quiet_nights_end_at_the_same_local_time_when_the_clock_changes(string at, string? until)
    {
        var decision = new QuietHours(Night()).Decide("night", null, NotificationKind.ReportReady, NotificationPriority.Normal, Parse(at));
        decision.Deliver.ShouldBeTrue();
        decision.NotBefore.ShouldBe(until is null ? null : Parse(until));
    }

    [Fact]
    public async Task NOT_U_066_A_delayed_message_leaves_when_the_quiet_hours_end_and_not_before()
    {
        await _h.AddChannelsAsync();
        var ada = await _h.VerifiedUserAsync("Ada");
        var now = _h.Clock.GetUtcNow();
        _h.Calendar.Periods["night"] = (now.AddHours(-1), now.AddHours(3));
        await _h.Config.SaveUserSettingsAsync(ada, new UserNotificationSettings("night"), Ct);
        (await _h.Router.SendAsync(Request(NotificationKind.ReportReady, [new RecipientRef.User(ada)]), Ct)).Value.Messages.ShouldBe(1);

        _h.Clock.Advance(TimeSpan.FromHours(3) - TimeSpan.FromSeconds(1));
        (await _h.Worker.RunOnceAsync("email-default", Ct)).ShouldBe(0);
        _h.Clock.Advance(TimeSpan.FromSeconds(1));
        (await _h.Worker.RunOnceAsync("email-default", Ct)).ShouldBe(1);
        _h.Delivered.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task NOT_U_067_The_quiet_hours_of_a_subscription_hold_for_what_it_brings_only()
    {
        await _h.AddChannelsAsync();
        var ada = await _h.VerifiedUserAsync("Ada");
        _h.Rights.Grant(ada, SubscriptionService.SubscribePermission);
        var now = _h.Clock.GetUtcNow();
        _h.Calendar.Periods["night"] = (now.AddHours(-1), now.AddHours(3));
        (await _subscriptions.SaveAsync(ada, Of(ada) with { QuietCalendar = "night" }, Ct)).IsSuccess.ShouldBeTrue();
        var context = new NotificationContext(Guid.NewGuid(), new NotificationIssuer("Alarms"), AlarmId.New(), AlarmPriority: 400);

        (await _h.Router.SendAsync(Request(NotificationKind.AlarmRaised, [], NotificationPriority.Normal, AlarmModelJson(), context: context), Ct)).Value.Suppressed.ShouldBe(1);
        (await _h.Router.SendAsync(Request(NotificationKind.AlarmRaised, [], NotificationPriority.Critical, AlarmModelJson(), context: context), Ct)).Value.Messages.ShouldBe(1);
        (await _h.Router.SendAsync(Request(NotificationKind.AlarmRaised, [new RecipientRef.User(ada)], NotificationPriority.Normal, AlarmModelJson(),
            context: context with { AlarmId = AlarmId.New() }), Ct)).Value.Messages.ShouldBe(1, "somebody asked for Ada by name");
    }

    private static DateTimeOffset Parse(string at) => DateTimeOffset.Parse(at, CultureInfo.InvariantCulture);

    private static Subscription Of(UserId user) =>
        new(SubscriptionId.New(), user, [NotificationKind.AlarmRaised], new SubscriptionFilter(NotificationPriority.Low, [], [], []), [ChannelKind.Email], null, true);

    /// <summary>22:00 to 06:00 in Paris, every day, with the calendars of the product.</summary>
    private static RealCalendar Night()
    {
        IReadOnlyList<TimeRange> ranges = [new TimeRange(new LocalTime(0, 0), new LocalTime(6, 0)), TimeRange.UntilMidnight(new LocalTime(22, 0))];
        var service = new CalendarService(NullLogger<CalendarService>.Instance);
        service.Upsert(new Calendar(CalendarId.New(), "night", LocalizedName.Of("Night"), "Europe/Paris",
            Enumerable.Range(1, 7).ToDictionary(d => (IsoDayOfWeek)d, _ => ranges), [], [], null, null, 1)).IsSuccess.ShouldBeTrue();
        return new RealCalendar(service);
    }

    private sealed class RealCalendar(CalendarService service) : IQuietHoursCalendar
    {
        public bool IsActive(string calendarKey, DateTimeOffset instant) => service.IsActive(calendarKey, instant);

        public DateTimeOffset? NextTransition(string calendarKey, DateTimeOffset after) => service.NextTransition(calendarKey, after);
    }
}
