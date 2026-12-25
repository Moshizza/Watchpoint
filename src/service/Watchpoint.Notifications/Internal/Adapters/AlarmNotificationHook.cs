using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Internal.Routing;

namespace Watchpoint.Notifications.Internal.Adapters;

/// <summary>
/// The ALM hook (spec NOT §2, ALM §11, §14): <c>Notify</c> actions (parameters <c>{ channels, recipients, template }</c>) and escalation steps
/// (their user groups) become notification requests with the alarm model. <see cref="Notify"/> runs on the alarm's partition: it only queues;
/// a background loop routes.
/// </summary>
internal sealed class AlarmNotificationHook(INotificationService notifications, AlarmModel model, ILogger<AlarmNotificationHook> logger) : BackgroundService, IAlarmNotificationHook
{
    private readonly System.Threading.Channels.Channel<AlarmNotification> _queue = System.Threading.Channels.Channel.CreateBounded<AlarmNotification>(new System.Threading.Channels.BoundedChannelOptions(10_000)
    {
        FullMode = System.Threading.Channels.BoundedChannelFullMode.DropOldest,
        SingleReader = true,
    });

    /// <inheritdoc />
    public void Notify(AlarmNotification notification)
    {
        if (notification is not null)
        {
            _queue.Writer.TryWrite(notification);
        }
    }

    /// <summary>Builds the request of an ALM notification.</summary>
    public NotificationRequest? ToRequest(AlarmNotification notification)
    {
        ArgumentNullException.ThrowIfNull(notification);
        var alarm = notification.Alarm;
        var data = model.Build(alarm);
        var kind = notification.Reason == "escalated" ? NotificationKind.AlarmEscalated : KindOf(notification.On);
        var escalated = kind == NotificationKind.AlarmEscalated;
        if (notification.At is { } changed)
        {
            data["alarm"]!["changedAt"] = changed.ToString("O", CultureInfo.InvariantCulture);
        }

        if (escalated)
        {
            data["escalation"] = new System.Text.Json.Nodes.JsonObject { ["level"] = notification.EscalationLevel ?? alarm.EscalationLevel };
        }

        var recipients = notification.UserGroups.Select(g => (RecipientRef)new RecipientRef.Group(g)).ToList();
        IReadOnlyList<ChannelKind>? channels = null;
        string? template = null;
        if (notification.Parameters is { ValueKind: JsonValueKind.Object } parameters)
        {
            recipients.AddRange(ParseRecipients(parameters));
            channels = ParseChannels(parameters);
            template = parameters.TryGetProperty("template", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            if (parameters.TryGetProperty("kind", out var k) && k.GetString() is { } custom && new NotificationKind(custom) is { IsValid: true, IsAlarm: true } alarmKind)
            {
                kind = alarmKind;
            }
        }

        // An escalation step without groups only raises the level. An action without a recipient still goes to the router: subscribers may
        // want it, and otherwise the alarm says that nobody was reached.
        if (recipients.Count == 0 && notification.Reason == "escalated")
        {
            return null;
        }

        var parametersText = notification.Parameters?.GetRawText() ?? string.Empty;
        // One key per transition: the same action on "raised" and on "resolved" are two messages.
        var key = $"alarm:{alarm.Id.Value}:{notification.Reason}:{notification.On}:{notification.At?.UtcTicks}:{notification.EscalationLevel ?? alarm.EscalationLevel}:"
            + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(parametersText + string.Join(',', notification.UserGroups.Select(g => g.Value)))))[..16];
        return new NotificationRequest(kind, recipients, channels, template, NotificationsJson.Element(data), PriorityMap.FromAlarm(alarm.Priority),
            model.Context(alarm, new NotificationIssuer("Alarms")), DeduplicationKey: key);
    }

    private static NotificationKind KindOf(AlarmActionOn? on) => on switch
    {
        AlarmActionOn.Acknowledged => NotificationKind.AlarmAcknowledged,
        AlarmActionOn.Resolved => NotificationKind.AlarmResolved,
        AlarmActionOn.Closed => NotificationKind.AlarmClosed,
        AlarmActionOn.Escalated => NotificationKind.AlarmEscalated,
        _ => NotificationKind.AlarmRaised,
    };

    /// <summary>Routes one notification (the background loop's step).</summary>
    public async Task ProcessAsync(AlarmNotification notification, CancellationToken ct)
    {
        try
        {
            if (ToRequest(notification) is { } request)
            {
                await notifications.SendAsync(request, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            NotificationsLog.HookFailed(logger, ex, "alarms");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var notification in _queue.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                await ProcessAsync(notification, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // stopping
        }
    }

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
                yield return new RecipientRef.Roster(new RosterId(roster));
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
        parameters.TryGetProperty("channels", out var list) && list.ValueKind == JsonValueKind.Array
            ? [.. list.EnumerateArray().Select(c => Channel(c.GetString())).OfType<ChannelKind>()]
            : null;

    internal static ChannelKind? Channel(string? name) => Enum.TryParse<ChannelKind>(name, ignoreCase: true, out var c) && Enum.IsDefined(c) ? c : null;

    private static Guid? Id(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && Guid.TryParse(value.GetString(), out var id) && id != Guid.Empty ? id : null;
}
