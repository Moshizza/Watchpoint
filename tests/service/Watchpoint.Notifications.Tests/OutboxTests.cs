using System.Diagnostics.CodeAnalysis;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Channels;
using Watchpoint.Notifications.Internal;
using Watchpoint.Notifications.Internal.Channels.Webhook;
using Watchpoint.Notifications.Internal.Outbox;
using Watchpoint.Pipeline.Contracts;
using Xunit;
using static Watchpoint.Notifications.Tests.NotificationsHarness;

namespace Watchpoint.Notifications.Tests;

/// <summary>Outbox, delivery worker, retries, dead letters, fallback, timeline, callbacks (spec NOT §7).</summary>
[Trait("layer", "U")]
[Trait("spec", "NOT")]
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
public sealed class OutboxTests : IDisposable
{
    private readonly NotificationsHarness _h = new();

    public void Dispose() => _h.Dispose();

    private async Task<UserId> ReadyAsync()
    {
        await _h.AddChannelsAsync();
        return await _h.VerifiedUserAsync("Ada");
    }

    private Task<Kernel.Results.Result<NotificationTicket>> SendAsync(UserId user, NotificationPriority priority = NotificationPriority.Normal, NotificationContext? context = null) =>
        _h.Router.SendAsync(Request(NotificationKind.Custom, [new RecipientRef.User(user)], priority, """{"message":{"subject":"S","text":"T"}}""", context: context), Ct);

    [Fact]
    public async Task NOT_U_076_Messages_queued_at_the_same_time_wake_the_worker_once()
    {
        var signal = new OutboxSignal();
        var notifiers = Math.Max(4, Environment.ProcessorCount);
        using var together = new Barrier(notifiers);

        // Each round every sender finds the signal unset at the same moment; the worker takes the wake-up before the next round.
        for (var round = 0; round < 500; round++)
        {
            await Task.WhenAll(Enumerable.Range(0, notifiers).Select(_ => Task.Factory.StartNew(() =>
            {
                together.SignalAndWait(Ct);
                signal.Notify("mail");
            }, Ct, TaskCreationOptions.LongRunning, TaskScheduler.Default)));
            await signal.WaitAsync("mail", Timeout.InfiniteTimeSpan, TimeProvider.System, Ct);
        }

        var second = signal.WaitAsync("mail", Timeout.InfiniteTimeSpan, TimeProvider.System, Ct);
        second.IsCompleted.ShouldBeFalse("the last round left one wake-up, already taken");
        signal.Notify("mail");
        await second;
    }

    [Fact]
    public async Task NOT_U_015_Outbox_enqueue_is_transactional_with_the_request()
    {
        var user = await ReadyAsync();

        _h.Interceptor.Armed = true;
        await Should.ThrowAsync<DbUpdateException>(() => SendAsync(user));
        (await _h.RequestsAsync()).ShouldBeEmpty();
        (await _h.MessagesAsync()).ShouldBeEmpty();

        var ticket = (await SendAsync(user)).Value;
        (await _h.RequestsAsync()).Single().Id.ShouldBe(ticket.RequestId);
        (await _h.MessagesAsync()).Single().RequestId.ShouldBe(ticket.RequestId);
    }

    [Fact]
    public async Task NOT_U_016_Worker_claims_in_priority_order_and_batches_without_double_claims()
    {
        var user = await ReadyAsync();
        await SendAsync(user, NotificationPriority.Low);
        await SendAsync(user, NotificationPriority.Normal);
        await SendAsync(user, NotificationPriority.Critical);
        await SendAsync(user, NotificationPriority.High);
        var now = _h.Clock.GetUtcNow();

        var first = await _h.Outbox.ClaimAsync("email-default", now, 2, TimeSpan.FromMinutes(2), Ct);
        first.Select(m => (NotificationPriority)m.Priority).ShouldBe([NotificationPriority.Critical, NotificationPriority.High]);
        var second = await _h.Outbox.ClaimAsync("email-default", now, 10, TimeSpan.FromMinutes(2), Ct);
        second.Select(m => (NotificationPriority)m.Priority).ShouldBe([NotificationPriority.Normal, NotificationPriority.Low]);
        (await _h.Outbox.ClaimAsync("email-default", now, 10, TimeSpan.FromMinutes(2), Ct)).ShouldBeEmpty();
        (await _h.Outbox.ClaimAsync("ops-hook", now, 10, TimeSpan.FromMinutes(2), Ct)).ShouldBeEmpty();

        // A claim whose worker died is claimed again once its lease expired.
        (await _h.Outbox.ClaimAsync("email-default", now.AddMinutes(3), 10, TimeSpan.FromMinutes(2), Ct)).Count.ShouldBe(4);

        // The worker processes a batch and records the outcome.
        _h.Clock.Advance(TimeSpan.FromMinutes(10));
        (await _h.Worker.RunOnceAsync("email-default", Ct)).ShouldBe(4);
        (await _h.MessagesAsync()).ShouldAllBe(m => m.Status == (short)MessageStatus.Sent && m.Attempts == 1 && m.ProviderMessageId == "provider-1");
        _h.Delivered.Select(d => d.Message.Priority).ShouldBe([NotificationPriority.Critical, NotificationPriority.High, NotificationPriority.Normal, NotificationPriority.Low]);
    }

    [Fact]
    public async Task NOT_U_080_A_slow_channel_and_a_second_node_send_each_message_once()
    {
        var user = await ReadyAsync();
        for (var i = 0; i < 4; i++)
        {
            await SendAsync(user);
        }

        // Every send takes a minute and a half; the claim of the four lasts two. The other node looks for work during each send.
        var otherNodeLooks = true;
        _h.WhileSending = async _ =>
        {
            _h.Clock.Advance(TimeSpan.FromSeconds(90));
            if (otherNodeLooks)
            {
                otherNodeLooks = false;
                await _h.Worker.RunOnceAsync("email-default", Ct);
                otherNodeLooks = true;
            }
        };
        await _h.Worker.RunOnceAsync("email-default", Ct);

        _h.Delivered.GroupBy(d => d.Message.MessageId).Select(g => g.Count()).ShouldBe([1, 1, 1, 1]);
        (await _h.MessagesAsync()).ShouldAllBe(m => m.Status == (short)MessageStatus.Sent && m.Attempts == 1);
    }

    [Fact]
    public async Task NOT_U_080_A_node_that_lost_its_claim_while_sending_does_not_undo_what_the_other_wrote()
    {
        var user = await ReadyAsync();
        await SendAsync(user);

        // The first send hangs for longer than the claim and then fails; meanwhile the other node sent the message.
        var first = true;
        _h.WhileSending = async _ =>
        {
            if (first)
            {
                first = false;
                _h.Clock.Advance(TimeSpan.FromMinutes(3));
                await _h.Worker.RunOnceAsync("email-default", Ct);
                _h.Outcome = (_, _) => DeliveryResult.Transient("timeout");
            }
        };
        await _h.Worker.RunOnceAsync("email-default", Ct);

        (await _h.MessagesAsync()).Single().Status.ShouldBe((short)MessageStatus.Sent);
    }

    [Fact]
    public async Task NOT_U_126_A_node_that_stops_while_it_sends_notes_the_message_as_sent()
    {
        var user = await ReadyAsync();
        await SendAsync(user);
        await SendAsync(user);

        // The node is told to stop while the provider has the first message.
        using var stop = new CancellationTokenSource();
        _h.WhileSending = _ => stop.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => _h.Worker.RunOnceAsync("email-default", stop.Token));
        _h.Delivered.Count.ShouldBe(1, "a node that stops begins no other message");
        var first = _h.Delivered.Single().Message.MessageId;
        (await _h.MessagesAsync()).Single(m => m.Id == first).Status.ShouldBe((short)MessageStatus.Sent);

        // The next start sends the other one, when the claim ended, and not the first again.
        _h.WhileSending = null;
        _h.Clock.Advance(TimeSpan.FromMinutes(3));
        await _h.Worker.RunOnceAsync("email-default", Ct);
        _h.Delivered.GroupBy(d => d.Message.MessageId).Select(g => g.Count()).ShouldBe([1, 1]);
    }

    [Fact]
    public async Task NOT_U_127_A_provider_that_hangs_holds_a_stop_for_a_few_seconds_only()
    {
        var user = await ReadyAsync();
        await SendAsync(user);
        using var stop = new CancellationTokenSource();
        var begun = new TaskCompletionSource();
        _h.WhileSending = _ =>
        {
            begun.TrySetResult();
            return new TaskCompletionSource().Task.WaitAsync(_h.Sending);
        };
        var run = _h.Worker.RunOnceAsync("email-default", stop.Token);
        await begun.Task;
        await stop.CancelAsync();

        _h.Clock.Advance(DeliveryWorker.SendAfterStop - TimeSpan.FromSeconds(1));
        _h.Sending.IsCancellationRequested.ShouldBeFalse("the provider may still answer");
        _h.Clock.Advance(TimeSpan.FromSeconds(1));
        await Should.ThrowAsync<OperationCanceledException>(() => run);
        (await _h.MessagesAsync()).Single().Status.ShouldBe((short)MessageStatus.Sending, "nobody knows whether it was sent: it is sent again");
    }

    [Fact]
    public async Task NOT_U_128_A_send_that_fails_during_the_stop_is_tried_again_by_the_next_node()
    {
        var user = await ReadyAsync();
        await SendAsync(user);
        using var stop = new CancellationTokenSource();
        _h.WhileSending = _ => stop.CancelAsync();
        _h.Outcome = (_, _) => DeliveryResult.Permanent("refused");
        await _h.Worker.RunOnceAsync("email-default", stop.Token);
        var message = (await _h.MessagesAsync()).Single();
        (message.Status, message.Attempts).ShouldBe(((short)MessageStatus.Sending, 0));

        (_h.WhileSending, _h.Outcome) = (null, (_, _) => DeliveryResult.Sent("provider-1"));
        _h.Clock.Advance(TimeSpan.FromMinutes(3));
        await _h.Worker.RunOnceAsync("email-default", Ct);
        (await _h.MessagesAsync()).Single().Status.ShouldBe((short)MessageStatus.Sent);
    }

    [Fact]
    public async Task NOT_U_017_Retry_delays_and_permanent_vs_transient_classification()
    {
        var policy = new RetryPolicy([TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(30)], 3);
        var t0 = DateTimeOffset.UnixEpoch;
        policy.Decide(DeliveryOutcome.Transient, 1, NotificationPriority.Normal, false, t0).ShouldBe(new RetryDecision(MessageStatus.Queued, t0.AddSeconds(10), false));
        policy.Decide(DeliveryOutcome.Transient, 2, NotificationPriority.Normal, false, t0).NextAttemptAt.ShouldBe(t0.AddSeconds(30));
        policy.Decide(DeliveryOutcome.Transient, 3, NotificationPriority.Normal, false, t0).NextAttemptAt.ShouldBe(t0.AddMinutes(2));
        policy.Decide(DeliveryOutcome.Transient, 4, NotificationPriority.Normal, false, t0).NextAttemptAt.ShouldBe(t0.AddMinutes(10));
        policy.Decide(DeliveryOutcome.Transient, 5, NotificationPriority.Normal, false, t0).NextAttemptAt.ShouldBe(t0.AddMinutes(30));
        policy.Decide(DeliveryOutcome.Transient, 6, NotificationPriority.Normal, false, t0).Status.ShouldBe(MessageStatus.DeadLetter);
        policy.Decide(DeliveryOutcome.Permanent, 1, NotificationPriority.Normal, false, t0).Status.ShouldBe(MessageStatus.Failed);
        policy.Decide(DeliveryOutcome.Sent, 1, NotificationPriority.Normal, false, t0).Status.ShouldBe(MessageStatus.Sent);

        RetryPolicy.Classify(200).ShouldBe(DeliveryOutcome.Sent);
        RetryPolicy.Classify(204).ShouldBe(DeliveryOutcome.Sent);
        RetryPolicy.Classify(429).ShouldBe(DeliveryOutcome.Transient);
        RetryPolicy.Classify(408).ShouldBe(DeliveryOutcome.Transient);
        RetryPolicy.Classify(503).ShouldBe(DeliveryOutcome.Transient);
        RetryPolicy.Classify(400).ShouldBe(DeliveryOutcome.Permanent);
        RetryPolicy.Classify(404).ShouldBe(DeliveryOutcome.Permanent);

        var user = await ReadyAsync();
        await SendAsync(user);
        _h.Outcome = (_, _) => DeliveryResult.Transient("421 try later");
        await _h.Worker.RunOnceAsync("email-default", Ct);
        var row = (await _h.MessagesAsync()).Single();
        (row.Status, row.Attempts, row.NextAttemptAt, row.Error).ShouldBe(((short)MessageStatus.Queued, 1, _h.Clock.GetUtcNow().AddSeconds(10), "421 try later"));
        (await _h.Worker.RunOnceAsync("email-default", Ct)).ShouldBe(0); // not due yet

        _h.Outcome = (_, _) => DeliveryResult.Permanent("550 no such user");
        _h.Clock.Advance(TimeSpan.FromSeconds(10));
        await _h.Worker.RunOnceAsync("email-default", Ct);
        (await _h.MessagesAsync()).Single().Status.ShouldBe((short)MessageStatus.Failed);
    }

    [Fact]
    public async Task NOT_U_018_Dead_letter_after_the_last_retry_then_retry_and_discard()
    {
        var user = await ReadyAsync();
        await SendAsync(user);
        _h.Outcome = (_, _) => DeliveryResult.Transient("timeout");
        for (var i = 0; i < 6; i++)
        {
            (await _h.Worker.RunOnceAsync("email-default", Ct)).ShouldBe(1);
            _h.Clock.Advance(TimeSpan.FromHours(1));
        }

        var dead = (await _h.MessagesAsync()).Single();
        (dead.Status, dead.Attempts).ShouldBe(((short)MessageStatus.DeadLetter, 6));
        var actor = UserId.New();

        (await _h.Admin.RetryAsync(dead.Id, actor, Ct)).IsSuccess.ShouldBeTrue();
        var retried = (await _h.MessagesAsync()).Single();
        (retried.Status, retried.Attempts).ShouldBe(((short)MessageStatus.Queued, 0));
        (await _h.Admin.RetryAsync(dead.Id, actor, Ct)).Error.Code.Value.ShouldBe(NotificationErrors.MessageNotDeadLetter);
        (await _h.Admin.DiscardAsync(dead.Id, actor, Ct)).Error.Code.Value.ShouldBe(NotificationErrors.MessageNotDeadLetter);
        (await _h.Admin.RetryAsync(Guid.NewGuid(), actor, Ct)).Error.Code.Value.ShouldBe(NotificationErrors.MessageNotFound);

        _h.Outcome = (_, _) => DeliveryResult.Sent();
        await _h.Worker.RunOnceAsync("email-default", Ct);
        (await _h.MessagesAsync()).Single().Status.ShouldBe((short)MessageStatus.Sent);

        await SendAsync(user);
        _h.Outcome = (_, _) => DeliveryResult.Transient("timeout");
        for (var i = 0; i < 6; i++)
        {
            await _h.Worker.RunOnceAsync("email-default", Ct);
            _h.Clock.Advance(TimeSpan.FromHours(1));
        }

        var second = (await _h.MessagesAsync()).Single(m => m.Status == (short)MessageStatus.DeadLetter);
        (await _h.Admin.DiscardAsync(second.Id, actor, Ct)).IsSuccess.ShouldBeTrue();
        (await _h.MessagesAsync()).Count.ShouldBe(1);
        _h.Audit.Records.Select(r => r.Action.Value).ShouldBe(["notifications.message.retried", "notifications.message.discarded"]);
    }

    [Fact]
    public async Task NOT_U_019_Critical_messages_fall_back_to_the_next_channel()
    {
        await _h.AddChannelsAsync();
        await _h.Config.SaveChannelAsync(Guid.CreateVersion7(), new ChannelDocument("sms-test", ChannelKind.Sms), Ct);
        var user = _h.Users.Add("Ada", email: "ada@example.com", phone: "+33600000001");
        await _h.VerifyAsync(user, ChannelKind.Email, "ada@example.com");
        await _h.VerifyAsync(user, ChannelKind.Sms, "+33600000001");

        await _h.Router.SendAsync(Request(NotificationKind.Custom, [new RecipientRef.User(user)], NotificationPriority.Critical,
            """{"message":{"subject":"S","text":"Fire"}}""", channels: [ChannelKind.Email]), Ct);
        await _h.Router.SendAsync(Request(NotificationKind.Custom, [new RecipientRef.User(user)], NotificationPriority.High,
            """{"message":{"subject":"S","text":"Smoke"}}""", channels: [ChannelKind.Email]), Ct);
        _h.Outcome = (instance, _) => instance == "email-default" ? DeliveryResult.Transient("down") : DeliveryResult.Sent();

        for (var i = 0; i < 3; i++)
        {
            await _h.Worker.RunOnceAsync("email-default", Ct);
            _h.Clock.Advance(TimeSpan.FromMinutes(5));
        }

        var sms = (await _h.MessagesAsync()).Where(m => m.Channel == (short)ChannelKind.Sms).ToList();
        sms.Single().Body.ShouldBe("Fire");
        sms.Single().Address.ShouldBe("+33600000001");
        await _h.Worker.RunOnceAsync("sms-test", Ct);
        _h.Delivered.ShouldContain(d => d.Instance == "sms-test" && d.Message.Body == "Fire");
        _h.Delivered.ShouldNotContain(d => d.Instance == "sms-test" && d.Message.Body == "Smoke");
    }

    [Fact]
    public async Task NOT_U_020_Alarm_timeline_status_records_are_posted_to_the_alarm_partition()
    {
        var user = await ReadyAsync();
        var device = DeviceId.New();
        var alarm = AlarmId.New();
        var context = new NotificationContext(Guid.NewGuid(), new NotificationIssuer("Alarms"), alarm, device, AlarmPartition: Partitioning.Of(device), AlarmPriority: 50);
        await _h.Router.SendAsync(Request(NotificationKind.AlarmRaised, [new RecipientRef.User(user)], NotificationPriority.Critical, AlarmModelJson(), context: context), Ct);
        await _h.Worker.RunOnceAsync("email-default", Ct);

        var (stream, envelope) = _h.Log.Records.Single();
        stream.ShouldBeNull();
        envelope.Kind.ShouldBe(HistoryRecordKinds.AlarmNotificationStatus);
        envelope.Dev.ShouldBe(device);
        envelope.P.ShouldBe(Partitioning.Of(device));
        envelope.Corr.Alarm.ShouldBe(alarm);
        var body = _h.LogRegistry.DeserializeBody<AlarmNotificationStatusBody>(envelope.Kind, envelope.Body);
        body.ShouldBe(new AlarmNotificationStatusBody(alarm.Value, "Ada", "email", "sent"));

        // System alarm (no device), permanent failure: the system stream, status failed with the error.
        var system = new NotificationContext(Guid.NewGuid(), new NotificationIssuer("Alarms"), AlarmId.New(), AlarmPriority: 50);
        await _h.Router.SendAsync(Request(NotificationKind.AlarmRaised, [new RecipientRef.User(user)], NotificationPriority.Critical, AlarmModelJson(), context: system), Ct);
        _h.Outcome = (_, _) => DeliveryResult.Permanent("550 rejected");
        await _h.Worker.RunOnceAsync("email-default", Ct);
        var failed = _h.Log.Records[1];
        failed.Stream.ShouldBe(LogStream.Sys);
        _h.LogRegistry.DeserializeBody<AlarmNotificationStatusBody>(failed.Envelope.Kind, failed.Envelope.Body).ShouldBe(
            new AlarmNotificationStatusBody(system.AlarmId!.Value.Value, "Ada", "email", "failed", "550 rejected"));

        // It was the only message of the alarm: nobody was reached.
        var nobody = _h.Log.Records[2];
        nobody.Stream.ShouldBe(LogStream.Sys);
        _h.LogRegistry.DeserializeBody<AlarmNotificationStatusBody>(nobody.Envelope.Kind, nobody.Envelope.Body).ShouldBe(
            new AlarmNotificationStatusBody(system.AlarmId!.Value.Value, "", "", "nobodyReached", "notDelivered"));

        // Non-alarm messages never write timeline records.
        await SendAsync(user);
        _h.Outcome = (_, _) => DeliveryResult.Sent();
        await _h.Worker.RunOnceAsync("email-default", Ct);
        _h.Log.Records.Count.ShouldBe(3);
    }

    [Fact]
    public async Task NOT_U_021_Provider_callbacks_update_delivered_status_with_signature_validation()
    {
        var user = await ReadyAsync();
        var secret = _h.Vault.Add("hook-secret");
        await _h.Config.SaveChannelAsync(Guid.CreateVersion7(), new ChannelDocument("signed-hook", ChannelKind.Webhook,
            Webhook: new WebhookSettings("https://hooks.example.com/y", SigningSecret: secret)), Ct);
        var alarm = AlarmId.New();
        var context = new NotificationContext(Guid.NewGuid(), new NotificationIssuer("Alarms"), alarm, DeviceId.New(), AlarmPriority: 50);
        await _h.Router.SendAsync(Request(NotificationKind.AlarmRaised, [new RecipientRef.Address(ChannelKind.Webhook, "signed-hook")], NotificationPriority.High,
            AlarmModelJson(), context: context), Ct);
        _h.Outcome = (_, _) => DeliveryResult.Sent();
        await _h.Worker.RunOnceAsync("signed-hook", Ct);
        var message = (await _h.MessagesAsync()).Single();

        var body = $$"""{"messageId":"{{message.Id}}","status":"delivered"}""";
        var signature = WebhookSignature.Sign(Encoding.UTF8.GetBytes("hook-secret"), body, _h.Clock.GetUtcNow());

        (await _h.Reports.TakeAsync("webhook", "signed-hook", Guid.Empty, body, "t=1,v1=00", Ct)).Error.Code.Value.ShouldBe(NotificationErrors.CallbackInvalidSignature);
        (await _h.Reports.TakeAsync("webhook", "signed-hook", Guid.Empty, body.Replace("delivered", "delivered ", StringComparison.Ordinal), signature, Ct))
            .Error.Code.Value.ShouldBe(NotificationErrors.CallbackInvalidSignature);
        (await _h.Reports.TakeAsync("twilio", "signed-hook", Guid.Empty, body, signature, Ct)).Error.Code.Value.ShouldBe(NotificationErrors.CallbackInvalidSignature);
        (await _h.MessagesAsync()).Single().Status.ShouldBe((short)MessageStatus.Sent);

        (await _h.Reports.TakeAsync("webhook", "signed-hook", Guid.Empty, body, signature, Ct)).IsSuccess.ShouldBeTrue();
        (await _h.MessagesAsync()).Single().Status.ShouldBe((short)MessageStatus.Delivered);
        _h.LogRegistry.DeserializeBody<AlarmNotificationStatusBody>(HistoryRecordKinds.AlarmNotificationStatus, _h.Log.Records[^1].Envelope.Body).Status.ShouldBe("delivered");

        // A signature older than the tolerance is refused (replay).
        _h.Clock.Advance(TimeSpan.FromMinutes(6));
        (await _h.Reports.TakeAsync("webhook", "signed-hook", Guid.Empty, body, signature, Ct)).Error.Code.Value.ShouldBe(NotificationErrors.CallbackInvalidSignature);
    }

    private Task<Kernel.Results.Result<NotificationTicket>> SendAlarmAsync(IReadOnlyList<RecipientRef> recipients, AlarmId alarm, NotificationPriority priority = NotificationPriority.High, ChannelKind channel = ChannelKind.Email) =>
        _h.Router.SendAsync(Request(NotificationKind.AlarmRaised, recipients, priority, AlarmModelJson(),
            context: new NotificationContext(Guid.CreateVersion7(), new NotificationIssuer("Alarms"), alarm)) with
        { Channels = [channel] }, Ct);

    /// <summary>The lines "nobody was reached" on the timelines: the alarm and why.</summary>
    private List<(Guid Alarm, string? Why)> Unreached() => [.. _h.Log.Records
        .Where(r => r.Envelope.Kind == HistoryRecordKinds.AlarmNotificationStatus)
        .Select(r => _h.LogRegistry.DeserializeBody<AlarmNotificationStatusBody>(r.Envelope.Kind, r.Envelope.Body))
        .Where(b => b.Status == "nobodyReached").Select(b => (b.AlarmId, b.Error))];

    [Fact]
    public async Task NOT_U_081_An_alarm_message_for_nobody_is_said_on_the_timeline_as_an_event_and_in_health()
    {
        var user = await ReadyAsync();
        _h.Rights.Grant(user, "alarms.view");
        var (empty, noAddress, noChannel, reached) = (NewAlarm(), NewAlarm(), NewAlarm(), NewAlarm());

        await SendAlarmAsync([new RecipientRef.Group(_h.Groups.Add())], empty);
        await SendAlarmAsync([new RecipientRef.User(user)], noAddress, channel: ChannelKind.Sms);
        await SendAlarmAsync([new RecipientRef.Address(ChannelKind.Webhook, "gone")], noChannel, channel: ChannelKind.Webhook);
        await SendAlarmAsync([new RecipientRef.Address(ChannelKind.Email, "ops@example.com")], reached);
        await SendAsync(user); // not about an alarm

        Unreached().ShouldBe([(empty.Value, "noRecipient"), (noAddress.Value, "noAddress"), (noChannel.Value, "noChannel")]);
        _h.Events.Kinds.ShouldBe(["notifications.nobodyReached"]);
        _h.Events.Payloads.Single()["alarmId"].AsString().ShouldBe(empty.Value.ToString());
        (await _h.Outbox.UnreachedAsync(_h.Clock.GetUtcNow().AddHours(-24), Ct)).ShouldBe(new UnreachedNotifications(3, _h.Clock.GetUtcNow()));
        _h.Clock.Advance(TimeSpan.FromHours(25));
        (await _h.Outbox.UnreachedAsync(_h.Clock.GetUtcNow().AddHours(-24), Ct)).ShouldBe(new UnreachedNotifications(0, null));
    }

    [Fact]
    public async Task NOT_U_081_One_wrong_address_does_not_keep_the_message_from_the_others()
    {
        await _h.AddChannelsAsync();
        await SendAlarmAsync([new RecipientRef.Address(ChannelKind.Email, "not an address"), new RecipientRef.Address(ChannelKind.Email, "ops@example.com")], NewAlarm());
        (await _h.MessagesAsync()).Select(m => m.Address).ShouldBe(["not an address", "ops@example.com"], ignoreOrder: true);
    }

    [Fact]
    public async Task NOT_U_082_An_alarm_message_that_failed_for_everybody_is_said_once()
    {
        await _h.AddChannelsAsync();
        RecipientRef first = new RecipientRef.Address(ChannelKind.Email, "a@example.com");
        RecipientRef second = new RecipientRef.Address(ChannelKind.Email, "b@example.com");
        var (nobody, one) = (NewAlarm(), NewAlarm());

        // One of two arrives: somebody knows.
        _h.Outcome = (_, m) => m.Address == "a@example.com" ? DeliveryResult.Permanent("no such mailbox") : DeliveryResult.Sent("p");
        await SendAlarmAsync([first, second], one);
        await _h.Worker.RunOnceAsync("email-default", Ct);
        Unreached().ShouldBeEmpty();

        // None of two arrives.
        _h.Outcome = (_, _) => DeliveryResult.Permanent("no such mailbox");
        await SendAlarmAsync([first, second], nobody);
        await _h.Worker.RunOnceAsync("email-default", Ct);
        Unreached().ShouldBe([(nobody.Value, "notDelivered")]);
        _h.Events.Kinds.ShouldBe(["notifications.nobodyReached"]);
        (await _h.Outbox.UnreachedAsync(_h.Clock.GetUtcNow().AddHours(-1), Ct)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task NOT_U_083_A_flood_of_alarms_without_recipient_gives_one_event_in_ten_minutes()
    {
        await _h.AddChannelsAsync();
        var nobody = new RecipientRef.Group(_h.Groups.Add());
        for (var i = 0; i < 50; i++)
        {
            await SendAlarmAsync([nobody], NewAlarm());
        }

        Unreached().Count.ShouldBe(50, "every alarm says it itself");
        _h.Events.Payloads.Select(p => p["count"].AsInt()).ShouldBe([1]);
        _h.Clock.Advance(TimeSpan.FromMinutes(10));
        await SendAlarmAsync([nobody], NewAlarm());
        _h.Events.Payloads.Select(p => p["count"].AsInt()).ShouldBe([1, 50]);
    }

    private static AlarmId NewAlarm() => AlarmId.From(Guid.CreateVersion7());
}
