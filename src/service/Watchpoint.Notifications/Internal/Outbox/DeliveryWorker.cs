using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Ids;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Channels;
using Watchpoint.Notifications.Internal.Channels;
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
    UnreachedReport unreached,
    NotificationsMetrics metrics,
    Microsoft.Extensions.Options.IOptions<NotificationsOptions> options,
    TimeProvider time,
    ILogger<DeliveryWorker> logger)
{
    /// <summary>Claims and delivers one batch of an instance.</summary>
    /// <returns>The number of messages processed.</returns>
    public async Task<int> RunOnceAsync(string instance, CancellationToken ct)
    {
        // First the messages that waited: they are older, and what room there is belongs to them.
        var queued = await summaries.RunOnceAsync(instance, ct).ConfigureAwait(false);
        var batch = await outbox.ClaimAsync(instance, time.GetUtcNow(), options.Value.BatchSize, options.Value.ClaimLease, ct).ConfigureAwait(false);
        foreach (var message in batch)
        {
            if (await outbox.RenewAsync(message.Id, message.ClaimedUntil, time.GetUtcNow(), options.Value.ClaimLease, ct).ConfigureAwait(false) is { } claim)
            {
                message.ClaimedUntil = claim;
                switch (await gate.AdmitAsync(message, ct).ConfigureAwait(false))
                {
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

        return queued + batch.Count;
    }

    private async Task<DeliveryResult> SendAsync(string instance, MessageRecord message, CancellationToken ct)
    {
        using var lease = await channels.LeaseAsync(instance, ct).ConfigureAwait(false);
        if (lease is null)
        {
            return DeliveryResult.Permanent(NotificationErrors.ChannelUnavailable);
        }

        try
        {
            return await lease.Channel.SendAsync(ToChannelMessage(message), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return DeliveryResult.Transient(ex.GetType().Name + ": " + ex.Message);
        }
    }

    private async Task FinishAsync(string instance, MessageRecord message, DeliveryResult result, CancellationToken ct)
    {
        var attempts = message.Attempts + 1;
        var isSummary = message.Kind == NotificationKind.AlarmSummary.Value;
        var now = time.GetUtcNow();

        // Somebody on duty whose message finds no room in a quota is told over another channel at once, as for Critical.
        var priority = message.OnDuty && result.Error == NotificationErrors.QuotaExceeded ? NotificationPriority.Critical : (NotificationPriority)message.Priority;
        var fallbackChannels = message.FallbackChannels is { } f ? NotificationsJson.Deserialize<List<ChannelKind>>(f) ?? [] : [];
        var decision = policy.Decide(result.Outcome, attempts, priority, fallbackChannels.Count > 0, now);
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

        // A summary has no alarm of its own: what is said, is said of the messages it stands for.
        IReadOnlyList<MessageRecord> about = [message];
        if (isSummary && decision.Status != MessageStatus.Queued)
        {
            about = await outbox.SummarisedAsync(message.Id, ct).ConfigureAwait(false);
            await timeline.PostManyAsync(about, decision.Status, result.Error, ct).ConfigureAwait(false);
        }

        if (decision.Status is MessageStatus.Failed or MessageStatus.DeadLetter && new NotificationKind(message.Kind).IsAlarm)
        {
            foreach (var one in about)
            {
                if (one.AlarmId is { } alarm && !await outbox.CallNextAsync(one.RequestId, now, ct).ConfigureAwait(false)
                    && await outbox.MarkUnreachedAsync(one.RequestId, UnreachedReport.NotDelivered, ct).ConfigureAwait(false))
                {
                    await unreached.PostAsync(AlarmId.From(alarm), one.DeviceId is { } d ? DeviceId.From(d) : null, UnreachedReport.NotDelivered, ct).ConfigureAwait(false);
                }
            }
        }
    }

    private static ChannelMessage ToChannelMessage(MessageRecord m) => new(
        m.Id, m.Address, m.RecipientLabel, m.Subject, m.Body, m.TextBody, m.Culture, (NotificationPriority)m.Priority,
        m.AlarmId is { } a ? AlarmId.From(a) : null,
        m.Attachments is { } json ? [.. (NotificationsJson.Deserialize<List<Guid>>(json) ?? []).Select(FileId.From)] : null);
}
