using System.Text.Json;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Alarms.Internal.Actions;

/// <summary>The device a <c>Command</c> action targets (spec ALM §14).</summary>
internal abstract record CommandActionTarget
{
    private CommandActionTarget()
    {
    }

    /// <summary>The source device of the alarm (<c>"source"</c>).</summary>
    internal sealed record Source : CommandActionTarget;

    /// <summary>One device (<c>{ "deviceId": … }</c>).</summary>
    /// <param name="Id">The device.</param>
    internal sealed record Device(DeviceId Id) : CommandActionTarget;

    /// <summary>The devices a selector matches (<c>{ "selector": { "types", "categories", "locationsSubtree", "servers", "tagsAll", "tagsAny" } }</c>).</summary>
    /// <param name="Query">The query.</param>
    internal sealed record Selector(DeviceQuery Query) : CommandActionTarget;
}

/// <summary>The parameters of a <c>Command</c> action.</summary>
/// <param name="Target">The target.</param>
/// <param name="Command">The command.</param>
/// <param name="Arguments">The arguments (an object; empty when absent).</param>
internal sealed record CommandActionParameters(CommandActionTarget Target, CommandPath Command, JsonElement Arguments);

/// <summary>The parameters of a <c>Popup</c> action: the user groups and workstations to show it to (none: everyone who sees the alarm).</summary>
/// <param name="UserGroups">The user groups.</param>
/// <param name="Workstations">The workstations.</param>
internal sealed record PopupActionParameters(IReadOnlyList<UserGroupId> UserGroups, IReadOnlyList<WorkstationId> Workstations);

/// <summary>The parameters of a <c>Snapshot</c> or <c>Bookmark</c> action.</summary>
/// <param name="Cameras">The cameras; <see langword="null"/> for those linked to the source of the alarm.</param>
/// <param name="Text">The text of the bookmark.</param>
internal sealed record VideoActionParameters(IReadOnlyList<DeviceId>? Cameras, string? Text);

/// <summary>The parameters of an <c>Automation</c> action.</summary>
/// <param name="Automation">The automation.</param>
/// <param name="Parameters">What it is given.</param>
internal sealed record AutomationActionParameters(AutomationId Automation, JsonElement? Parameters);

/// <summary>Reads and checks the parameters of the alarm actions (spec ALM §4.2, §14). A problem is the JSON pointer of the parameter, relative to <c>parameters</c>.</summary>
internal static class AlarmActionParameters
{
    /// <summary>The most cameras an action names.</summary>
    public const int MaxCameras = 32;

    /// <summary>The longest text of a bookmark.</summary>
    public const int MaxBookmarkText = 500;

    private static readonly JsonElement _noArguments = JsonDocument.Parse("{}").RootElement.Clone();

    /// <summary>Checks the parameters of an action.</summary>
    /// <param name="action">The action.</param>
    /// <returns>The pointer of the invalid parameter, or <see langword="null"/> when valid.</returns>
    public static string? Check(AlarmActionSpec action)
    {
        ArgumentNullException.ThrowIfNull(action);
        return action.Kind switch
        {
            AlarmActionKind.Command => ParseCommand(action.Parameters, out _),
            AlarmActionKind.Popup => ParsePopup(action.Parameters, out _),
            AlarmActionKind.Automation => ParseAutomation(action.Parameters, out _),
            AlarmActionKind.Notify => CheckNotify(action.Parameters),
            AlarmActionKind.Snapshot or AlarmActionKind.Bookmark => ParseVideo(action, out _),
            _ => action.Parameters.ValueKind == JsonValueKind.Object ? null : string.Empty,
        };
    }

    /// <summary>Reads the parameters of a <c>Snapshot</c> or <c>Bookmark</c> action.</summary>
    /// <param name="action">The action.</param>
    /// <param name="value">The parameters read.</param>
    /// <returns>The pointer of the invalid parameter, or <see langword="null"/>.</returns>
    public static string? ParseVideo(AlarmActionSpec action, out VideoActionParameters? value)
    {
        value = null;
        var parameters = action.Parameters;
        if (parameters.ValueKind != JsonValueKind.Object)
        {
            return string.Empty;
        }

        IReadOnlyList<DeviceId>? cameras = null;
        if (!parameters.TryGetProperty("cameras", out var which) || (which.ValueKind == JsonValueKind.String && which.GetString() != "linked"))
        {
            return "/cameras";
        }

        if (which.ValueKind != JsonValueKind.String)
        {
            if (which.ValueKind != JsonValueKind.Array || which.GetArrayLength() is 0 or > MaxCameras || !Guids(parameters, "cameras", out var ids))
            {
                return "/cameras";
            }

            cameras = [.. (ids ?? []).Select(DeviceId.From)];
        }

        string? text = null;
        if (action.Kind == AlarmActionKind.Bookmark)
        {
            text = parameters.TryGetProperty("text", out var given) && given.ValueKind == JsonValueKind.String ? given.GetString()!.Trim() : null;
            if (text is not { Length: > 0 and <= MaxBookmarkText })
            {
                return "/text";
            }
        }

        value = new VideoActionParameters(cameras, text);
        return null;
    }

    /// <summary>Reads the parameters of an <c>Automation</c> action.</summary>
    /// <param name="parameters">The parameters.</param>
    /// <param name="result">What they say.</param>
    /// <returns>The pointer of the invalid parameter, or <see langword="null"/>.</returns>
    public static string? ParseAutomation(JsonElement parameters, out AutomationActionParameters result)
    {
        result = null!;
        if (parameters.ValueKind != JsonValueKind.Object)
        {
            return string.Empty;
        }

        if (!parameters.TryGetProperty("automationId", out var id) || id.ValueKind != JsonValueKind.String || !Guid.TryParse(id.GetString(), out var automation) || automation == Guid.Empty)
        {
            return "/automationId";
        }

        JsonElement? given = parameters.TryGetProperty("parameters", out var values) && values.ValueKind != JsonValueKind.Null ? values : null;
        if (given is { ValueKind: not JsonValueKind.Object })
        {
            return "/parameters";
        }

        result = new AutomationActionParameters(AutomationId.From(automation), given);
        return null;
    }

    /// <summary>
    /// Checks the parameters of a <c>Notify</c> action: NOT leaves out a recipient it cannot read, so one that is wrong would be told to nobody.
    /// Without a recipient the message goes to who subscribed to the alarm.
    /// </summary>
    private static string? CheckNotify(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object)
        {
            return string.Empty;
        }

        if (parameters.TryGetProperty("channels", out var channels) && channels.ValueKind != JsonValueKind.Null
            && (channels.ValueKind != JsonValueKind.Array || channels.EnumerateArray().Any(c => c.ValueKind != JsonValueKind.String)))
        {
            return "/channels";
        }

        if (!parameters.TryGetProperty("recipients", out var recipients) || recipients.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (recipients.ValueKind != JsonValueKind.Array)
        {
            return "/recipients";
        }

        var index = recipients.EnumerateArray().TakeWhile(IsRecipient).Count();
        return index == recipients.GetArrayLength() ? null : $"/recipients/{index}";
    }

    private static bool IsRecipient(JsonElement recipient)
    {
        if (recipient.ValueKind != JsonValueKind.Object || recipient.EnumerateObject().Take(2).ToList() is not [var only])
        {
            return false;
        }

        return only.Name switch
        {
            "user" or "group" or "contact" or "roster" => only.Value.ValueKind == JsonValueKind.String && Guid.TryParse(only.Value.GetString(), out var id) && id != Guid.Empty,
            "address" => only.Value.ValueKind == JsonValueKind.Object && Text(only.Value, "channel") && Text(only.Value, "value"),
            _ => false,
        };

        static bool Text(JsonElement value, string name) => value.TryGetProperty(name, out var text) && text.ValueKind == JsonValueKind.String && text.GetString()!.Length > 0;
    }

    /// <summary>Reads the parameters of a <c>Command</c> action.</summary>
    /// <param name="parameters">The parameters.</param>
    /// <param name="value">The parameters read.</param>
    /// <returns>The pointer of the invalid parameter, or <see langword="null"/>.</returns>
    public static string? ParseCommand(JsonElement parameters, out CommandActionParameters? value)
    {
        value = null;
        if (parameters.ValueKind != JsonValueKind.Object)
        {
            return string.Empty;
        }

        if (!parameters.TryGetProperty("command", out var command) || command.ValueKind != JsonValueKind.String
            || !CommandPath.Parse(command.GetString()).TryGetValue(out var path, out _))
        {
            return "/command";
        }

        var arguments = _noArguments;
        if (parameters.TryGetProperty("arguments", out var args) && args.ValueKind != JsonValueKind.Null)
        {
            if (args.ValueKind != JsonValueKind.Object)
            {
                return "/arguments";
            }

            arguments = args.Clone();
        }

        if (!parameters.TryGetProperty("target", out var target))
        {
            return "/target";
        }

        CommandActionTarget? parsed = null;
        string? problem = null;
        if (target.ValueKind == JsonValueKind.String && target.GetString() == "source")
        {
            parsed = new CommandActionTarget.Source();
        }
        else if (target.ValueKind == JsonValueKind.Object && target.TryGetProperty("deviceId", out var device))
        {
            parsed = device.ValueKind == JsonValueKind.String && Guid.TryParse(device.GetString(), out var id) && id != Guid.Empty
                ? new CommandActionTarget.Device(DeviceId.From(id))
                : null;
            problem = parsed is null ? "/target/deviceId" : null;
        }
        else if (target.ValueKind == JsonValueKind.Object && target.TryGetProperty("selector", out var selector))
        {
            problem = ParseSelector(selector, out var query);
            parsed = query is null ? null : new CommandActionTarget.Selector(query);
        }

        if (parsed is null)
        {
            return problem ?? "/target";
        }

        value = new CommandActionParameters(parsed, path, arguments);
        return null;
    }

    /// <summary>Reads the parameters of a <c>Popup</c> action.</summary>
    /// <param name="parameters">The parameters.</param>
    /// <param name="value">The parameters read.</param>
    /// <returns>The pointer of the invalid parameter, or <see langword="null"/>.</returns>
    public static string? ParsePopup(JsonElement parameters, out PopupActionParameters? value)
    {
        value = null;
        if (parameters.ValueKind != JsonValueKind.Object)
        {
            return string.Empty;
        }

        if (!Guids(parameters, "userGroups", out var groups))
        {
            return "/userGroups";
        }

        if (!Guids(parameters, "workstations", out var workstations))
        {
            return "/workstations";
        }

        value = new PopupActionParameters([.. (groups ?? []).Select(UserGroupId.From)], [.. (workstations ?? []).Select(WorkstationId.From)]);
        return null;
    }

    private static string? ParseSelector(JsonElement selector, out DeviceQuery? query)
    {
        query = null;
        if (selector.ValueKind != JsonValueKind.Object)
        {
            return "/target/selector";
        }

        List<TypeId>? types = null;
        if (selector.TryGetProperty("types", out var t))
        {
            if (t.ValueKind != JsonValueKind.Array || t.EnumerateArray().Any(e => e.ValueKind != JsonValueKind.String || !TypeId.Parse(e.GetString()).IsSuccess))
            {
                return "/target/selector/types";
            }

            types = [.. t.EnumerateArray().Select(e => TypeId.Parse(e.GetString()).Value)];
        }

        List<Category>? categories = null;
        if (selector.TryGetProperty("categories", out var c))
        {
            if (c.ValueKind != JsonValueKind.Array
                || c.EnumerateArray().Any(e => e.ValueKind != JsonValueKind.String || !Enum.TryParse<Category>(e.GetString(), ignoreCase: true, out _)))
            {
                return "/target/selector/categories";
            }

            categories = [.. c.EnumerateArray().Select(e => Enum.Parse<Category>(e.GetString()!, ignoreCase: true))];
        }

        if (!Guids(selector, "locationsSubtree", out var locations))
        {
            return "/target/selector/locationsSubtree";
        }

        if (!Guids(selector, "servers", out var servers))
        {
            return "/target/selector/servers";
        }

        if (!Guids(selector, "tagsAll", out var tagsAll))
        {
            return "/target/selector/tagsAll";
        }

        if (!Guids(selector, "tagsAny", out var tagsAny))
        {
            return "/target/selector/tagsAny";
        }

        if (types is null && categories is null && locations is null && servers is null && tagsAll is null && tagsAny is null)
        {
            return "/target/selector";
        }

        query = new DeviceQuery(
            Servers: servers?.Select(ServerId.From).ToList(), LocationsSubtree: locations?.Select(LocationId.From).ToList(), Types: types, Categories: categories,
            TagsAll: tagsAll?.Select(TagId.From).ToList(), TagsAny: tagsAny?.Select(TagId.From).ToList(), Enabled: true);
        return null;
    }

    private static bool Guids(JsonElement parent, string name, out List<Guid>? values)
    {
        values = null;
        if (!parent.TryGetProperty(name, out var array) || array.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (array.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        values = [];
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || !Guid.TryParse(item.GetString(), out var id) || id == Guid.Empty)
            {
                return false;
            }

            values.Add(id);
        }

        return true;
    }
}
