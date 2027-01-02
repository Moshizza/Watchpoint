using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Kernel.Ids;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Channels;
using Watchpoint.Notifications.Internal;
using Watchpoint.Notifications.Internal.Outbox;
using Watchpoint.Notifications.Internal.Routing;
using Xunit;
using static Watchpoint.Notifications.Tests.NotificationsHarness;

namespace Watchpoint.Notifications.Tests;

/// <summary>Messages about the licence never stand before one of an alarm, and say nothing else of the site (spec NOT §5.1, §7, §11).</summary>
[Trait("layer", "U")]
[Trait("spec", "NOT")]
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
public sealed class LicenceMessagesTests : IDisposable
{
    private const string Email = "email-default";

    private const string Ending = """{"licence":{"ending":true,"until":"2027-01-20T10:00:00Z","id":"LIC-1"}}""";

    private readonly NotificationsHarness _h = new();
    private readonly Guid _channel = Guid.CreateVersion7();

    public void Dispose() => _h.Dispose();

    private async Task ChannelAsync(QuotaSettings? quota = null) =>
        await _h.Config.SaveChannelAsync(_channel, new ChannelDocument(Email, ChannelKind.Email, Email: new EmailSettings("smtp.example.com", "wp@example.com"), Quota: quota), Ct);

    private async Task<Guid> SendAsync(NotificationKind kind, string to = "office@example.com", NotificationPriority priority = NotificationPriority.Normal)
    {
        var model = kind.IsLicence ? Ending : """{"message":{"subject":"S","text":"T"}}""";
        return (await _h.Router.SendAsync(Request(kind, [new RecipientRef.Address(ChannelKind.Email, to)], priority, model, [ChannelKind.Email]), Ct)).Value.RequestId;
    }

    private async Task<(MessageStatus Status, string? Error)[]> StatusAsync(NotificationKind kind) =>
        [.. (await _h.MessagesAsync()).Where(m => m.Kind == kind.Value).OrderBy(m => m.CreatedAt).Select(m => ((MessageStatus)m.Status, m.Error))];

    private static bool IsLicence(ChannelMessage message) => message.Subject != "S";

    [Fact]
    public async Task NOT_U_132_Messages_about_the_licence_go_last_and_one_at_a_time()
    {
        await ChannelAsync();
        await SendAsync(NotificationKind.LicenceWarning, "one@example.com", NotificationPriority.High);
        await SendAsync(NotificationKind.LicenceWarning, "two@example.com", NotificationPriority.High);
        await SendAsync(NotificationKind.LicenceDue, "three@example.com", NotificationPriority.High);
        await SendAsync(NotificationKind.Custom, priority: NotificationPriority.Low);

        // While the first of them is on the wire, something else arrives: it is the next.
        var arrived = false;
        _h.WhileSending = async message =>
        {
            if (IsLicence(message) && !arrived)
            {
                arrived = true;
                await SendAsync(NotificationKind.Custom, priority: NotificationPriority.Low);
            }
        };
        while (await _h.Worker.RunOnceAsync(Email, Ct) > 0)
        {
        }

        _h.Delivered.Select(d => IsLicence(d.Message)).ShouldBe([false, true, false, true, true]);
    }

    [Fact]
    public async Task NOT_U_133_Messages_about_the_licence_take_a_tenth_of_a_quota_and_leave_a_quarter_free()
    {
        await ChannelAsync(new QuotaSettings(PerHour: 20));
        for (var i = 0; i < 3; i++)
        {
            await SendAsync(NotificationKind.LicenceWarning);
            _h.Clock.Advance(TimeSpan.FromMilliseconds(1));
        }

        await DrainAsync();
        (await StatusAsync(NotificationKind.LicenceWarning)).ShouldBe([(MessageStatus.Sent, null), (MessageStatus.Sent, null), (MessageStatus.Queued, QuotaGate.Room)]);
        (await _h.Gate.QuotaUseAsync(_h.Clock.GetUtcNow().AddDays(-1), Ct)).Waiting.ShouldBe(0, "the quota is not used up");
        _h.Events.Kinds.ShouldBeEmpty();

        // In the next hour fifteen others were there first: a quarter stays free, and the alarms have all of it.
        NextHour();
        for (var i = 0; i < 15; i++)
        {
            await SendAsync(NotificationKind.Custom);
        }

        await DrainAsync();
        (await StatusAsync(NotificationKind.LicenceWarning))[2].ShouldBe((MessageStatus.Queued, QuotaGate.Room));
        for (var i = 0; i < 5; i++)
        {
            await SendAsync(NotificationKind.Custom);
        }

        await DrainAsync();
        (await StatusAsync(NotificationKind.Custom)).ShouldAllBe(m => m.Status == MessageStatus.Sent);

        NextHour();
        await DrainAsync();
        (await StatusAsync(NotificationKind.LicenceWarning))[2].Status.ShouldBe(MessageStatus.Sent);
    }

    [Fact]
    public async Task NOT_U_134_A_message_about_the_licence_is_tried_every_hour_for_a_day()
    {
        await ChannelAsync();
        _h.Outcome = (_, _) => DeliveryResult.Permanent("550 no such mailbox");
        await SendAsync(NotificationKind.LicenceWarning);
        await SendAsync(NotificationKind.LicenceTest);
        await DrainAsync();
        (await StatusAsync(NotificationKind.LicenceTest)).Single().Status.ShouldBe(MessageStatus.Failed, "whoever asked for a test waits for the answer");
        (await StatusAsync(NotificationKind.LicenceWarning)).Single().ShouldBe((MessageStatus.Queued, "550 no such mailbox"));

        for (var hour = 1; hour < 24; hour++)
        {
            _h.Clock.Advance(TimeSpan.FromHours(1));
            await DrainAsync();
        }

        (await StatusAsync(NotificationKind.LicenceWarning)).Single().Status.ShouldBe(MessageStatus.Queued);
        _h.Clock.Advance(TimeSpan.FromHours(1));
        await DrainAsync();
        var row = (await _h.MessagesAsync()).Single(m => m.Kind == NotificationKind.LicenceWarning.Value);
        ((MessageStatus)row.Status, row.Attempts).ShouldBe((MessageStatus.Failed, 25));
    }

    [Fact]
    public async Task NOT_U_135_A_warning_that_waited_is_dropped_when_its_reason_is_gone()
    {
        await ChannelAsync();
        var still = new StillDue();
        var worker = new DeliveryWorker(_h.Outbox, _h.Channels, new RetryPolicy([.. _h.Options.Value.RetryDelays], 2), _h.Fallback, _h.Gate, _h.Summaries, _h.Timeline,
            new FinalFailures(_h.Outbox, _h.Timeline, _h.Unreached), _h.Metrics, _h.Options, _h.Clock, NullLogger<DeliveryWorker>.Instance, _h.Modems, still);
        var old = await SendAsync(NotificationKind.LicenceWarning);
        _h.Clock.Advance(TimeSpan.FromMinutes(16));
        await SendAsync(NotificationKind.LicenceWarning);

        while (await worker.RunOnceAsync(Email, Ct) > 0)
        {
        }

        still.Asked.ShouldBe([old], "a new one is not asked about");
        (await StatusAsync(NotificationKind.LicenceWarning)).ShouldBe([(MessageStatus.Suppressed, NotificationErrors.NoLongerDue), (MessageStatus.Sent, null)]);
    }

    [Fact]
    public async Task NOT_U_136_Warnings_and_tests_say_nothing_of_the_site_but_its_name_and_licence()
    {
        static string Licence(string flag, string? problem = null) =>
            "{\"licence\":{\"" + flag + "\":true,\"id\":\"LIC-1\",\"until\":\"2027-01-20T10:00:00Z\"" + (problem is null ? "" : ",\"problem\":{\"" + problem + "\":true}") + "}}";
        string[] models = [Licence("ending"), Licence("trialEnding"), Licence("grace"), Licence("grace", "termExpired"), Licence("grace", "onlineValidationOverdue"), Licence("restricted"), Licence("restricted", "termExpired")];
        await _h.AddChannelsAsync();
        await _h.Config.SaveChannelAsync(Guid.CreateVersion7(), new ChannelDocument("sms", ChannelKind.Sms, Sms: new SmsSettings("http", "+15550199")), Ct);
        foreach (var culture in new[] { "en", "fr", "ar" })
        {
            var user = _h.Users.Add("P" + culture, culture + "@example.com", "+15550100", culture);
            await _h.VerifyAsync(user, ChannelKind.Email, culture + "@example.com");
            await _h.VerifyAsync(user, ChannelKind.Sms, "+15550100");
            foreach (var channel in new[] { ChannelKind.Email, ChannelKind.Sms, ChannelKind.Webhook })
            {
                RecipientRef to = channel == ChannelKind.Webhook ? new RecipientRef.Address(channel, "ops-hook") : new RecipientRef.User(user);
                foreach (var model in models)
                {
                    (await _h.Router.SendAsync(Request(NotificationKind.LicenceWarning, [to], model: model, channels: [channel]), Ct)).Value.Messages.ShouldBe(1);
                }

                (await _h.Router.SendAsync(Request(NotificationKind.LicenceTest, [to], channels: [channel]), Ct)).Value.Messages.ShouldBe(1);
            }
        }

        var messages = await _h.MessagesAsync();
        messages.Count.ShouldBe(3 * 3 * 8);
        foreach (var message in messages)
        {
            var text = message.Subject + message.Body;
            text.ShouldContain("Main site");
            text.ShouldNotContain("{{");
            text.ShouldNotContain("wp.example.com", Case.Insensitive, "no link to the site");
            if (message.Kind == NotificationKind.LicenceWarning.Value && !text.Contains("trial", StringComparison.OrdinalIgnoreCase) && message.Channel != (short)ChannelKind.Webhook
                && (message.Channel == (short)ChannelKind.Email))
            {
                text.ShouldContain("LIC-1");
            }
        }

        messages.Where(m => m.Channel == (short)ChannelKind.Email).GroupBy(m => m.Address).ShouldAllBe(g => g.Select(m => m.Body).Distinct().Count() == 8);
    }

    [Fact]
    public async Task NOT_U_137_Who_can_be_reached_is_told_by_the_rules_of_the_sending()
    {
        await _h.AddChannelsAsync();
        var ada = await _h.VerifiedUserAsync("Ada");
        var bob = _h.Users.Add("Bob", "bob@example.com", "+15550101");
        var off = _h.Users.Add("Off", "off@example.com", enabled: false);
        var (group, empty) = (_h.Groups.Add(ada, bob), _h.Groups.Add());
        var keeper = ContactId.New();
        (await _h.Config.SaveContactAsync(keeper, new ContactDocument("Keeper", "keeper@example.com", null, null, null, null, null), null, Ct)).IsSuccess.ShouldBeTrue();
        var reach = Reach();

        var people = await reach.PeopleAsync([new RecipientRef.Group(group), new RecipientRef.User(ada), new RecipientRef.User(off), new RecipientRef.User(UserId.New()),
            new RecipientRef.Group(empty), new RecipientRef.Contact(keeper)], Ct);

        people.Select(p => (p.Name, p.Problem, p.Email, p.Sms)).ShouldBe(
        [
            ("Ada", null, AddressState.Usable, AddressState.Missing), ("Bob", null, AddressState.NotVerified, AddressState.NotVerified),
            ("Off", "disabled", AddressState.Missing, AddressState.Missing), ("", "unknown", AddressState.Missing, AddressState.Missing),
            ("Group", "empty", AddressState.Missing, AddressState.Missing), ("Keeper", null, AddressState.Usable, AddressState.Missing),
        ]);
        (await reach.NamesAsync([new RecipientRef.Group(group), new RecipientRef.Contact(keeper), new RecipientRef.User(off), new RecipientRef.User(UserId.New())], Ct)).ShouldBe(["Group", "Keeper", "Off", ""]);
        (await reach.ChannelsAsync(Ct)).ShouldBe([new ReadyChannel(ChannelKind.Email, Email), new ReadyChannel(ChannelKind.Webhook, "ops-hook")]);
        var request = await SendAsync(NotificationKind.LicenceTest);
        (await reach.MessagesAsync([request, Guid.NewGuid()], Ct)).ShouldHaveSingleItem().Status.ShouldBe(MessageStatus.Queued);
    }

    [Fact]
    public async Task NOT_U_138_A_quota_that_never_has_room_for_one_about_the_licence_is_told_of_the_channel()
    {
        // First the quotas with which one message goes when nothing else is sent: one that waits would take the place of the next.
        foreach (var (quota, room) in new[]
        {
            (new QuotaSettings(PerDay: 21), true), (new QuotaSettings(PerHour: 2), true), (new QuotaSettings(PerDay: 20), false), (new QuotaSettings(PerHour: 1), false),
            (new QuotaSettings(PerRecipientPerHour: 1), false),
        })
        {
            await ChannelAsync(quota);
            (await Reach().ChannelsAsync(Ct))[0].LicenceRoom.ShouldBe(room, quota.ToString());
            _h.Clock.Advance(TimeSpan.FromDays(2));
            await SendAsync(NotificationKind.LicenceTest);
            await DrainAsync();
            (await StatusAsync(NotificationKind.LicenceTest))[^1].Status.ShouldBe(room ? MessageStatus.Sent : MessageStatus.Queued, quota.ToString());
        }
    }

    [Fact]
    public async Task NOT_U_140_Messages_of_scripts_go_last_and_have_a_small_share_of_their_own()
    {
        await ChannelAsync(new QuotaSettings(PerHour: 20));
        await SendAsync(NotificationKind.LicenceWarning);
        for (var i = 0; i < 3; i++)
        {
            // However urgent a script says it is.
            await SendAsync(NotificationKind.ScriptMessage, priority: NotificationPriority.Critical);
            _h.Clock.Advance(TimeSpan.FromMilliseconds(1));
        }

        await SendAsync(NotificationKind.AlarmRaised, priority: NotificationPriority.Low);
        await _h.Worker.RunOnceAsync(Email, Ct);
        (await StatusAsync(NotificationKind.AlarmRaised)).Single().Status.ShouldBe(MessageStatus.Sent);
        (await StatusAsync(NotificationKind.ScriptMessage)).ShouldAllBe(m => m.Status == MessageStatus.Queued);

        await DrainAsync();
        (await StatusAsync(NotificationKind.ScriptMessage)).ShouldBe([(MessageStatus.Sent, null), (MessageStatus.Sent, null), (MessageStatus.Queued, QuotaGate.ScriptRoom)]);
        (await StatusAsync(NotificationKind.LicenceWarning)).Single().Status.ShouldBe(MessageStatus.Sent, "scripts do not take the share of the licence");
        NextHour();
        await DrainAsync();
        (await StatusAsync(NotificationKind.ScriptMessage))[2].Status.ShouldBe(MessageStatus.Sent);
    }

    [Fact]
    public async Task NOT_U_141_Recipients_are_found_by_their_id_and_by_their_name()
    {
        var ada = await _h.VerifiedUserAsync("Ada");
        var group = _h.Groups.Add(ada);
        var (keeper, twin) = (ContactId.New(), ContactId.New());
        foreach (var id in new[] { keeper, twin })
        {
            (await _h.Config.SaveContactAsync(id, new ContactDocument("Keeper", $"{id.Value:N}@example.com", null, null, null, null, null), null, Ct)).IsSuccess.ShouldBeTrue();
        }

        var reach = Reach();
        foreach (var name in new[] { _h.Users.Get(ada).Value.Login, ada.Value.ToString("D") })
        {
            (await reach.FindAsync(RecipientType.User, name, Ct)).ShouldBe([new RecipientRef.User(ada)]);
        }

        foreach (var name in new[] { "Group", group.Value.ToString("D") })
        {
            (await reach.FindAsync(RecipientType.Group, name, Ct)).ShouldBe([new RecipientRef.Group(group)]);
        }

        (await reach.FindAsync(RecipientType.Contact, keeper.Value.ToString("D"), Ct)).ShouldBe([new RecipientRef.Contact(keeper)]);
        (await reach.FindAsync(RecipientType.Contact, "Keeper", Ct)).ShouldBe([new RecipientRef.Contact(keeper), new RecipientRef.Contact(twin)], ignoreOrder: true);
        (await reach.FindAsync(RecipientType.Contact, "keeper", Ct)).ShouldBeEmpty();
        (await reach.FindAsync(RecipientType.Roster, "Night", Ct)).ShouldBeEmpty();
        (await reach.FindAsync(RecipientType.Group, ada.Value.ToString("D"), Ct)).ShouldBeEmpty();
        (await reach.FindAsync(RecipientType.User, "nobody", Ct)).ShouldBeEmpty();
    }

    private NotificationReach Reach() => new(_h.Resolver, _h.Config, _h.Verified, _h.Outbox, _h.Clock, _h.Groups);

    private async Task DrainAsync()
    {
        while (await _h.Worker.RunOnceAsync(Email, Ct) > 0)
        {
        }
    }

    private void NextHour() => _h.Clock.Advance(QuotaGate.NextHour(_h.Clock.GetUtcNow()) - _h.Clock.GetUtcNow());

    private sealed class StillDue : INotificationStillDue
    {
        public List<Guid> Asked { get; } = [];

        public ValueTask<bool> IsAsync(Guid request, CancellationToken ct)
        {
            Asked.Add(request);
            return ValueTask.FromResult(false);
        }
    }
}
