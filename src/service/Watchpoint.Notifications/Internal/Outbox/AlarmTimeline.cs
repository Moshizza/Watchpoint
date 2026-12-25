using Microsoft.Extensions.Logging;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Internal.Storage;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Notifications.Internal.Outbox;

/// <summary>
/// Posts the delivery status of alarm notifications into the alarm timeline (spec NOT §7): records <c>alarm.notificationStatus</c>
/// (<c>sent</c>, <c>delivered</c>, <c>failed</c>, <c>held</c>, <c>nobodyReached</c>) appended to the partition of the alarm's source device, or to the system stream for
/// system alarms. HIS stores them in the alarm timeline; ALM ignores them. Never throws: a failed write is logged.
/// </summary>
internal sealed class AlarmTimeline(IEventLogWriter? writer, ILogRecordTypeRegistry? registry, TimeProvider time, ILogger<AlarmTimeline> logger)
{
    public Task PostAsync(MessageRecord message, MessageStatus status, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        return PostManyAsync([message], status, message.Error, ct);
    }

    /// <summary>Posts the same status for several messages: those of a summary.</summary>
    /// <param name="messages">The messages; those without an alarm are left out.</param>
    /// <param name="status">The status.</param>
    /// <param name="error">Why, for a message that failed or waits.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public async Task PostManyAsync(IReadOnlyList<MessageRecord> messages, MessageStatus status, string? error, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (writer is null || registry is null || status is not (MessageStatus.Sent or MessageStatus.Delivered or MessageStatus.Failed or MessageStatus.DeadLetter or MessageStatus.Held))
        {
            return;
        }

        var said = status is MessageStatus.DeadLetter ? "failed" : status.ToString().ToLowerInvariant();
        var why = status is MessageStatus.Sent or MessageStatus.Delivered ? null : error;
        var ofDevices = new List<LogEnvelope>();
        foreach (var message in messages)
        {
            if (message.AlarmId is not { } alarm)
            {
                continue;
            }

            var body = new AlarmNotificationStatusBody(alarm, message.RecipientLabel, ((ChannelKind)message.Channel).ToString().ToLowerInvariant(), said, why);
            if (message.DeviceId is { } device)
            {
                ofDevices.Add(Envelope(body, DeviceId.From(device), registry));
            }
            else
            {
                await AppendAsync(body, null, writer, registry, ct).ConfigureAwait(false);
            }
        }

        if (ofDevices.Count > 0)
        {
            try
            {
                await writer.AppendAsync(ofDevices, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                NotificationsLog.TimelineFailed(logger, ex, messages[0].AlarmId ?? Guid.Empty);
            }
        }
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
        var envelope = Envelope(body, device, registry);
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

    private LogEnvelope Envelope(AlarmNotificationStatusBody body, DeviceId? device, ILogRecordTypeRegistry registry) =>
        new(Guid.CreateVersion7(), HistoryRecordKinds.AlarmNotificationStatus, time.GetUtcNow(), null,
            device is { } dev ? Partitioning.Of(dev) : 0, device, null, RecordOrigin.System, new RecordCorrelation(Alarm: AlarmId.From(body.AlarmId)),
            registry.SerializeBody(HistoryRecordKinds.AlarmNotificationStatus, body));
}
