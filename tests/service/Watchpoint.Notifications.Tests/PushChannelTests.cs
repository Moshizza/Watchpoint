using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Channels;
using Watchpoint.Notifications.Contracts.Push;
using Watchpoint.Notifications.Contracts.Templates;
using Watchpoint.Notifications.Internal;
using Watchpoint.Notifications.Internal.Channels.Push;
using Watchpoint.Notifications.Internal.Storage;
using Xunit;
using static Watchpoint.Notifications.Tests.NotificationsHarness;

namespace Watchpoint.Notifications.Tests;

/// <summary>The channel of mobile push (spec PSH §4).</summary>
public sealed class PushChannelTests : IDisposable
{
    private const string Push = PushSite.Instance;

    private readonly NotificationsHarness _h = new(o => o.Push.RelayUrl = "https://push.example.com/");
    private readonly Dictionary<string, PushPhoneKey> _keys = [];

    [Fact]
    public async Task PSH_U_021_The_relay_cannot_read_a_message_and_no_phone_gets_personal_data()
    {
        await RegisterSiteAsync();
        var user = await UserAsync("Nadia", "apple-1");
        await SendAsync(user, NotificationPriority.Critical);
        var wire = _h.Relay.Sent.ShouldHaveSingleItem().Message;
        wire.AsObject().Select(f => f.Key).ShouldBe(["id", "relayToken", "kind", "priority", "ttlSeconds", "collapseKey", "encrypted"], ignoreOrder: true);
        var encrypted = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(wire["encrypted"]!.GetValue<string>()));
        var open = wire.DeepClone().AsObject();
        open.Remove("encrypted");
        foreach (var said in new[] { "Door forced", "Door 1", "Main site", "Nadia", user.Value.ToString() })
        {
            (encrypted + open.ToJsonString()).ShouldNotContain(said);
        }

        (wire["kind"]!.GetValue<string>(), wire["priority"]!.GetValue<string>(), wire["ttlSeconds"]!.GetValue<int>()).ShouldBe(("alarm", "critical", 4 * 3600));
        var read = Read("apple-1", wire);
        (read["title"]!.GetValue<string>(), read["site"]!.GetValue<string>(), read["kind"]!.GetValue<string>(), read["screen"]!.GetValue<string>())
            .ShouldBe(("[Critical] Door forced", "Main site", "alarm.raised", "general"));
        read["body"]!.GetValue<string>().ShouldContain("Door 1");

        var channel = (await _h.Config.GetAsync(Ct)).Channels[Push];
        await _h.Config.SaveChannelAsync(channel.Id, channel.Document with { Push = new PushSettings(Detailed: true) }, Ct);
        await SendAsync(user, NotificationPriority.Critical);
        Read("apple-1", _h.Relay.Sent[^1].Message)["screen"]!.GetValue<string>().ShouldBe("detailed");

        // Every field of every kind that names a person, also with a template of the site's own.
        foreach (var kind in _h.Schemas.Kinds.Select(k => new NotificationKind(k)))
        {
            var paths = _h.Schemas.For(kind)!;
            var model = new JsonObject();
            var number = 0;
            foreach (var path in paths.Root)
            {
                Put(model, path.Split('.'), paths.Personal.Contains(path) ? $"PERSON-{number++}" : "field");
            }

            var body = string.Concat(paths.Personal.Where(paths.Root.Contains).Select(p => "{{" + p + "}} "));
            if (body.Length > 0)
            {
                await _h.Config.SaveTemplateAsync(Guid.CreateVersion7(), new NotificationTemplate("default." + kind.Value, kind, ChannelKind.Push, "en", body, body, TemplateFormat.Text, 1), Ct);
            }

            var snapshot = await _h.Config.GetAsync(Ct);
            var recipient = _h.Resolver.ForUser(user, kind, snapshot, await _h.Verified.GetAsync([user.Value], false, Ct), _h.Clock.GetUtcNow(), out _)!;
            var rendered = _h.Messages.Render(Request(kind, [], model: model.ToJsonString()), recipient, ChannelKind.Push, snapshot.Channels[Push], snapshot);
            (rendered!.Subject + rendered.Body).ShouldNotContain("PERSON-", customMessage: kind.Value);
        }
    }

    [Theory]
    [InlineData("sent", "sent", null, 0)]
    [InlineData("throttled", "failed", NotificationErrors.PushThrottled, 0)]
    [InlineData("tooLong", "failed", NotificationErrors.PushNotHandedOver, 0)]
    [InlineData("invalidToken", "failed", NotificationErrors.PushPhoneGone, 0)]
    [InlineData("error", "failed", NotificationErrors.PushNotHandedOver, 1)]
    [InlineData("something new", "failed", NotificationErrors.PushNotHandedOver, 1)]
    public async Task PSH_U_023_What_the_relay_says_is_in_the_message_and_in_the_timeline_of_the_alarm(string result, string status, string? error, int repeats)
    {
        await RegisterSiteAsync();
        var user = await UserAsync("Nadia", "apple-1");
        _h.Relay.Becomes = _ => result;
        await SendAsync(user, NotificationPriority.High);
        var message = (await _h.MessagesAsync()).ShouldHaveSingleItem();
        (((MessageStatus)message.Status).ToString().ToLowerInvariant(), message.Error).ShouldBe((status, error));
        Timeline()[0].ShouldBe(("Nadia", "push", status, error));
        await using var db = await _h.Factory.CreateDbContextAsync(Ct);
        db.PushRepeats.Count().ShouldBe(repeats);
        (await _h.Phones.ListAsync(user, Ct)).Count.ShouldBe(result == "invalidToken" ? 0 : 1);
        ((await _h.Site.GetAsync(Ct))!.ThrottledAt is not null).ShouldBe(result == "throttled");
    }

    [Fact]
    public async Task PSH_U_025_Nothing_waits_for_a_relay_that_is_away_and_the_phone_gets_it_later()
    {
        await _h.AddChannelsAsync();
        await RegisterSiteAsync();
        var (nadia, karim) = (await UserAsync("Nadia", "apple-1"), await UserAsync("Karim", "apple-2"));
        await _h.VerifyAsync(nadia, ChannelKind.Email, "nadia@example.com");
        _h.Users.SetEmail(nadia, "nadia@example.com");
        _h.Relay.Away = true;

        // Critical: the next channel of the same person begins at the first failure.
        await SendAsync(nadia, NotificationPriority.Critical);
        var messages = await _h.MessagesAsync();
        messages.Select(m => ((ChannelKind)m.Channel, (MessageStatus)m.Status)).ShouldBe([(ChannelKind.Push, MessageStatus.Failed), (ChannelKind.Email, MessageStatus.Queued)], ignoreOrder: true);
        (await _h.Site.GetAsync(Ct))!.Problem.ShouldBe(NotificationErrors.PushUnreachable);

        // Somebody without another channel: it is said at once that nobody was reached.
        await SendAsync(karim, NotificationPriority.High);
        Timeline().ShouldContain(t => t.Status == "nobodyReached");
        (await _h.RequestsAsync()).Count(r => r.Unreached != null).ShouldBe(1);

        // It answers again: both phones get it, with the same id as the first time, and the timeline says so.
        _h.Relay.Away = false;
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        await _h.Keeper.RunOnceAsync(Ct);
        await _h.Keeper.RunOnceAsync(Ct);
        _h.Relay.Sent.Select(s => s.Device).Order().ShouldBe(["apple-1", "apple-2"]);
        foreach (var (device, message) in _h.Relay.Sent)
        {
            message["ttlSeconds"]!.GetValue<int>().ShouldBe((4 * 3600) - 60, "what is left of its use");
            var row = messages.Concat(await _h.MessagesAsync()).First(m => m.Channel == (short)ChannelKind.Push && m.RecipientLabel == (device == "apple-1" ? "Nadia" : "Karim"));
            message["id"]!.GetValue<Guid>().ShouldBe(PushMessage.Id(row.Id, _keys[device].Id));
        }

        (await _h.MessagesAsync()).Where(m => m.Channel == (short)ChannelKind.Push).ShouldAllBe(m => m.Status == (short)MessageStatus.Sent && m.Error == null);
        (await _h.RequestsAsync()).ShouldAllBe(r => r.Unreached == null);
        Timeline().Count(t => t is { Channel: "push", Status: "sent" }).ShouldBe(2);
    }

    [Fact]
    public async Task PSH_U_047_The_next_call_of_a_roster_begins_when_push_fails()
    {
        await RegisterSiteAsync();
        var (first, second) = (await UserAsync("Nadia", "apple-1"), await UserAsync("Karim", "apple-2"));
        _h.Relay.Becomes = device => device == "apple-1" ? "error" : "sent";
        var alarm = FakeAlarmQuery.Alarm("Door forced", 20, _h.Clock.GetUtcNow(), DeviceId.New());
        _h.Alarms.Add(alarm);
        var roster = RosterId.New();
        await _h.Config.SaveRosterAsync(roster, new Internal.Rosters.RosterDocument("Guards", null,
            [new Internal.Rosters.RosterEntryDocument(1, null, null, null, null, [new(User: first.Value), new(User: second.Value)])], [new(User: second.Value)]), 0, null, Ct);
        await _h.Router.SendAsync(Request(NotificationKind.AlarmRaised, [new RecipientRef.Roster(roster, TimeSpan.FromMinutes(5))], NotificationPriority.High, AlarmModelJson(),
            [ChannelKind.Push], AlarmContext() with { AlarmId = alarm.Id }), Ct);
        await _h.Worker.RunOnceAsync(Push, Ct);
        await _h.Calls.RunOnceAsync(Ct);
        await _h.Worker.RunOnceAsync(Push, Ct);
        _h.Relay.Sent.Select(s => s.Device).ShouldBe(["apple-2"], "without a minute passing");
    }

    [Fact]
    public async Task PSH_U_048_A_repeat_ends_when_the_message_is_of_no_use_any_more()
    {
        await RegisterSiteAsync();
        var user = await UserAsync("Nadia", "apple-1");
        _h.Relay.Becomes = _ => "error";
        await SendAsync(user, NotificationPriority.High);
        var tries = new List<int>();
        for (var minute = 0; minute < 6 * 60; minute++)
        {
            _h.Clock.Advance(TimeSpan.FromMinutes(1));
            var before = _h.Relay.Count("/v1/push");
            await _h.Keeper.RunOnceAsync(Ct);
            if (_h.Relay.Count("/v1/push") > before)
            {
                tries.Add(minute + 1);
            }
        }

        tries[..4].ShouldBe([1, 3, 13, 43]);
        (tries.Count, tries[^1]).ShouldSatisfyAllConditions(t => t.Item1.ShouldBeLessThan(12), t => t.Item2.ShouldBeLessThan(4 * 60));
        await using var db = await _h.Factory.CreateDbContextAsync(Ct);
        db.PushRepeats.ShouldBeEmpty();
        Timeline().Count.ShouldBe(2, "failed, and that nobody was reached: a repeat that fails says nothing new");
    }

    [Fact]
    public async Task PSH_U_049_One_phone_is_enough_and_the_other_gets_it_later()
    {
        await RegisterSiteAsync();
        var user = await UserAsync("Nadia", "apple-1", "apple-2");
        _h.Relay.Becomes = device => device == "apple-1" ? "error" : "sent";
        await SendAsync(user, NotificationPriority.Critical);
        (await _h.MessagesAsync()).ShouldHaveSingleItem().Status.ShouldBe((short)MessageStatus.Sent);
        _h.Relay.Becomes = _ => "sent";
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        await _h.Keeper.RunOnceAsync(Ct);
        _h.Relay.Sent.Select(s => s.Device).ShouldBe(["apple-2", "apple-1"]);
        Timeline().Count.ShouldBe(1);

        // Nobody else gets what waits for a phone that changed hands meanwhile.
        _h.Relay.Becomes = device => device == "apple-1" ? "error" : "sent";
        await SendAsync(user, NotificationPriority.Critical);
        var other = _h.Users.Add("Karim");
        await _h.Phones.RegisterAsync(other, Phone("apple-1"), Ct);
        _h.Relay.Becomes = _ => "sent";
        _h.Relay.Sent.Clear();
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        await _h.Keeper.RunOnceAsync(Ct);
        _h.Relay.Sent.ShouldBeEmpty();
    }

    [Fact]
    public async Task PSH_U_050_A_phone_that_the_relay_does_not_know_is_told_and_gets_the_message_at_once()
    {
        await RegisterSiteAsync();
        _h.Relay.Away = true;
        var user = await UserAsync("Nadia", "apple-1");
        _h.Relay.Away = false;
        _h.Clock.Advance(PushKeeper.LookEvery);
        await _h.Site.LookAsync(Ct);
        await _h.Phones.TellAsync(_keys["apple-1"].Id, Ct);
        _h.Relay.Phones.Clear(); // Put back from an older backup.
        await SendAsync(user, NotificationPriority.High);
        _h.Relay.Sent.Count.ShouldBe(1);

        // Still pending, in the middle of its pause.
        _h.Relay.Refusal = (HttpStatusCode.BadRequest, "relay.invalid");
        var second = await UserAsync("Karim", "apple-2");
        _h.Relay.Refusal = null;
        await SendAsync(second, NotificationPriority.High);
        _h.Relay.Sent.Count.ShouldBe(2);
    }

    [Theory]
    [InlineData("relay.licence.revoked", NotificationErrors.PushLicenceRevoked)]
    [InlineData("relay.site.disabled", NotificationErrors.PushSiteDisabled)]
    public async Task PSH_U_051_While_the_relay_refuses_the_site_it_is_not_even_asked(string refusal, string error)
    {
        await RegisterSiteAsync();
        var user = await UserAsync("Nadia", "apple-1");
        _h.Relay.Refusal = (HttpStatusCode.Forbidden, refusal);
        await SendAsync(user, NotificationPriority.High);
        await SendAsync(user, NotificationPriority.High);
        _h.Relay.Count("/v1/push").ShouldBe(1);
        (await _h.MessagesAsync()).ShouldAllBe(m => m.Status == (short)MessageStatus.Failed && m.Error == error);

        _h.Relay.Refusal = null;
        for (var minute = 0; minute < 11; minute++)
        {
            _h.Clock.Advance(TimeSpan.FromMinutes(1));
            await _h.Keeper.RunOnceAsync(Ct);
        }

        _h.Relay.Sent.Count.ShouldBe(2, "both are still of use");
    }

    [Fact]
    public async Task PSH_U_052_Many_messages_go_in_one_call()
    {
        await RegisterSiteAsync();
        var user = await UserAsync("Nadia", "apple-1", "apple-2");
        for (var i = 0; i < 4; i++)
        {
            await _h.Router.SendAsync(Request(NotificationKind.AlarmRaised, [new RecipientRef.User(user)], NotificationPriority.Critical, AlarmModelJson(), [ChannelKind.Push], AlarmContext()), Ct);
        }

        await _h.Worker.RunOnceAsync(Push, Ct);
        _h.Relay.Count("/v1/push").ShouldBe(1);
        _h.Relay.Sent.Count.ShouldBe(8);
        _h.Relay.Sent.Select(s => s.Message["id"]!.GetValue<Guid>()).Distinct().Count().ShouldBe(8);
    }

    [Fact]
    public async Task PSH_U_053_A_user_without_a_phone_is_not_told_by_push()
    {
        await _h.AddChannelsAsync();
        await RegisterSiteAsync();
        var user = await _h.VerifiedUserAsync("Nadia");
        await _h.Router.SendAsync(Request(NotificationKind.AlarmRaised, [new RecipientRef.User(user)], NotificationPriority.Critical, AlarmModelJson(), [ChannelKind.Email, ChannelKind.Push], AlarmContext()), Ct);
        (await _h.MessagesAsync()).ShouldHaveSingleItem().FallbackChannels.ShouldBeNull();

        // With one, push is the last way out for a critical message.
        await _h.Phones.RegisterAsync(user, Phone("apple-1"), Ct);
        await _h.Router.SendAsync(Request(NotificationKind.AlarmRaised, [new RecipientRef.User(user)], NotificationPriority.Critical, AlarmModelJson(), [ChannelKind.Email], AlarmContext()), Ct);
        _h.Outcome = (_, _) => DeliveryResult.Permanent("refused");
        await _h.Worker.RunOnceAsync("email-default", Ct);
        await _h.Worker.RunOnceAsync(Push, Ct);
        _h.Relay.Sent.Count.ShouldBe(1);
    }

    [Fact]
    public async Task PSH_U_054_A_test_goes_to_ones_own_phones_only_and_is_not_repeated()
    {
        await RegisterSiteAsync();
        var (me, other) = (await UserAsync("Nadia", "apple-1"), await UserAsync("Karim", "apple-2"));
        (await _h.Admin.TestAsync(Push, other.Value.ToString(), me, Ct)).Value.Success.ShouldBeTrue();
        var sent = _h.Relay.Sent.ShouldHaveSingleItem();
        (sent.Device, sent.Message["kind"]!.GetValue<string>()).ShouldBe(("apple-1", "test"));

        _h.Relay.Becomes = _ => "error";
        (await _h.Admin.TestAsync(Push, string.Empty, me, Ct)).Value.ShouldBe(new ChannelTestResult(false, NotificationErrors.PushNotHandedOver));
        await using var db = await _h.Factory.CreateDbContextAsync(Ct);
        db.PushRepeats.ShouldBeEmpty();
        (await _h.Admin.TestAsync(Push, string.Empty, _h.Users.Add("Without"), Ct)).Value.Detail.ShouldBe(NotificationErrors.RecipientNoAddress);
    }

    [Fact]
    public async Task PSH_U_055_The_registration_makes_the_channel_once_and_leaves_a_changed_one_alone()
    {
        await RegisterSiteAsync();
        var made = (await _h.Config.GetAsync(Ct)).Channels.Values.ShouldHaveSingleItem();
        (made.Document.Kind, made.Document.Enabled).ShouldBe((ChannelKind.Push, true));
        await _h.Config.SaveChannelAsync(made.Id, made.Document with { InstanceId = "phones", Enabled = false }, Ct);
        await RegisterSiteAsync();
        (await _h.Config.GetAsync(Ct)).Channels.Values.ShouldHaveSingleItem().Document.Enabled.ShouldBeFalse();
    }

    [Fact]
    public void PSH_U_056_A_newer_message_takes_the_place_of_the_same_alarm_only_and_of_nothing_more_urgent()
    {
        var key = new byte[PhoneSecret.KeyLength];
        var (one, two) = (AlarmId.New(), AlarmId.New());
        string? Key(NotificationKind kind, AlarmId? alarm, NotificationPriority priority = NotificationPriority.High) =>
            PushMessage.CollapseKey(new ChannelMessage(Guid.NewGuid(), "u", "u", null, "b", null, "en", priority, alarm, null, kind), key);

        var raised = Key(NotificationKind.AlarmRaised, one);
        raised.ShouldNotBeNull().Length.ShouldBeLessThanOrEqualTo(64);
        raised.ShouldNotContain(one.Value.ToString("N")[..8]);
        Key(NotificationKind.AlarmEscalated, one).ShouldBe(raised);
        Key(NotificationKind.AlarmReminder, one).ShouldBe(raised);
        Key(NotificationKind.AlarmRaised, two).ShouldNotBe(raised);
        Key(NotificationKind.AlarmEscalated, one, NotificationPriority.Normal).ShouldNotBe(raised, "less urgent");
        Key(NotificationKind.AlarmAcknowledged, one).ShouldNotBe(raised, "the person has not seen it yet");
        Key(NotificationKind.AlarmClosed, one).ShouldBe(Key(NotificationKind.AlarmAcknowledged, one));
        Key(NotificationKind.AlarmSummary, one).ShouldBeNull();
        Key(NotificationKind.ReportReady, null).ShouldBeNull();
        key[0] = 1;
        Key(NotificationKind.AlarmRaised, one).ShouldNotBe(raised, "two phones have nothing in common");
    }

    [Fact]
    public void PSH_U_057_The_format_of_the_encryption_is_the_one_of_the_spec()
    {
        // The example of PSH §4.4: the app is tested with the same one.
        var key = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        var nonce = Enumerable.Range(0, 12).Select(i => (byte)(0xa0 + i)).ToArray();
        var (phone, message) = (Guid.Parse("01234567-89ab-cdef-0123-456789abcdef"), Guid.Parse("fedcba98-7654-3210-fedc-ba9876543210"));
        var id = PushMessage.Id(message, phone);
        var text = """{"kind":"alarm.raised","title":"إنذار"}""";
        var encrypted = PushMessage.Seal(Encoding.UTF8.GetBytes(text), key, phone, id, nonce);

        var spec = File.ReadAllText(Path.Combine(AdapterAndAdminTests.Root(), "Architecture", "specs", "PSH-push-relay.md"));
        spec.ShouldContain(id.ToString(), customMessage: id.ToString());
        spec.ShouldContain(text);
        spec.ShouldContain(encrypted, customMessage: encrypted);
        Encoding.UTF8.GetString(PushMessage.Open(encrypted, key, phone, id)).ShouldBe(text);

        // Bound to the phone and to the message, and to every byte.
        Should.Throw<CryptographicException>(() => PushMessage.Open(encrypted, key, Guid.NewGuid(), id));
        Should.Throw<CryptographicException>(() => PushMessage.Open(encrypted, key, phone, Guid.NewGuid()));
        var bytes = Base64Url.DecodeFromChars(encrypted);
        for (var i = 0; i < bytes.Length; i++)
        {
            bytes[i] ^= 1;
            Should.Throw<CryptographicException>(() => PushMessage.Open(Base64Url.EncodeToString(bytes), key, phone, id));
            bytes[i] ^= 1;
        }

        PushMessage.Seal("x"u8, key, phone, id).ShouldNotBe(PushMessage.Seal("x"u8, key, phone, id), "a new nonce each time");
    }

    [Theory]
    [InlineData("a", 5000, 10)]
    [InlineData("ن", 5000, 10)]
    [InlineData("\"", 5000, 10)]
    [InlineData("👩‍🚒", 2000, 10)]
    [InlineData("م", 300, 4000)]
    public void PSH_U_058_A_long_text_is_shortened_until_it_fits_and_never_dropped(string letter, int inBody, int inTitle)
    {
        var (title, body) = (string.Concat(Enumerable.Repeat(letter, inTitle)), string.Concat(Enumerable.Repeat(letter, inBody)));
        var message = new ChannelMessage(Guid.NewGuid(), "u", "u", title, body, null, "ar", NotificationPriority.Critical, AlarmId.New(), null, NotificationKind.AlarmRaised, _h.Clock.GetUtcNow());
        var text = PushMessage.Text(message, "Main site", detailed: true, _h.Clock.GetUtcNow());
        PushMessage.Seal(text, new byte[32], Guid.NewGuid(), Guid.NewGuid()).Length.ShouldBeInRange(PushMessage.MaxEncrypted - 60, PushMessage.MaxEncrypted);
        var read = JsonNode.Parse(text)!;
        var (shortTitle, shortBody) = (read["title"]!.GetValue<string>(), read["body"]!.GetValue<string>());
        var cut = inTitle > 1000 ? shortTitle : shortBody;
        cut.ShouldEndWith("…");
        cut.TrimEnd('…').Replace(letter, string.Empty, StringComparison.Ordinal).ShouldBeEmpty("cut between two characters as a person sees them");
        if (inTitle < 1000)
        {
            shortTitle.ShouldBe(title);
        }
    }

    [Fact]
    public async Task PSH_U_060_Health_reads_how_push_stands()
    {
        var status = new PushStatus(_h.Site, _h.Phones);
        (await status.PushAsync(Ct)).ShouldBeNull("nobody uses it");
        var user = await UserAsync("Nadia", "apple-1");
        (await status.PushAsync(Ct))!.Problem.ShouldBe(NotificationErrors.PushNotRegistered);

        await RegisterSiteAsync();
        await _h.Phones.TellAsync(_keys["apple-1"].Id, Ct);
        (await status.PushAsync(Ct)).ShouldBe(new PushHealth(null, null, null, 0));
        _h.Relay.Becomes = _ => "throttled";
        await SendAsync(user, NotificationPriority.High);
        (await status.PushAsync(Ct)).ShouldBe(new PushHealth(null, null, _h.Clock.GetUtcNow(), 0));

        // A phone that the relay does not take counts after an hour.
        _h.Relay.Refusal = (HttpStatusCode.BadRequest, "relay.invalid");
        await UserAsync("Karim", "apple-2");
        (await status.PushAsync(Ct))!.Pending.ShouldBe(0);
        _h.Clock.Advance(TimeSpan.FromMinutes(61));
        (await status.PushAsync(Ct))!.Pending.ShouldBe(1);

        _h.Relay.Refusal = (HttpStatusCode.Forbidden, "relay.licence.revoked");
        await SendAsync(user, NotificationPriority.High);
        (await status.PushAsync(Ct))!.Problem.ShouldBe(NotificationErrors.PushLicenceRevoked);
    }

    [Theory]
    [InlineData(AlarmState.Closed, false)]
    [InlineData(AlarmState.Acknowledged, true)]
    [InlineData(null, true)]
    public async Task PSH_U_061_A_repeat_of_an_alarm_ends_when_the_alarm_is_closed(AlarmState? becomes, bool comes)
    {
        await RegisterSiteAsync();
        var user = await UserAsync("Nadia", "apple-1");
        _h.Relay.Becomes = _ => "error";
        var alarm = FakeAlarmQuery.Alarm("Door forced", 20, _h.Clock.GetUtcNow(), DeviceId.New());
        if (becomes is not null)
        {
            _h.Alarms.Add(alarm);
        }

        await SendAsync(user, NotificationPriority.High, alarm: alarm.Id);
        await SendAsync(user, NotificationPriority.High, NotificationKind.AlarmClosed, alarm.Id);
        if (becomes is { } state)
        {
            _h.Alarms.Add(alarm with { State = state });
        }

        _h.Relay.Becomes = _ => "sent";
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        await _h.Keeper.RunOnceAsync(Ct);
        _h.Relay.Sent.Select(s => s.Message["kind"]!.GetValue<string>()).ShouldBe(comes ? ["alarm", "alarmChanged"] : ["alarmChanged"], ignoreOrder: true);
        var raised = (await _h.MessagesAsync()).Single(m => m.Kind == NotificationKind.AlarmRaised.Value);
        raised.Status.ShouldBe((short)(comes ? MessageStatus.Sent : MessageStatus.Failed));
        await using var db = await _h.Factory.CreateDbContextAsync(Ct);
        db.PushRepeats.ShouldBeEmpty();
    }

    [Fact]
    public async Task PSH_U_062_A_critical_message_that_was_too_many_is_repeated()
    {
        await RegisterSiteAsync();
        var user = await UserAsync("Nadia", "apple-1");
        _h.Relay.Becomes = _ => "throttled";
        await SendAsync(user, NotificationPriority.Critical);
        await SendAsync(user, NotificationPriority.High);
        (await _h.MessagesAsync()).ShouldAllBe(m => m.Status == (short)MessageStatus.Failed && m.Error == NotificationErrors.PushThrottled);
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        await _h.Keeper.RunOnceAsync(Ct);
        _h.Relay.Count("/v1/push").ShouldBe(2, "not at once: it was too much");

        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        await _h.Keeper.RunOnceAsync(Ct);
        _h.Relay.Count("/v1/push").ShouldBe(3, "still too many");
        _h.Relay.Becomes = _ => "sent";
        _h.Clock.Advance(TimeSpan.FromMinutes(9));
        await _h.Keeper.RunOnceAsync(Ct);
        _h.Relay.Sent.ShouldBeEmpty();
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        await _h.Keeper.RunOnceAsync(Ct);
        _h.Relay.Sent.ShouldHaveSingleItem().Message["priority"]!.GetValue<string>().ShouldBe("critical");
    }

    [Theory]
    [InlineData(NotificationPriority.Normal, 8, 0, true)]
    [InlineData(NotificationPriority.Normal, 30, 0, false)]
    [InlineData(NotificationPriority.Critical, 8, 1, true)]
    public async Task PSH_U_063_A_repeat_waits_for_the_end_of_quiet_hours(NotificationPriority priority, int hours, int inQuiet, bool comes)
    {
        await RegisterSiteAsync();
        var user = await UserAsync("Nadia", "apple-1");
        await _h.Config.SaveUserSettingsAsync(user, new UserNotificationSettings(QuietCalendar: "night"), Ct);
        _h.Relay.Becomes = _ => "error";
        await SendAsync(user, priority, NotificationKind.ReportReady);
        (await _h.MessagesAsync()).ShouldHaveSingleItem().Status.ShouldBe((short)MessageStatus.Failed, "the first try was at a fitting time");

        // The night begins before the repeat.
        var begins = _h.Clock.GetUtcNow().AddSeconds(10);
        _h.Calendar.Periods["night"] = (begins, begins.AddHours(hours));
        _h.Relay.Becomes = _ => "sent";
        for (var minute = 0; minute < 60; minute++)
        {
            _h.Clock.Advance(TimeSpan.FromMinutes(1));
            await _h.Keeper.RunOnceAsync(Ct);
        }

        _h.Relay.Sent.Count.ShouldBe(inQuiet);
        _h.Clock.Advance(TimeSpan.FromHours(hours - 1) + TimeSpan.FromMinutes(1));
        await _h.Keeper.RunOnceAsync(Ct);
        _h.Relay.Sent.Count.ShouldBe(comes ? 1 : 0);
        await using var db = await _h.Factory.CreateDbContextAsync(Ct);
        db.PushRepeats.ShouldBeEmpty();
    }

    [Fact]
    public async Task PSH_U_064_A_phone_whose_key_is_gone_is_removed_here_and_at_the_relay()
    {
        await RegisterSiteAsync();
        var user = await UserAsync("Nadia", "apple-1");

        // A vault that cannot read it says nothing about the key.
        _h.Vault.Refuses = "secrets.integrity.failed";
        await SendAsync(user, NotificationPriority.High);
        (await _h.MessagesAsync()).ShouldHaveSingleItem().Error.ShouldBe(NotificationErrors.PushNoKey);
        (await _h.Phones.ListAsync(user, Ct)).Count.ShouldBe(1);

        _h.Vault.Refuses = null;
        _h.Vault.Secrets.Clear();
        await SendAsync(user, NotificationPriority.High);
        (await _h.MessagesAsync()).Select(m => m.Error).ShouldBe([NotificationErrors.PushNoKey, NotificationErrors.PushPhoneGone], ignoreOrder: true);
        (await _h.Phones.ListAsync(user, Ct)).ShouldBeEmpty();
        await _h.Keeper.RunOnceAsync(Ct);
        _h.Relay.Phones.ShouldBeEmpty();
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        await _h.Keeper.RunOnceAsync(Ct);
        await using var db = await _h.Factory.CreateDbContextAsync(Ct);
        db.PushRepeats.ShouldBeEmpty();

        // The same for one that the relay does not know yet.
        _h.Relay.Refusal = (HttpStatusCode.BadRequest, "relay.invalid");
        await UserAsync("Karim", "apple-2");
        _h.Relay.Refusal = null;
        _h.Vault.Secrets.Clear();
        _h.Clock.Advance(TimeSpan.FromHours(1));
        await _h.Phones.TellPendingAsync(Ct);
        (await _h.Phones.CountAsync(Ct)).All.ShouldBe(0);
    }

    [Fact]
    public async Task PSH_U_065_The_audit_has_the_registration_also_when_the_channel_could_not_be_saved()
    {
        _h.Interceptor.FailWhen = db => db.ChangeTracker.Entries<ChannelRecord>().Any();
        await Should.ThrowAsync<DbUpdateException>(async () => await _h.Site.RegisterAsync("WPPUSH1.code", UserId.New(), Ct));
        _h.Interceptor.FailWhen = null;
        (await _h.Site.GetAsync(Ct)).ShouldNotBeNull();
        _h.Audit.Records.ShouldContain(r => r.Action.Value == "notifications.push.registered");

        // The next registration makes the channel.
        await RegisterSiteAsync();
        (await _h.Config.GetAsync(Ct)).Channels.Count.ShouldBe(1);
    }

    public void Dispose() => _h.Dispose();

    private static PushPhoneRegistration Phone(string token) => new(PushPlatform.Apns, token, "com.example.watchpoint", "en");

    private static void Put(JsonObject into, string[] path, string value)
    {
        foreach (var part in path[..^1])
        {
            if (into[part] is not JsonObject inner)
            {
                into[part] = inner = [];
            }

            into = inner;
        }

        if (into[path[^1]] is not JsonObject)
        {
            into[path[^1]] = value;
        }
    }

    private async Task RegisterSiteAsync() => (await _h.Site.RegisterAsync("WPPUSH1.code", UserId.New(), Ct)).IsSuccess.ShouldBeTrue();

    private async Task<UserId> UserAsync(string name, params string[] devices)
    {
        var user = _h.Users.Add(name);
        foreach (var device in devices)
        {
            _keys[device] = (await _h.Phones.RegisterAsync(user, Phone(device), Ct)).Value;
        }

        return user;
    }

    private static NotificationContext AlarmContext() => new(Guid.NewGuid(), new NotificationIssuer("Tests"), AlarmId: AlarmId.New(), DeviceId: DeviceId.New());

    private async Task SendAsync(UserId user, NotificationPriority priority, NotificationKind? kind = null, AlarmId? alarm = null)
    {
        await _h.Router.SendAsync(Request(kind ?? NotificationKind.AlarmRaised, [new RecipientRef.User(user)], priority, AlarmModelJson(), [ChannelKind.Push],
            AlarmContext() with { AlarmId = alarm ?? AlarmId.New() }), Ct);
        await _h.Worker.RunOnceAsync(Push, Ct);
    }

    private JsonNode Read(string device, JsonNode message)
    {
        var phone = _keys[device];
        return JsonNode.Parse(PushMessage.Open(message["encrypted"]!.GetValue<string>(), Base64Url.DecodeFromChars(phone.Key), phone.Id, message["id"]!.GetValue<Guid>()))!;
    }

    private List<(string Who, string Channel, string Status, string? Error)> Timeline() =>
        [.. _h.Log.Records.Select(r => _h.LogRegistry.DeserializeBody<AlarmNotificationStatusBody>(r.Envelope.Kind, r.Envelope.Body)).Select(b => (b.RecipientLabel, b.Channel, b.Status, b.Error))];
}
