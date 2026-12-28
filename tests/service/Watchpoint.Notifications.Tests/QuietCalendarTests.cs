using Shouldly;
using Watchpoint.Kernel.Ids;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Subscriptions;
using Watchpoint.Notifications.Internal;
using Watchpoint.Notifications.Internal.Contacts;
using Watchpoint.Scheduling.Contracts;
using Watchpoint.Testing.Scheduling;
using Xunit;

namespace Watchpoint.Notifications.Tests;

/// <summary>The calendars of quiet hours are reported to the scheduling module and must exist (spec NOT §5, SCH §7; T3.02f).</summary>
[Trait("layer", "U")]
[Trait("spec", "NOT")]
public sealed class QuietCalendarTests : IDisposable
{
    private readonly NotificationsHarness _h = new();
    private readonly FakeCalendarUsage _usage = new("night");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task NOT_U_071_Quiet_hours_report_their_calendar_and_need_one_that_exists()
    {
        var calendars = new QuietCalendars(_h.Config, _h.Users, _usage);
        var service = new SubscriptionService(_h.Config, _h.Rights, _h.Clock, calendars);
        var ann = _h.Users.Add("Ann");
        _h.Rights.Grant(ann, SubscriptionService.SubscribePermission);
        Subscription With(string? calendar) => new(SubscriptionId.New(), ann, [new NotificationKind("alarm.raised")], new SubscriptionFilter(default, [], [], []), [ChannelKind.Email], calendar, true);

        var refused = (await service.SaveAsync(ann, With("gone"), Ct)).Error.FieldErrors.ShouldHaveSingleItem();
        (refused.Path, refused.Code.Value, refused.Args["calendar"]).ShouldBe(("/quietCalendar", NotificationErrors.CalendarUnknown, (object?)"gone"));

        var night = With("night");
        (await service.SaveAsync(ann, night, Ct)).IsSuccess.ShouldBeTrue();
        (await service.SaveAsync(ann, With(null), Ct)).IsSuccess.ShouldBeTrue();
        await _h.Config.SaveUserSettingsAsync(ann, new UserNotificationSettings("night"), Ct);
        await _h.Config.SaveUserSettingsAsync(UserId.New(), new UserNotificationSettings("night"), Ct);

        (await calendars.GetReferencesAsync(Ct)).ShouldBe(
        [
            new CalendarReference("night", QuietCalendars.SubscriptionKind, night.Id.Value, "Ann", "config.notifications.view") { PersonalTo = ann.Value },
            new CalendarReference("night", QuietCalendars.SettingsKind, ann.Value, "Ann", "config.notifications.view") { PersonalTo = ann.Value },
        ], ignoreOrder: true);

        // The calendar is deleted: the quiet hours count as none, and the user is told.
        calendars.IsMissing("night").ShouldBeFalse();
        _usage.Calendars.Remove("night");
        calendars.IsMissing("night").ShouldBeTrue();
        calendars.IsMissing(null).ShouldBeFalse();
        NotificationsEndpoints.UserNotificationSettingsDto.Of(new UserNotificationSettings("night"), calendars).QuietCalendarMissing.ShouldBeTrue();
        NotificationsEndpoints.SubscriptionDto.Of(night, calendars).QuietCalendarMissing.ShouldBeTrue();
    }
}
