using Watchpoint.Kernel.Ids;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Internal.Storage;

namespace Watchpoint.Notifications.Internal.Outbox;

/// <summary>What follows when a message about an alarm is finished: the alarms of a summary are told, and after a failure the next call of a roster is made or it is said that nobody was reached.</summary>
internal sealed class FinalFailures(OutboxStore outbox, AlarmTimeline timeline, UnreachedReport unreached)
{
    /// <summary>Follows up a message that was sent or that failed for good.</summary>
    public async Task FollowAsync(MessageRecord message, MessageStatus status, string? error, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);

        // A summary has no alarm of its own: what is said, is said of the messages it stands for.
        IReadOnlyList<MessageRecord> about = [message];
        if (message.Kind == NotificationKind.AlarmSummary.Value)
        {
            about = await outbox.SummarisedAsync(message.Id, ct).ConfigureAwait(false);
            await timeline.PostManyAsync(about, status, error, ct).ConfigureAwait(false);
        }

        if (status is not (MessageStatus.Failed or MessageStatus.DeadLetter) || !new NotificationKind(message.Kind).IsAlarm)
        {
            return;
        }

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
