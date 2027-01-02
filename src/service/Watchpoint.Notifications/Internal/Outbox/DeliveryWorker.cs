using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Shutdown;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Channels;
using Watchpoint.Notifications.Internal.Channels;
using Watchpoint.Notifications.Internal.Channels.Push;
using Watchpoint.Notifications.Internal.Channels.Sms.Modem;
using Watchpoint.Notifications.Internal.Storage;

namespace Watchpoint.Notifications.Internal.Outbox;

/// <summary>
/// Delivers the messages of one channel instance (spec NOT §7): claims a batch (most urgent first), sends each message, and records the
/// outcome through the retry policy; posts alarm timeline records; a Critical message that keeps failing falls back to the recipient's next
/// channel.
/// </summary>
internal sealed class DeliveryWorker(
    OutboxStore outbox,
    ChannelRegistry channels,
    RetryPolicy policy,
    FallbackRouter fallback,
    QuotaGate gate,
    FloodSummaries summaries,
    AlarmTimeline timeline,
    FinalFailures failures,
    NotificationsMetrics metrics,
    Microsoft.Extensions.Options.IOptions<NotificationsOptions> options,
    TimeProvider time,
    ILogger<DeliveryWorker> logger,
    ModemDesk modems,
    INotificationStillDue? stillDue = null)
{
    /// <summary>How long a message that is being sent when the node stops may still take (spec NOT §7).</summary>
    public static readonly TimeSpan SendAfterStop = TimeSpan.FromSeconds(5);

    /// <summary>How long the note of what became of it may take after that.</summary>
    public static readonly TimeSpan NoteAfterStop = TimeSpan.FromSeconds(2);

    /// <summary>From when on a warning that waits is asked about.</summary>
    public static readonly TimeSpan AskAfter = TimeSpan.FromMinutes(15);

    /// <summary>Claims and delivers one batch of an instance. A stop begins no other message; the one that is being sent is finished and noted.</summary>
    /// <returns>The number of messages processed.</returns>
    public async Task<int> RunOnceAsync(string instance, CancellationToken ct)
    {
        var turn = await modems.TurnAsync(instance, ct).ConfigureAwait(false);
        if (turn == Turn.Other)
        {
            return 0;
        }

        // First the messages that waited: they are older, and what room there is belongs to them.
        var queued = await summaries.RunOnceAsync(instance, ct).ConfigureAwait(false);
        var batch = await outbox.ClaimAsync(instance, time.GetUtcNow(), options.Value.BatchSize, options.Value.ClaimLease, ct).ConfigureAwait(false);
        if (queued + batch.Count == 0)
        {
            // Messages about the licence only when there is nothing else to do, and one at a time: an alarm never waits behind several of them.
            batch = await outbox.ClaimAsync(instance, time.GetUtcNow(), 1, options.Value.ClaimLease, ct, licence: true).ConfigureAwait(false);
        }

        var together = new List<MessageRecord>();
        foreach (var message in batch)
        {
            if (await outbox.RenewAsync(message.Id, message.ClaimedUntil, time.GetUtcNow(), options.Value.ClaimLease, ct).ConfigureAwait(false) is { } claim)
            {
                message.ClaimedUntil = claim;
                if (turn == Turn.Nobody)
                {
                    await FinishAsync(instance, message, Away(message), ct).ConfigureAwait(false);
                    continue;
                }

                if (await OutdatedAsync(message, ct).ConfigureAwait(false))
                {
                    await outbox.CompleteAsync(message.Id, message.ClaimedUntil, MessageStatus.Suppressed, message.Attempts, null, message.ProviderMessageId, NotificationErrors.NoLongerDue,
                        time.GetUtcNow(), ct).ConfigureAwait(false);
                    continue;
                }

                switch (await gate.AdmitAsync(message, ct).ConfigureAwait(false))
                {
                    case Admission.Send when message.Channel == (short)ChannelKind.Push:
                        together.Add(message);
                        break;
                    case Admission.Send:
                        await FinishAsync(instance, message, await SendAsync(instance, message, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
                        break;
                    case Admission.Refused:
                        await FinishAsync(instance, message, DeliveryResult.Permanent(NotificationErrors.QuotaExceeded), ct).ConfigureAwait(false);
                        break;
                    case Admission.Waits when message.Error != QuotaGate.Quota && await outbox.GetAsync(message.Id, ct).ConfigureAwait(false) is { Error: QuotaGate.Quota }:
                        // It may take hours: the alarm says so, once.
                        await timeline.PostManyAsync([message], MessageStatus.Held, QuotaGate.Quota, ct).ConfigureAwait(false);
                        break;
                }
            }
        }

        if (together.Count > 0)
        {
            var results = await SendTogetherAsync(instance, together, ct).ConfigureAwait(false);
            for (var i = 0; i < together.Count; i++)
            {
                await FinishAsync(instance, together[i], results[i], ct).ConfigureAwait(false);
            }
        }

        return queued + batch.Count;
    }

    private async Task<IReadOnlyList<DeliveryResult>> SendTogetherAsync(string instance, List<MessageRecord> messages, CancellationToken ct)
    {
        using var lease = await channels.LeaseAsync(instance, ct).ConfigureAwait(false);
        if (lease?.Channel is not IChannelOfMany channel)
        {
            return messages.ConvertAll(_ => DeliveryResult.Permanent(NotificationErrors.ChannelUnavailable));
        }

        ct.ThrowIfCancellationRequested();
        using var sending = new OutlastingToken(SendAfterStop, time, ct);
        try
        {
            return await channel.SendManyAsync(messages.ConvertAll(ToChannelMessage), sending.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !sending.Token.IsCancellationRequested)
        {
            return messages.ConvertAll(_ => DeliveryResult.Transient(ex.GetType().Name + ": " + ex.Message));
        }
    }

    /// <summary>Whether a warning about the licence waited so long that its reason is gone. A new one is not asked about: this node may not know yet what another one saw.</summary>
    private async Task<bool> OutdatedAsync(MessageRecord message, CancellationToken ct) =>
        stillDue is not null && message.Kind == NotificationKind.LicenceWarning.Value && time.GetUtcNow() - message.CreatedAt > AskAfter
        && !await stillDue.IsAsync(message.RequestId, ct).ConfigureAwait(false);

    /// <summary>
    /// The node with the modem is away. A critical message, or one to somebody on duty, does not wait for it: another channel of the person, else the next call.
    /// The others are tried again as after any failure.
    /// </summary>
    private static DeliveryResult Away(MessageRecord message) =>
        message.OnDuty || (message.Priority == (short)NotificationPriority.Critical && message.FallbackChannels is not null)
            ? DeliveryResult.Permanent(NotificationErrors.ModemNotReady)
            : DeliveryResult.Transient(NotificationErrors.ModemNotReady);

    private async Task<DeliveryResult> SendAsync(string instance, MessageRecord message, CancellationToken ct)
    {
        using var lease = await channels.LeaseAsync(instance, ct).ConfigureAwait(false);
        if (lease is null)
        {
            return DeliveryResult.Permanent(NotificationErrors.ChannelUnavailable);
        }

        // From here on the provider may have the message, whatever we do.
        ct.ThrowIfCancellationRequested();
        using var sending = new OutlastingToken(SendAfterStop, time, ct);
        try
        {
            return await lease.Channel.SendAsync(ToChannelMessage(message), sending.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !sending.Token.IsCancellationRequested)
        {
            return DeliveryResult.Transient(ex.GetType().Name + ": " + ex.Message);
        }
    }

    private async Task FinishAsync(string instance, MessageRecord message, DeliveryResult result, CancellationToken stop)
    {
        if (stop.IsCancellationRequested && result.Outcome != DeliveryOutcome.Sent)
        {
            // Nobody has it: it is tried again when its claim ends, by a node that has the time for what follows a failure.
            return;
        }

        using var noting = new OutlastingToken(NoteAfterStop, time, stop);
        var ct = noting.Token;
        var attempts = message.Attempts + 1;
        var isSummary = message.Kind == NotificationKind.AlarmSummary.Value;
        var now = time.GetUtcNow();

        // Somebody on duty whose message finds no room in a quota, or no modem, is told over another channel at once, as for Critical.
        var priority = message.OnDuty && result.Error is NotificationErrors.QuotaExceeded or NotificationErrors.ModemNotReady ? NotificationPriority.Critical : (NotificationPriority)message.Priority;
        var fallbackChannels = message.FallbackChannels is { } f ? NotificationsJson.Deserialize<List<ChannelKind>>(f) ?? [] : [];
        var decision = policy.Decide(result.Outcome, attempts, priority, fallbackChannels.Count > 0, now,
            message.Kind != NotificationKind.LicenceTest.Value && new NotificationKind(message.Kind).IsLicence ? message.CreatedAt + RetryPolicy.LicencePatience : null);
        var recorded = await outbox.CompleteAsync(message.Id, message.ClaimedUntil, decision.Status, attempts, decision.NextAttemptAt,
            result.ProviderMessageId ?? message.ProviderMessageId, result.Error, now, ct, isSummary).ConfigureAwait(false);
        var label = ((ChannelKind)message.Channel).ToString().ToLowerInvariant();
        metrics.Outcome(label, result.Outcome.ToString().ToLowerInvariant());
        if (!recorded)
        {
            return; // Another worker has the message: what becomes of it is its business.
        }

        message.Error = result.Error;
        switch (decision.Status)
        {
            case MessageStatus.Sent:
                NotificationsLog.Sent(logger, message.Id, instance);
                metrics.Latency(label, now - message.CreatedAt);
                await timeline.PostAsync(message, MessageStatus.Sent, ct).ConfigureAwait(false);
                break;
            case MessageStatus.DeadLetter:
                NotificationsLog.Failed(logger, message.Id, instance, result.Outcome.ToString(), result.Error, attempts);
                NotificationsLog.DeadLettered(logger, message.Id);
                await timeline.PostAsync(message, MessageStatus.DeadLetter, ct).ConfigureAwait(false);
                break;
            case MessageStatus.Failed:
                NotificationsLog.Failed(logger, message.Id, instance, result.Outcome.ToString(), result.Error, attempts);
                await timeline.PostAsync(message, MessageStatus.Failed, ct).ConfigureAwait(false);
                break;
            default:
                NotificationsLog.Failed(logger, message.Id, instance, result.Outcome.ToString(), result.Error, attempts);
                break;
        }

        if (decision.FallBack)
        {
            await fallback.FallBackAsync(message, fallbackChannels, ct).ConfigureAwait(false);
        }

        if (decision.Status != MessageStatus.Queued)
        {
            await failures.FollowAsync(message, decision.Status, result.Error, now, ct).ConfigureAwait(false);
        }
    }

    /// <summary>A message as a channel gets it.</summary>
    internal static ChannelMessage ToChannelMessage(MessageRecord m) => new(
        m.Id, m.Address, m.RecipientLabel, m.Subject, m.Body, m.TextBody, m.Culture, (NotificationPriority)m.Priority,
        m.AlarmId is { } a ? AlarmId.From(a) : null,
        m.Attachments is { } json ? [.. (NotificationsJson.Deserialize<List<Guid>>(json) ?? []).Select(FileId.From)] : null,
        new NotificationKind(m.Kind), m.CreatedAt);
}
