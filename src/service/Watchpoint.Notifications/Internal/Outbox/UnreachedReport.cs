using Microsoft.Extensions.Logging;
using Watchpoint.Events.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Notifications.Internal.Outbox;

/// <summary>
/// Tells that a message about an alarm reached nobody (spec NOT §7): a line on the timeline of the alarm, always, and the system event
/// <c>notifications.nobodyReached</c>, at most one every ten minutes per node with the number of messages since the last one. So a flood of
/// alarms does not become a flood of events, and an alarm rule on the event cannot call itself again and again. The health item reads the
/// requests themselves. Never throws.
/// </summary>
internal sealed class UnreachedReport(AlarmTimeline timeline, ISystemEventPublisher? events, TimeProvider time, ILogger<UnreachedReport> logger)
{
    public const string EventKind = "notifications.nobodyReached";

    /// <summary>Nobody to notify: an empty group or roster, or nobody who may see the alarm.</summary>
    public const string NoRecipient = "noRecipient";

    /// <summary>There are recipients, but none has a usable address for the channels asked for.</summary>
    public const string NoAddress = "noAddress";

    /// <summary>The site has no channel that could send it.</summary>
    public const string NoChannel = "noChannel";

    /// <summary>Every message failed for good.</summary>
    public const string NotDelivered = "notDelivered";

    public static readonly TimeSpan EventEvery = TimeSpan.FromMinutes(10);

    public static readonly SystemEventDefinition Definition =
        SystemEventDefinition.Create(EventKind, Severity.Fault, [], ("alarmId", "string"), ("reason", "string"), ("count", "integer"));

    private readonly Lock _lock = new();
    private DateTimeOffset? _lastEvent;
    private int _since;

    public async Task PostAsync(AlarmId alarm, DeviceId? device, string reason, CancellationToken ct)
    {
        NotificationsLog.NobodyReached(logger, alarm.Value, reason);
        await timeline.PostUnreachedAsync(alarm, device, reason, ct).ConfigureAwait(false);
        int count;
        lock (_lock)
        {
            _since++;
            var now = time.GetUtcNow();
            if (events is null || now - _lastEvent < EventEvery)
            {
                return;
            }

            (_lastEvent, count, _since) = (now, _since, 0);
        }

        try
        {
            await events.PublishAsync(EventKind, new Dictionary<string, WpValue>
            {
                ["alarmId"] = WpValue.String(alarm.Value.ToString()),
                ["reason"] = WpValue.String(reason),
                ["count"] = WpValue.Int(count),
            }, null, RecordOrigin.System, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            NotificationsLog.HookFailed(logger, ex, EventKind);
        }
    }
}
