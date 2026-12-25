using System.Globalization;
using System.Text.Json;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Maintenance.Contracts;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Internal.Outbox;
using Watchpoint.Notifications.Internal.Rosters;
using Watchpoint.Notifications.Internal.Routing;
using Watchpoint.Notifications.Internal.Storage;

namespace Watchpoint.Notifications.Internal.Adapters;

/// <summary>
/// NOT's implementation of ALM's hook (spec NOT §4, ALM §14.1): a <c>Notify</c> action or an escalation step becomes a request with the id ALM
/// gives it. ALM reads the asking records again until they are stored here, so nothing is kept in memory.
/// </summary>
internal sealed class AlarmNotificationHook(INotificationService notifications, AlarmModel model, OutboxStore outbox, UnreachedReport unreached, TimeProvider time,
    NotificationsReady? ready = null, IMaintenanceStatus? maintenance = null) : IAlarmNotificationHook
{
    /// <inheritdoc />
    public string? PolicyNow(DeviceId? device) => MaintenanceNow.Of(maintenance, device, null) is { } mode ? JsonNamingPolicy.CamelCase.ConvertName(mode.ToString()) : null;

    /// <inheritdoc />
    public async Task<bool> NotifyAsync(AlarmNotification notification, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(notification);
        await (ready?.WaitAsync(ct) ?? Task.CompletedTask).ConfigureAwait(false);
        try
        {
            var sent = await notifications.SendAsync(ToRequest(notification), ct).ConfigureAwait(false);
            return sent.TryGetValue(out var ticket, out var error) ? !ticket.Duplicate : throw new AlarmNotificationRefusedException(error.Code.Value);
        }
        catch (Exception ex) when (ex is not (AlarmNotificationRefusedException or OperationCanceledException))
        {
            // Is it this message, or the database? The latter throws here too, and the caller waits for it.
            await outbox.ProbeAsync(time.GetUtcNow(), ct).ConfigureAwait(false);
            throw new AlarmNotificationRefusedException("The notification could not be made into messages.", ex);
        }
    }

    /// <inheritdoc />
    public async Task<bool> SkipAsync(AlarmNotification notification, AlarmNotificationSkip why, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(notification);
        await (ready?.WaitAsync(ct) ?? Task.CompletedTask).ConfigureAwait(false);
        var context = model.Context(notification.Alarm, new NotificationIssuer("Alarms"));
        var record = new RequestRecord
        {
            Id = notification.Id,
            Kind = KindOf(notification).Value,
            Model = "{}",
            Priority = (short)PriorityMap.FromAlarm(notification.Alarm.Priority),
            Context = NotificationsJson.Serialize(context),
            CreatedAt = time.GetUtcNow(),
            Unreached = why == AlarmNotificationSkip.Impossible ? UnreachedReport.NotDelivered : null,
        };
        Exception? refused = null;
        try
        {
            if (!await outbox.EnqueueAsync(record, [], ct).ConfigureAwait(false))
            {
                return false;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Not even this can be stored. When the database is the reason, this throws and the caller waits.
            await outbox.ProbeAsync(time.GetUtcNow(), ct).ConfigureAwait(false);
            refused = ex;
        }

        if (record.Unreached is { } reason)
        {
            await unreached.PostAsync(notification.Alarm.Id, notification.Alarm.Source.Device, reason, ct).ConfigureAwait(false);
        }

        return refused is null ? true : throw new AlarmNotificationRefusedException("The notification could not even be noted as given up.", refused);
    }

    /// <summary>Builds the request of an ALM notification.</summary>
    public NotificationRequest ToRequest(AlarmNotification notification)
    {
        ArgumentNullException.ThrowIfNull(notification);
        var alarm = notification.Alarm;
        var data = model.Build(alarm);
        var kind = KindOf(notification);
        data["alarm"]!["changedAt"] = notification.At.ToString("O", CultureInfo.InvariantCulture);
        if (notification.Late)
        {
            data["alarm"]!["since"] = notification.At.ToString("O", CultureInfo.InvariantCulture);
        }

        if (kind == NotificationKind.AlarmEscalated)
        {
            data["escalation"] = new System.Text.Json.Nodes.JsonObject { ["level"] = alarm.EscalationLevel };
        }

        // Without a recipient it still goes to the router: subscribers may want it, and otherwise the alarm says that nobody was reached.
        var recipients = notification.UserGroups.Select(g => (RecipientRef)new RecipientRef.Group(g)).ToList();
        IReadOnlyList<ChannelKind>? channels = null;
        string? template = null;
        if (notification.Parameters is { ValueKind: JsonValueKind.Object } parameters)
        {
            recipients.AddRange(ParseRecipients(parameters));
            channels = ParseChannels(parameters);
            template = parameters.TryGetProperty("template", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        }

        return new NotificationRequest(kind, recipients, channels, template, NotificationsJson.Element(data), PriorityMap.FromAlarm(alarm.Priority),
            model.Context(alarm, new NotificationIssuer("Alarms")), Id: notification.Id,
            Maintenance: new MaintenanceAtCause(Enum.TryParse<MaintenanceNotificationMode>(notification.Policy, ignoreCase: true, out var mode) ? mode : null));
    }

    private static NotificationKind KindOf(AlarmNotification notification) =>
        notification.Parameters is { ValueKind: JsonValueKind.Object } parameters && parameters.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String
        && new NotificationKind(k.GetString()!) is { IsValid: true, IsAlarm: true } custom
            ? custom
            : notification.On switch
            {
                AlarmActionOn.Acknowledged => NotificationKind.AlarmAcknowledged,
                AlarmActionOn.Resolved => NotificationKind.AlarmResolved,
                AlarmActionOn.Closed => NotificationKind.AlarmClosed,
                AlarmActionOn.Escalated => NotificationKind.AlarmEscalated,
                _ => NotificationKind.AlarmRaised,
            };

    /// <summary>
    /// The recipients of action parameters: <c>[{ "user": id } | { "group": id } | { "contact": id } | { "roster": id } |
    /// { "address": { "channel": "email", "value": "…" } }]</c>.
    /// </summary>
    internal static IEnumerable<RecipientRef> ParseRecipients(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("recipients", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (Id(item, "user") is { } user)
            {
                yield return new RecipientRef.User(UserId.From(user));
            }
            else if (Id(item, "group") is { } group)
            {
                yield return new RecipientRef.Group(UserGroupId.From(group));
            }
            else if (Id(item, "contact") is { } contact)
            {
                yield return new RecipientRef.Contact(new ContactId(contact));
            }
            else if (Id(item, "roster") is { } roster)
            {
                yield return new RecipientRef.Roster(new RosterId(roster), Step(item));
            }
            else if (item.TryGetProperty("address", out var address) && address.ValueKind == JsonValueKind.Object
                     && address.TryGetProperty("channel", out var c) && Channel(c.GetString()) is { } channel
                     && address.TryGetProperty("value", out var v) && v.GetString() is { Length: > 0 } value)
            {
                yield return new RecipientRef.Address(channel, value);
            }
        }
    }

    internal static IReadOnlyList<ChannelKind>? ParseChannels(JsonElement parameters) =>
        parameters.TryGetProperty("channels", out var list) && list.ValueKind == JsonValueKind.Array && list.GetArrayLength() > 0
            ? [.. list.EnumerateArray().Select(c => Channel(c.GetString())).OfType<ChannelKind>()]
            : null;

    internal static ChannelKind? Channel(string? name) => Enum.TryParse<ChannelKind>(name, ignoreCase: true, out var c) && Enum.IsDefined(c) ? c : null;

    /// <summary>The time between two calls of a roster (<c>"step": "00:05:00"</c>), between one minute and four hours; <c>true</c> is five minutes.</summary>
    private static TimeSpan? Step(JsonElement item)
    {
        if (!item.TryGetProperty("step", out var value))
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.True || (value.ValueKind == JsonValueKind.String && !TimeSpan.TryParse(value.GetString(), CultureInfo.InvariantCulture, out _))
            ? RosterCalls.DefaultStep
            : value.ValueKind == JsonValueKind.String
                ? TimeSpan.FromTicks(Math.Clamp(TimeSpan.Parse(value.GetString()!, CultureInfo.InvariantCulture).Ticks, RosterCalls.MinStep.Ticks, RosterCalls.MaxStep.Ticks))
                : null;
    }

    private static Guid? Id(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && Guid.TryParse(value.GetString(), out var id) && id != Guid.Empty ? id : null;
}
