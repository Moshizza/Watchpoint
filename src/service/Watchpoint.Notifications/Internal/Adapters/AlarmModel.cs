using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Internal.Routing;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Notifications.Internal.Adapters;

/// <summary>The placeholder model of an alarm (<c>schemas/notification-models/alarm.*.json</c>) and the context of its notification.</summary>
internal sealed class AlarmModel(IRegistryReader? registry)
{
    public JsonObject Build(Alarm alarm)
    {
        ArgumentNullException.ThrowIfNull(alarm);
        var title = alarm.Title.Args.TryGetValue("name", out var name) && name is not null ? Convert.ToString(name, CultureInfo.InvariantCulture)! : alarm.RuleKey;
        var source = new JsonObject { ["name"] = "System", ["locationPath"] = string.Empty };
        if (alarm.Source.Device is { } id && registry?.GetDevice(id).TryGetValue(out var device, out _) == true)
        {
            source["name"] = device.DisplayName?.Default ?? device.VendorName;
            source["deviceId"] = id.Value.ToString();
            source["locationPath"] = LocationPath(device.LocationId);
        }

        var fields = new JsonObject
        {
            ["id"] = alarm.Id.Value.ToString(),
            ["title"] = title,
            ["ruleKey"] = alarm.RuleKey,
            ["priority"] = alarm.Priority,
            ["priorityBand"] = PriorityMap.Band(alarm.Priority),
            ["state"] = JsonNamingPolicy.CamelCase.ConvertName(alarm.State.ToString()),
            ["raisedAt"] = alarm.RaisedAt.ToString("O", CultureInfo.InvariantCulture),
            ["changedAt"] = (alarm.ClosedAt ?? alarm.ResolvedAt ?? alarm.AcknowledgedAt ?? alarm.RaisedAt).ToString("O", CultureInfo.InvariantCulture),
            ["count"] = alarm.Count,
            ["escalationLevel"] = alarm.EscalationLevel,
            ["report"] = alarm.Report,
            ["procedure"] = new JsonArray(),
        };
        if (alarm.Owner?.User is { } user)
        {
            fields[RecipientNames.OwnerUserId] = user.Value;
        }
        else if (alarm.Owner?.Group is { } group)
        {
            fields[RecipientNames.OwnerGroupId] = group.Value;
        }

        return new JsonObject { ["alarm"] = fields, ["source"] = source };
    }

    public NotificationContext Context(Alarm alarm, NotificationIssuer issuer)
    {
        ArgumentNullException.ThrowIfNull(alarm);
        Watchpoint.Kernel.Ids.LocationId? location = null;
        string? type = null;
        if (alarm.Source.Device is { } id && registry?.GetDevice(id).TryGetValue(out var device, out _) == true)
        {
            location = device.LocationId;
            type = device.Type.Id.Value;
        }

        return new NotificationContext(Guid.CreateVersion7(), issuer, alarm.Id, alarm.Source.Device, location, alarm.Partition, alarm.Priority, alarm.RuleKey, type);
    }

    private string LocationPath(Watchpoint.Kernel.Ids.LocationId location)
    {
        if (registry is null || !registry.GetLocation(location).TryGetValue(out var own, out _))
        {
            return string.Empty;
        }

        return string.Join(" / ", registry.GetAncestors(location).Append(own).Select(l => l.Name.Default));
    }
}
