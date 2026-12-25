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
        var batch = await outbox.ClaimAsync(instance, time.GetUtcNow(), options.Value.BatchSize, options.Value.ClaimLease, ct).ConfigureAwait(false);
        foreach (var message in batch)
        {
            if (await outbox.RenewAsync(message.Id, message.ClaimedUntil, time.GetUtcNow(), options.Value.ClaimLease, ct).ConfigureAwait(false) is { } claim)
            {
                message.ClaimedUntil = claim;
                await DeliverAsync(instance, message, ct).ConfigureAwait(false);
            }
        }

        return batch.Count;
    }

    private async Task DeliverAsync(string instance, MessageRecord message, CancellationToken ct)
    {
        using var lease = await channels.LeaseAsync(instance, ct).ConfigureAwait(false);
        var attempts = message.Attempts + 1;
        DeliveryResult result;
        if (lease is null)
        {
            result = DeliveryResult.Permanent(NotificationErrors.ChannelUnavailable);
        }
        else
        {
            try
            {
                result = await lease.Channel.SendAsync(ToChannelMessage(message), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                result = DeliveryResult.Transient(ex.GetType().Name + ": " + ex.Message);
            }
        }

        var now = time.GetUtcNow();
        var priority = (NotificationPriority)message.Priority;
        var fallbackChannels = message.FallbackChannels is { } f ? NotificationsJson.Deserialize<List<ChannelKind>>(f) ?? [] : [];
        var decision = policy.Decide(result.Outcome, attempts, priority, fallbackChannels.Count > 0, now);
        var recorded = await outbox.CompleteAsync(message.Id, message.ClaimedUntil, decision.Status, attempts, decision.NextAttemptAt,
            result.ProviderMessageId ?? message.ProviderMessageId, result.Error, now, ct).ConfigureAwait(false);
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

        if (decision.Status is MessageStatus.Failed or MessageStatus.DeadLetter && message.AlarmId is { } alarm && new NotificationKind(message.Kind).IsAlarm
            && !await outbox.CallNextAsync(message.RequestId, now, ct).ConfigureAwait(false)
            && await outbox.MarkUnreachedAsync(message.RequestId, UnreachedReport.NotDelivered, ct).ConfigureAwait(false))
        {
            await unreached.PostAsync(AlarmId.From(alarm), message.DeviceId is { } d ? DeviceId.From(d) : null, UnreachedReport.NotDelivered, ct).ConfigureAwait(false);
        }
    }

    private static ChannelMessage ToChannelMessage(MessageRecord m) => new(
        m.Id, m.Address, m.RecipientLabel, m.Subject, m.Body, m.TextBody, m.Culture, (NotificationPriority)m.Priority,
        m.AlarmId is { } a ? AlarmId.From(a) : null,
        m.Attachments is { } json ? [.. (NotificationsJson.Deserialize<List<Guid>>(json) ?? []).Select(FileId.From)] : null);
}
