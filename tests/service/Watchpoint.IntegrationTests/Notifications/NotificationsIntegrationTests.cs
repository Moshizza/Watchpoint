using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shouldly;
using Watchpoint.Kernel.Ids;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Internal;
using Watchpoint.Notifications.Internal.Channels;
using Watchpoint.Notifications.Internal.Channels.Sms.Modem;
using Watchpoint.Notifications.Internal.Channels.Webhook;
using Watchpoint.Notifications.Internal.Outbox;
using Watchpoint.Notifications.Internal.Rosters;
using Watchpoint.Notifications.Internal.Storage;
using Watchpoint.Testing.Containers;
using Watchpoint.Testing.Sms;
using Watchpoint.Testing.Time;
using Xunit;

namespace Watchpoint.IntegrationTests.Notifications;

/// <summary>Notifications with PostgreSQL, a Mailpit SMTP server and a webhook receiver (spec NOT §15, NOT-I-001…003, 005, 006).</summary>
[Trait("layer", "I")]
[Trait("spec", "NOT")]
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
public sealed class NotificationsIntegrationTests(PostgresContainerFixture postgres) : IAsyncDisposable
{
    private static readonly byte[] Secret = Encoding.UTF8.GetBytes("integration-hook-secret");
    private readonly List<IAsyncDisposable> _owned = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        foreach (var owned in Enumerable.Reverse(_owned))
        {
            await owned.DisposeAsync();
        }
    }

    private async Task<T> Own<T>(T value)
        where T : IAsyncDisposable
    {
        _owned.Add(value);
        await Task.CompletedTask;
        return value;
    }

    private async Task<PostgresDatabase> DatabaseAsync(string name) =>
        await Own(await postgres.CreateDatabaseAsync(nameof(NotificationsIntegrationTests) + "." + name, Ct));

    private static JsonElement Model(string title) =>
        JsonDocument.Parse("{\"alarm\":{\"id\":\"x\",\"title\":" + JsonSerializer.Serialize(title) + ",\"priority\":40,\"priorityBand\":\"critical\","
            + "\"raisedAt\":\"2026-12-17T08:30:00Z\",\"procedure\":[{\"title\":\"Call the guard\"}]},\"source\":{\"name\":\"Lobby door\",\"locationPath\":\"HQ / Lobby\"}}").RootElement.Clone();

    private static NotificationRequest Alarm(IReadOnlyList<RecipientRef> recipients, AlarmId alarm, IReadOnlyList<FileId>? files = null, NotificationPriority priority = NotificationPriority.Critical) =>
        new(NotificationKind.AlarmRaised, recipients, null, null, Model("Door forced"), priority,
            new NotificationContext(Guid.NewGuid(), new NotificationIssuer("Alarms"), alarm, AlarmPriority: 40), files);

    private static NotificationRequest Hook(string instance) =>
        new(NotificationKind.Custom, [new RecipientRef.Address(ChannelKind.Webhook, instance)], null, null,
            JsonDocument.Parse("""{"message":{"subject":"S","text":"T"}}""").RootElement.Clone(), NotificationPriority.Normal,
            new NotificationContext(Guid.NewGuid(), new NotificationIssuer("Tests")));

    private static async Task<List<MessageRecord>> RowsAsync(NotificationsNode node)
    {
        await using var db = await node.Provider.GetRequiredService<IDbContextFactory<NotificationsDbContext>>().CreateDbContextAsync(Ct);
        return await db.Messages.AsNoTracking().ToListAsync(Ct);
    }

    [Fact]
    public async Task NOT_I_001_Smtp_to_mailpit_alarm_email_content_attachments_and_rtl()
    {
        var mailpit = await Own(await MailpitContainer.StartAsync(null, Ct));
        var file = FileId.New();
        var files = new Files { [file] = new AttachmentContent("snapshot.jpg", "image/jpeg", new byte[2048]) };
        var node = await Own(await NotificationsNode.StartAsync(await DatabaseAsync(nameof(NOT_I_001_Smtp_to_mailpit_alarm_email_content_attachments_and_rtl)),
            new TestClock(DateTimeOffset.UtcNow), Ct, configure: s => s.AddSingleton<IAttachmentSource>(files)));
        await node.AddEmailChannelAsync(mailpit, Ct);
        var english = await node.AddContactAsync("Ada Guard", "ada@site.test", "en", Ct);
        var arabic = await node.AddContactAsync("Badr Guard", "badr@site.test", "ar", Ct);
        var alarm = AlarmId.New();

        (await node.Notifications.SendAsync(Alarm([new RecipientRef.Contact(english), new RecipientRef.Contact(arabic)], alarm, [file]), Ct)).Value.Messages.ShouldBe(2);
        (await node.Worker.RunOnceAsync("email-default", Ct)).ShouldBe(2);
        (await RowsAsync(node)).ShouldAllBe(m => m.Status == (short)MessageStatus.Sent);

        var received = await mailpit.MessagesAsync(Ct);
        received.Count.ShouldBe(2);
        var en = received.Single(m => m!["To"]![0]!["Address"]!.GetValue<string>() == "ada@site.test")!;
        var ar = received.Single(m => m!["To"]![0]!["Address"]!.GetValue<string>() == "badr@site.test")!;
        en["Subject"]!.GetValue<string>().ShouldBe("[Critical] Door forced");
        ar["Subject"]!.GetValue<string>().ShouldBe("[حرجة] Door forced");

        var enMessage = await mailpit.MessageAsync(en["ID"]!.GetValue<string>(), Ct);
        enMessage["HTML"]!.GetValue<string>().ShouldContain("dir=\"ltr\"");
        enMessage["HTML"]!.GetValue<string>().ShouldContain("Call the guard");
        enMessage["Text"]!.GetValue<string>().ShouldContain("Source: Lobby door — HQ / Lobby");
        enMessage["Attachments"]!.AsArray().Single()!["FileName"]!.GetValue<string>().ShouldBe("snapshot.jpg");
        enMessage["Inline"]!.AsArray().ShouldContain(i => i!["ContentID"]!.GetValue<string>() == "logo");
        var arMessage = await mailpit.MessageAsync(ar["ID"]!.GetValue<string>(), Ct);
        arMessage["HTML"]!.GetValue<string>().ShouldContain("dir=\"rtl\"");

        var headers = await mailpit.HeadersAsync(en["ID"]!.GetValue<string>(), Ct);
        string Header(string name) => headers.Single(h => string.Equals(h.Key, name, StringComparison.OrdinalIgnoreCase)).Value![0]!.GetValue<string>();
        Header("Auto-Submitted").ShouldBe("auto-generated");
        Header("X-Watchpoint-Alarm").ShouldBe(alarm.Value.ToString());
        Header("Message-Id").ShouldEndWith("@watchpoint.test>");
    }

    [Fact]
    public async Task NOT_I_002_Webhook_to_a_test_receiver_signature_verified_and_retries_on_503()
    {
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var receiver = await Own(await WebhookReceiver.StartAsync(Secret, clock, Ct));
        var node = await Own(await NotificationsNode.StartAsync(await DatabaseAsync(nameof(NOT_I_002_Webhook_to_a_test_receiver_signature_verified_and_retries_on_503)), clock, Ct));
        await node.AddWebhookAsync("ops-hook", receiver.Url, node.Vault.Add(Encoding.UTF8.GetString(Secret)), Ct);

        receiver.Failures.Enqueue(503);
        (await node.Notifications.SendAsync(Hook("ops-hook"), Ct)).Value.Messages.ShouldBe(1);
        await node.Worker.RunOnceAsync("ops-hook", Ct);
        var row = (await RowsAsync(node)).Single();
        (row.Status, row.Attempts, row.Error).ShouldBe(((short)MessageStatus.Queued, 1, "http 503"));
        (await node.Worker.RunOnceAsync("ops-hook", Ct)).ShouldBe(0); // retry not due yet

        clock.Advance(TimeSpan.FromSeconds(11));
        (await node.Worker.RunOnceAsync("ops-hook", Ct)).ShouldBe(1);
        (await RowsAsync(node)).Single().Status.ShouldBe((short)MessageStatus.Sent);
        receiver.Calls.ShouldBe(2);
        receiver.BadSignatures.ShouldBe(0);
        receiver.Accepted.ShouldBe(new Dictionary<string, int> { [row.Id.ToString()] = 1 });

        // Another 4xx is permanent: no retry.
        receiver.Failures.Enqueue(400);
        await node.Notifications.SendAsync(Hook("ops-hook"), Ct);
        await node.Worker.RunOnceAsync("ops-hook", Ct);
        (await RowsAsync(node)).ShouldContain(m => m.Status == (short)MessageStatus.Failed && m.Error == "http 400");
    }

    [Fact]
    public async Task NOT_I_003_Node_restart_with_queued_messages_delivers_each_once()
    {
        var receiver = await Own(await WebhookReceiver.StartAsync(Secret, TimeProvider.System, Ct));
        var db = await DatabaseAsync(nameof(NOT_I_003_Node_restart_with_queued_messages_delivers_each_once));
        var settings = new Dictionary<string, string?> { ["Notifications:ClaimLease"] = "00:00:02", ["Notifications:PollInterval"] = "00:00:00.200" };
        var vault = new MemoryVault();
        var secret = vault.Add(Encoding.UTF8.GetString(Secret));

        // First run: five messages queued, two of them claimed by a worker that dies before sending.
        await using (var first = await NotificationsNode.StartAsync(db, TimeProvider.System, Ct, settings, vault: vault))
        {
            await first.AddWebhookAsync("ops-hook", receiver.Url, secret, Ct);
            for (var i = 0; i < 5; i++)
            {
                await first.Notifications.SendAsync(Hook("ops-hook"), Ct);
            }

            (await first.Outbox.ClaimAsync("ops-hook", DateTimeOffset.UtcNow, 2, TimeSpan.FromSeconds(2), Ct)).Count.ShouldBe(2);
        }

        receiver.Calls.ShouldBe(0);

        // Restart: the workers deliver every message once, the abandoned claims after their lease.
        var second = await Own(await NotificationsNode.StartAsync(db, TimeProvider.System, Ct, settings, vault: vault));
        await using (await second.StartWorkersAsync(Ct))
        {
            await ApiNodeFixture_Poll(() => receiver.Accepted.Count == 5, "all five messages delivered");
            await Task.Delay(TimeSpan.FromSeconds(3), TimeProvider.System, Ct); // no late duplicate after the abandoned leases
        }

        receiver.Accepted.Values.ShouldAllBe(n => n == 1);
        (await RowsAsync(second)).ShouldAllBe(m => m.Status == (short)MessageStatus.Sent && m.Attempts == 1);
    }

    [Fact]
    public async Task NOT_I_007_A_node_whose_claim_ended_while_it_sent_does_not_undo_what_the_other_node_wrote()
    {
        // A clock with 100 ns ticks: PostgreSQL keeps microseconds, and a claim must still be recognised.
        var clock = new TestClock(DateTimeOffset.UtcNow.AddTicks(7));
        var db = await DatabaseAsync(nameof(NOT_I_007_A_node_whose_claim_ended_while_it_sent_does_not_undo_what_the_other_node_wrote));
        var one = await Own(await NotificationsNode.StartAsync(db, clock, Ct));
        var two = await Own(await NotificationsNode.StartAsync(db, clock, Ct));
        await one.AddWebhookAsync("ops-hook", new Uri("http://127.0.0.1:9/"), null, Ct);
        await one.Notifications.SendAsync(Hook("ops-hook"), Ct);
        var lease = TimeSpan.FromSeconds(30);

        var first = (await one.Outbox.ClaimAsync("ops-hook", clock.GetUtcNow(), 5, lease, Ct)).ShouldHaveSingleItem();
        (await two.Outbox.ClaimAsync("ops-hook", clock.GetUtcNow(), 5, lease, Ct)).ShouldBeEmpty("the first node holds it");
        clock.Advance(TimeSpan.FromSeconds(20));
        var renewed = (await one.Outbox.RenewAsync(first.Id, first.ClaimedUntil, clock.GetUtcNow(), lease, Ct)).ShouldNotBeNull();
        clock.Advance(TimeSpan.FromSeconds(20));
        (await two.Outbox.ClaimAsync("ops-hook", clock.GetUtcNow(), 5, lease, Ct)).ShouldBeEmpty("the claim was renewed");

        // The first node hangs; its claim ends and the second one takes the message.
        clock.Advance(TimeSpan.FromSeconds(11));
        var second = (await two.Outbox.ClaimAsync("ops-hook", clock.GetUtcNow(), 5, lease, Ct)).ShouldHaveSingleItem();
        second.Id.ShouldBe(first.Id);

        // The first comes back: it must not send, and a failure it reports late changes nothing.
        (await one.Outbox.RenewAsync(first.Id, renewed, clock.GetUtcNow(), lease, Ct)).ShouldBeNull();
        (await one.Outbox.CompleteAsync(first.Id, renewed, MessageStatus.Queued, 1, clock.GetUtcNow(), null, "timeout", clock.GetUtcNow(), Ct)).ShouldBeFalse();
        (await RowsAsync(one)).Single().ClaimedUntil.ShouldBe(second.ClaimedUntil);
        (await two.Outbox.CompleteAsync(second.Id, second.ClaimedUntil, MessageStatus.Sent, 1, null, "p-2", null, clock.GetUtcNow(), Ct)).ShouldBeTrue();
        (await one.Outbox.CompleteAsync(first.Id, renewed, MessageStatus.Failed, 1, null, null, "timeout", clock.GetUtcNow(), Ct)).ShouldBeFalse();

        var row = (await RowsAsync(two)).Single();
        ((MessageStatus)row.Status, row.ProviderMessageId, row.Error).ShouldBe((MessageStatus.Sent, "p-2", null));
        clock.Advance(TimeSpan.FromMinutes(5));
        (await one.Outbox.ClaimAsync("ops-hook", clock.GetUtcNow(), 5, lease, Ct)).ShouldBeEmpty("it is sent");
    }

    [Fact]
    public async Task NOT_I_009_The_probe_and_the_retention_of_requests_on_PostgreSQL()
    {
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var node = await Own(await NotificationsNode.StartAsync(await DatabaseAsync(nameof(NOT_I_009_The_probe_and_the_retention_of_requests_on_PostgreSQL)), clock, Ct));

        // PostgreSQL refuses this character in a document, and only this request.
        var request = new RequestRecord { Id = Guid.CreateVersion7(), Kind = "alarm.raised", Model = """{"t":"\u0000"}""", CreatedAt = clock.GetUtcNow() };
        await Should.ThrowAsync<Microsoft.EntityFrameworkCore.DbUpdateException>(() => node.Outbox.EnqueueAsync(request, [], Ct));
        await node.Outbox.ProbeAsync(clock.GetUtcNow(), Ct);

        request.Model = """{"t":"Door forced"}""";
        (await node.Outbox.EnqueueAsync(request, [], Ct)).ShouldBeTrue();
        (await node.Outbox.EnqueueAsync(request, [], Ct)).ShouldBeFalse("the id is known");
        clock.Advance(TimeSpan.FromDays(10));
        await node.Outbox.PurgeAsync(clock.GetUtcNow().AddDays(-7), clock.GetUtcNow().AddDays(-31), Ct);
        (await node.Outbox.GetRequestAsync(request.Id, Ct)).ShouldNotBeNull().Model.ShouldBe("{}");
        clock.Advance(TimeSpan.FromDays(22));
        await node.Outbox.PurgeAsync(clock.GetUtcNow().AddDays(-7), clock.GetUtcNow().AddDays(-31), Ct);
        (await node.Outbox.GetRequestAsync(request.Id, Ct)).ShouldBeNull("the probe left nothing either");
    }

    [Fact]
    public async Task NOT_I_010_The_next_call_of_a_roster_is_made_once_by_any_of_two_nodes()
    {
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var db = await DatabaseAsync(nameof(NOT_I_010_The_next_call_of_a_roster_is_made_once_by_any_of_two_nodes));
        var one = await Own(await NotificationsNode.StartAsync(db, clock, Ct));
        await one.AddWebhookAsync("any", new Uri("http://127.0.0.1:9/"), null, Ct);
        await one.Config.SaveChannelAsync(Guid.CreateVersion7(), new ChannelDocument("email-default", ChannelKind.Email, Email: new EmailSettings("127.0.0.1", "wp@watchpoint.test")), Ct);
        List<RecipientDocument> people = [];
        foreach (var name in new[] { "first", "second", "fallback" })
        {
            people.Add(new RecipientDocument(Contact: (await one.AddContactAsync(name, name + "@site.test", "en", Ct)).Value));
        }

        var roster = RosterId.New();
        await one.Config.SaveRosterAsync(roster, new RosterDocument("Guards", null, [new RosterEntryDocument(1, null, null, null, null, people[..2])], people[2..]), 0, null, Ct);
        var two = await Own(await NotificationsNode.StartAsync(db, clock, Ct));
        for (var i = 0; i < 20; i++)
        {
            (await one.Notifications.SendAsync(Alarm([new RecipientRef.Roster(roster, TimeSpan.FromMinutes(5))], AlarmId.New()), Ct)).Value.Messages.ShouldBe(1);
        }

        // Nobody knows these alarms, so each call is made five minutes after it was due.
        foreach (var expected in new[] { 40, 60, 60 })
        {
            clock.Advance(TimeSpan.FromMinutes(11));
            await Task.WhenAll(new[] { one, two }.Select(n => Task.Run(() => n.Provider.GetRequiredService<RosterCalls>().RunOnceAsync(Ct), Ct)));
            (await RowsAsync(two)).Count.ShouldBe(expected);
        }

        (await RowsAsync(two)).GroupBy(m => m.RecipientLabel).ToDictionary(g => g.Key!, g => g.Count()).ShouldBe(
            new Dictionary<string, int> { ["first"] = 20, ["second"] = 20, ["fallback"] = 20 }, ignoreOrder: true);
        (await one.Outbox.DueCallsAsync(DateTimeOffset.MaxValue, 100, Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task NOT_I_005_Two_concurrent_workers_on_the_same_channel_never_send_a_message_twice()
    {
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var receiver = await Own(await WebhookReceiver.StartAsync(Secret, clock, Ct));
        var db = await DatabaseAsync(nameof(NOT_I_005_Two_concurrent_workers_on_the_same_channel_never_send_a_message_twice));
        var settings = new Dictionary<string, string?> { ["Notifications:BatchSize"] = "3" };
        var vault = new MemoryVault();
        var secret = vault.Add(Encoding.UTF8.GetString(Secret));
        var one = await Own(await NotificationsNode.StartAsync(db, clock, Ct, settings, vault: vault));
        var two = await Own(await NotificationsNode.StartAsync(db, clock, Ct, settings, vault: vault));
        await one.AddWebhookAsync("ops-hook", receiver.Url, secret, Ct);
        await two.Config.LoadAsync(Ct);
        for (var i = 0; i < 120; i++)
        {
            await one.Notifications.SendAsync(Hook("ops-hook"), Ct);
        }

        async Task Drain(NotificationsNode node)
        {
            while (await node.Worker.RunOnceAsync("ops-hook", Ct) > 0)
            {
            }
        }

        await Task.WhenAll(Task.Run(() => Drain(one), Ct), Task.Run(() => Drain(two), Ct), Task.Run(() => Drain(one), Ct), Task.Run(() => Drain(two), Ct));

        (await RowsAsync(one)).Where(m => m.Status != (short)MessageStatus.Sent).Select(m => $"{(MessageStatus)m.Status} after {m.Attempts} attempts: {m.Error}").ShouldBeEmpty();
        receiver.Accepted.Count.ShouldBe(120);
        receiver.Accepted.Values.ShouldAllBe(n => n == 1);
        receiver.Calls.ShouldBe(120);
        (await RowsAsync(one)).ShouldAllBe(m => m.Status == (short)MessageStatus.Sent && m.Attempts == 1);
    }

    [Fact]
    public async Task NOT_I_013_An_SMS_and_its_late_report_which_two_nodes_get_at_once()
    {
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var gateway = await Own(await SmsGateway.StartAsync(Ct));
        var db = await DatabaseAsync(nameof(NOT_I_013_An_SMS_and_its_late_report_which_two_nodes_get_at_once));
        var vault = new MemoryVault();
        var one = await Own(await NotificationsNode.StartAsync(db, clock, Ct, vault: vault));
        await one.Config.SaveChannelAsync(Guid.CreateVersion7(), new ChannelDocument("email-default", ChannelKind.Email, Email: new EmailSettings("unused.test", "wp@watchpoint.test")), Ct);
        await one.Config.SaveChannelAsync(Guid.CreateVersion7(), new ChannelDocument("sms", ChannelKind.Sms,
            Sms: gateway.Settings with { Secret = vault.Add("k-1"), SigningSecret = vault.Add(Encoding.UTF8.GetString(Secret)) }), Ct);
        var guard = ContactId.New();
        await one.Config.SaveContactAsync(guard, new ContactDocument("Guard", "guard@site.test", "+212600000001", "ar", "UTC", [ChannelKind.Sms], null), null, Ct);
        var two = await Own(await NotificationsNode.StartAsync(db, clock, Ct, vault: vault));
        for (var i = 0; i < 10; i++)
        {
            await one.Notifications.SendAsync(Alarm([new RecipientRef.Contact(guard)], AlarmId.New()), Ct);
        }

        await Task.WhenAll(new[] { one, two }.Select(n => Task.Run(() => n.Worker.RunOnceAsync("sms", Ct), Ct)));
        gateway.Taken.Count.ShouldBe(10);
        gateway.Taken.ShouldAllBe(m => m["to"]!.GetValue<string>() == "+212600000001" && m["key"]!.GetValue<string>() == "k-1" && m["text"]!.GetValue<string>().Contains("Door forced", StringComparison.Ordinal));
        var messages = await RowsAsync(two);
        messages.ShouldAllBe(m => m.Status == (short)MessageStatus.Sent && m.ProviderMessageId == "G1");

        // Each message is reported as not delivered, to both nodes at the same time: one e-mail each.
        await Task.WhenAll(messages.SelectMany(m => new[] { one, two, one, two }.Select(n => Task.Run(async () =>
        {
            var body = JsonSerializer.Serialize(new { messageId = m.Id, status = "failed" });
            var signature = WebhookSignature.Sign(Secret, body, clock.GetUtcNow());
            (await n.Provider.GetRequiredService<DeliveryReports>().TakeAsync("generic", "sms", Guid.Empty, body, signature, Ct)).IsSuccess.ShouldBeTrue();
        }, Ct))));
        var rows = await RowsAsync(two);
        rows.Count(m => m.Channel == (short)ChannelKind.Sms && m.Status == (short)MessageStatus.Failed).ShouldBe(10);
        rows.Where(m => m.Channel == (short)ChannelKind.Email).Select(m => m.AlarmId).ShouldBe(messages.Select(m => m.AlarmId), ignoreOrder: true);
    }

    [Fact]
    public async Task NOT_I_015_One_modem_for_two_nodes()
    {
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var modem = await Own(new FakeModem { Pin = "1234" });
        var db = await DatabaseAsync(nameof(NOT_I_015_One_modem_for_two_nodes));
        var vault = new MemoryVault();
        var one = await Own(await NotificationsNode.StartAsync(db, clock, Ct, vault: vault));
        await one.Config.SaveChannelAsync(Guid.CreateVersion7(), new ChannelDocument("modem", ChannelKind.Sms,
            Sms: new SmsSettings("modem", Secret: vault.Add("1234"), Modem: new ModemSettings(Host: "127.0.0.1", TcpPort: modem.Port))), Ct);
        var two = await Own(await NotificationsNode.StartAsync(db, clock, Ct, vault: vault));
        var nodes = new[] { one, two };
        async Task RoundAsync(int first)
        {
            for (var i = first; i < first + 10; i++)
            {
                await one.Notifications.SendAsync(Alarm([new RecipientRef.Address(ChannelKind.Sms, "+2126000000" + i)], AlarmId.New()), Ct);
            }

            await Task.WhenAll(nodes.Concat(nodes).Select(n => Task.Run(async () =>
            {
                await n.Modems.RunOnceAsync(Ct);
                await n.Worker.RunOnceAsync("modem", Ct);
            }, Ct)));
        }

        await RoundAsync(10);
        modem.Messages().Select(m => m.To).Distinct().Count().ShouldBe(10);
        modem.Messages().Count.ShouldBe(10);
        modem.MostConnected.ShouldBe(1, "the other node leaves it alone");
        modem.Tried.ShouldBe(["1234"]);
        (await two.Modems.ModemsAsync(Ct)).ShouldHaveSingleItem().Status.ShouldBe("ready");

        // Its node stops: the other one goes on at once.
        var turns = await Task.WhenAll(nodes.Select(n => n.Modems.TurnAsync("modem", Ct)));
        turns.ShouldBe([Turn.Mine, Turn.Other], ignoreOrder: true);
        var owner = nodes[Array.IndexOf(turns, Turn.Mine)];
        nodes = [.. nodes.Where(n => n != owner)];
        await owner.Modems.ReleaseAsync(Ct);
        await RoundAsync(20);
        modem.Messages().Count.ShouldBe(20);
        (await RowsAsync(two)).ShouldAllBe(m => m.Status == (short)MessageStatus.Sent && m.Attempts == 1);
    }

    [Fact]
    public async Task NOT_I_012_A_flood_and_a_quota_hold_for_two_nodes_together()
    {
        // The quota counts by the hours of the clock: two minutes later it must still be the same one.
        var today = DateTimeOffset.UtcNow;
        var clock = new TestClock(new DateTimeOffset(today.Year, today.Month, today.Day, today.Hour, 10, 0, TimeSpan.Zero));
        var receiver = await Own(await WebhookReceiver.StartAsync(Secret, clock, Ct));
        var db = await DatabaseAsync(nameof(NOT_I_012_A_flood_and_a_quota_hold_for_two_nodes_together));
        var counting = new CountingChannelFactory(ChannelKind.Email);
        var vault = new MemoryVault();
        void Count(IServiceCollection s)
        {
            s.Remove(s.First(d => d.ServiceType == typeof(IChannelFactory))); // E-mail; the webhooks stay.
            s.AddSingleton<IChannelFactory>(counting);
        }

        var settings = new Dictionary<string, string?> { ["Notifications:BatchSize"] = "4" };
        var one = await Own(await NotificationsNode.StartAsync(db, clock, Ct, settings, Count, vault));
        await one.Config.SaveChannelAsync(Guid.CreateVersion7(), new ChannelDocument("email-default", ChannelKind.Email, Email: new EmailSettings("unused.test", "wp@watchpoint.test")), Ct);
        await one.Config.SaveChannelAsync(Guid.CreateVersion7(), new ChannelDocument("ops-hook", ChannelKind.Webhook,
            Webhook: new WebhookSettings(receiver.Url.ToString(), AllowHttp: true, SigningSecret: vault.Add(Encoding.UTF8.GetString(Secret))), Quota: new QuotaSettings(PerHour: 10)), Ct);
        var guard = new RecipientRef.Contact(await one.AddContactAsync("Guard", "guard@site.test", "en", Ct));
        var two = await Own(await NotificationsNode.StartAsync(db, clock, Ct, settings, Count, vault));
        for (var i = 0; i < 40; i++)
        {
            await one.Notifications.SendAsync(Alarm([guard], AlarmId.New(), priority: NotificationPriority.Normal), Ct);
            await one.Notifications.SendAsync(Hook("ops-hook"), Ct);
        }

        async Task Drain(NotificationsNode node, string instance)
        {
            while (await node.Worker.RunOnceAsync(instance, Ct) > 0)
            {
            }
        }

        Task DrainAll() => Task.WhenAll(new[] { one, two, one, two }.SelectMany(n => (Task[])[Task.Run(() => Drain(n, "email-default"), Ct), Task.Run(() => Drain(n, "ops-hook"), Ct)]));

        // Five mails and ten calls, whichever node sends them.
        await DrainAll();
        counting.Delivered.Count.ShouldBe(5);
        receiver.Calls.ShouldBe(10);

        // The other 35 alarms are one mail, made by one of the nodes.
        clock.Advance(TimeSpan.FromMinutes(2));
        await DrainAll();
        counting.Delivered.Count.ShouldBe(6);
        counting.Delivered.Values.ShouldAllBe(n => n == 1);
        var mails = (await RowsAsync(two)).Where(m => m.ChannelInstance == "email-default").ToList();
        mails.Count.ShouldBe(41);
        mails.ShouldAllBe(m => m.Status == (short)MessageStatus.Sent);
        mails.Single(m => m.Kind == NotificationKind.AlarmSummary.Value).Subject.ShouldNotBeNull().ShouldContain("35");

        for (var hour = 1; hour <= 3; hour++)
        {
            clock.Advance(TimeSpan.FromHours(1));
            await DrainAll();
            receiver.Calls.ShouldBe(10 * (hour + 1));
        }

        receiver.Accepted.Count.ShouldBe(40);
    }

    [Fact]
    public async Task NOT_I_006_Load_1000_alarms_to_20_recipients_no_crash_each_message_once()
    {
        // Every message on its own: without summaries and with room in the quota (those are in NOT-I-012).
        var counting = new CountingChannelFactory(ChannelKind.Email);
        var node = await Own(await NotificationsNode.StartAsync(await DatabaseAsync(nameof(NOT_I_006_Load_1000_alarms_to_20_recipients_no_crash_each_message_once)),
            TimeProvider.System, Ct, new Dictionary<string, string?> { ["Notifications:BatchSize"] = "200", ["Notifications:PollInterval"] = "00:00:00.200", ["Notifications:Flood:Threshold"] = "0" },
            configure: s =>
            {
                s.RemoveAll<IChannelFactory>();
                s.AddSingleton<IChannelFactory>(counting);
            }));
        await node.Config.SaveChannelAsync(Guid.CreateVersion7(), new Watchpoint.Notifications.Internal.ChannelDocument("email-default", ChannelKind.Email,
            Email: new Watchpoint.Notifications.Internal.EmailSettings("unused.test", "wp@watchpoint.test"), Quota: new QuotaSettings(PerHour: 100_000)), Ct);
        var recipients = new List<RecipientRef>();
        for (var i = 0; i < 20; i++)
        {
            recipients.Add(new RecipientRef.Contact(await node.AddContactAsync("Guard " + i, $"guard{i}@site.test", i % 3 == 0 ? "fr" : "en", Ct)));
        }

        await using (await node.StartWorkersAsync(Ct))
        {
            var watch = Stopwatch.StartNew();
            await Parallel.ForEachAsync(Enumerable.Range(0, 1000), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = Ct }, async (i, ct) =>
                (await node.Notifications.SendAsync(Alarm(recipients, AlarmId.New(), priority: i % 10 == 0 ? NotificationPriority.Critical : NotificationPriority.Normal), ct))
                    .Value.Messages.ShouldBe(20));
            watch.Elapsed.ShouldBeLessThan(TimeSpan.FromMinutes(1), "1,000 alarms are accepted within a minute");

            await ApiNodeFixture_Poll(() => counting.Delivered.Count == 20_000, "every message delivered", TimeSpan.FromMinutes(5));
        }

        counting.Delivered.Values.ShouldAllBe(n => n == 1);
        (await RowsAsync(node)).Count(m => m.Status == (short)MessageStatus.Sent).ShouldBe(20_000);
    }

    [Fact]
    public async Task NOT_I_016_Two_providers_that_hang_do_not_hold_a_stop_longer_than_one()
    {
        var (mail, hook) = (new HangingChannelFactory(ChannelKind.Email), new HangingChannelFactory(ChannelKind.Webhook));
        var node = await Own(await NotificationsNode.StartAsync(await DatabaseAsync(nameof(NOT_I_016_Two_providers_that_hang_do_not_hold_a_stop_longer_than_one)),
            TimeProvider.System, Ct, new Dictionary<string, string?> { ["Notifications:PollInterval"] = "00:00:00.200" },
            configure: s =>
            {
                s.RemoveAll<IChannelFactory>();
                s.AddSingleton<IChannelFactory>(mail);
                s.AddSingleton<IChannelFactory>(hook);
            }));
        await node.Config.SaveChannelAsync(Guid.CreateVersion7(), new Watchpoint.Notifications.Internal.ChannelDocument("email-default", ChannelKind.Email,
            Email: new Watchpoint.Notifications.Internal.EmailSettings("unused.test", "wp@watchpoint.test")), Ct);
        await node.AddWebhookAsync("ops-hook", new Uri("https://unused.test/"), null, Ct);
        var guard = await node.AddContactAsync("Guard", "guard@site.test", "en", Ct);

        Stopwatch watch;
        await using (await node.StartWorkersAsync(Ct))
        {
            (await node.Notifications.SendAsync(Alarm([new RecipientRef.Contact(guard), new RecipientRef.Address(ChannelKind.Webhook, "ops-hook")], AlarmId.New()), Ct)).IsSuccess.ShouldBeTrue();
            await Task.WhenAll(mail.Begun, hook.Begun).WaitAsync(TimeSpan.FromSeconds(60), Ct);
            watch = Stopwatch.StartNew();
        }

        // 5 s for what is being sent and 2 s to note it (NOT §7); one after the other it would be more than 10.
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(9));
        (await RowsAsync(node)).ShouldAllBe(m => m.Status == (short)MessageStatus.Sending);
    }

    private static Task ApiNodeFixture_Poll(Func<bool> condition, string because, TimeSpan? timeout = null) =>
        Api.ApiNodeFixture.PollAsync(() => Task.FromResult(condition()), timeout ?? TimeSpan.FromSeconds(60), because, Ct);

    private sealed class Files : Dictionary<FileId, AttachmentContent>, IAttachmentSource
    {
        public Task<AttachmentContent?> ReadAsync(FileId file, CancellationToken ct) => Task.FromResult(TryGetValue(file, out var c) ? c : null);
    }
}
