using Microsoft.Extensions.Logging;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Internal.Storage;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Notifications.Internal.Outbox;

/// <summary>
/// Posts the delivery status of alarm notifications into the alarm timeline (spec NOT §7): records <c>alarm.notificationStatus</c>
/// (<c>sent</c>, <c>delivered</c>, <c>failed</c>, <c>nobodyReached</c>) appended to the partition of the alarm's source device, or to the system stream for
/// system alarms. HIS stores them in the alarm timeline; ALM ignores them. Never throws: a failed write is logged.
/// </summary>
internal sealed class AlarmTimeline(IEventLogWriter? writer, ILogRecordTypeRegistry? registry, TimeProvider time, ILogger<AlarmTimeline> logger)
{
    public async Task PostAsync(MessageRecord message, MessageStatus status, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (writer is null || registry is null || message.AlarmId is not { } alarm || status is not (MessageStatus.Sent or MessageStatus.Delivered or MessageStatus.Failed or MessageStatus.DeadLetter))
        {
            return;
        }

        var body = new AlarmNotificationStatusBody(alarm, message.RecipientLabel, ((ChannelKind)message.Channel).ToString().ToLowerInvariant(),
            status is MessageStatus.DeadLetter ? "failed" : status.ToString().ToLowerInvariant(), status is MessageStatus.Failed or MessageStatus.DeadLetter ? message.Error : null);
        await AppendAsync(body, message.DeviceId is { } d ? DeviceId.From(d) : null, writer, registry, ct).ConfigureAwait(false);
    }

    /// <summary>Posts that a message about an alarm reached nobody.</summary>
    /// <param name="alarm">The alarm.</param>
    /// <param name="device">Its device.</param>
    /// <param name="reason">Why (<see cref="UnreachedReport"/>).</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public Task PostUnreachedAsync(AlarmId alarm, DeviceId? device, string reason, CancellationToken ct) => writer is null || registry is null
        ? Task.CompletedTask
        : AppendAsync(new AlarmNotificationStatusBody(alarm.Value, string.Empty, string.Empty, "nobodyReached", reason), device, writer, registry, ct);

    private async Task AppendAsync(AlarmNotificationStatusBody body, DeviceId? device, IEventLogWriter writer, ILogRecordTypeRegistry registry, CancellationToken ct)
    {
        var envelope = new LogEnvelope(Guid.CreateVersion7(), HistoryRecordKinds.AlarmNotificationStatus, time.GetUtcNow(), null,
            device is { } dev ? Partitioning.Of(dev) : 0, device, null, RecordOrigin.System, new RecordCorrelation(Alarm: AlarmId.From(body.AlarmId)),
            registry.SerializeBody(HistoryRecordKinds.AlarmNotificationStatus, body));
        try
        {
            if (device is null)
            {
                await writer.AppendGlobalAsync(LogStream.Sys, envelope, ct).ConfigureAwait(false);
            }
            else
            {
                await writer.AppendAsync([envelope], ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            NotificationsLog.TimelineFailed(logger, ex, body.AlarmId);
        }
    }
}
