using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Commands.Contracts;
using Watchpoint.Kernel.Json;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Scripting.Contracts;

namespace Watchpoint.Scripting.Internal.Gateway;

/// <summary>A <c>Device</c> of the script API, without its methods.</summary>
internal sealed record ScriptDevice(Guid Id, string Name, string Type, Category Category, Guid Location, IReadOnlyList<string> LocationPath, IReadOnlyList<string> Tags, bool Enabled, bool Maintenance);

/// <summary>A <c>DeviceState</c>.</summary>
internal sealed record ScriptDeviceState(
    Guid Id, OverallState Overall, Connectivity Connectivity, IReadOnlyList<string> Faults, IReadOnlyDictionary<string, ScriptPropertyState> Properties, DateTimeOffset UpdatedAt);

/// <summary>A <c>PropertyState</c>.</summary>
internal sealed record ScriptPropertyState(JsonNode? Value, Quality Quality, DateTimeOffset? Time);

/// <summary>A <c>HistoryPoint</c>.</summary>
internal sealed record ScriptHistoryPoint(DateTimeOffset Time, JsonNode? Value, decimal? Min, decimal? Avg, decimal? Max, int Count);

/// <summary>A <c>ZonedTime</c>.</summary>
internal sealed record ScriptZonedTime(string Zone, int Year, int Month, int Day, int Hour, int Minute, int Second, int Weekday, int OffsetMinutes);

/// <summary>An <c>EntityInfo</c>.</summary>
internal sealed record ScriptEntity(string Kind, string Id, string Name, string Type, Guid? Location)
{
    /// <summary>The system: what has no device.</summary>
    public static readonly ScriptEntity System = new("system", string.Empty, string.Empty, string.Empty, null);
}

/// <summary>Why a command or an automation did not do what was asked for.</summary>
internal sealed record ScriptCommandError(string Code, string Message)
{
    /// <summary>The error in the words of scripts.</summary>
    /// <param name="failure">Why it failed, as the command says.</param>
    /// <param name="refusal">The code it was refused with, when there is no command.</param>
    /// <param name="texts">The texts.</param>
    /// <param name="language">The language.</param>
    /// <returns>The error; <see langword="null"/> when nothing says why.</returns>
    public static ScriptCommandError? Of(CommandFailure? failure, string? refusal, ScriptErrorTexts texts, string language)
    {
        const string Key = "errors.";
        var code = failure is null ? refusal : failure.MessageKey.StartsWith(Key, StringComparison.Ordinal) ? failure.MessageKey[Key.Length..] : failure.MessageKey;
        code = code == "common.forbidden" ? ScriptErrors.ApiForbidden : code;
        var args = failure?.Args.ToDictionary(a => a.Key, a => (object?)a.Value, StringComparer.Ordinal) ?? [];
        return code is null ? null : new ScriptCommandError(code, texts.Of(code, args, language));
    }
}

/// <summary>A <c>CommandResult</c>.</summary>
internal sealed record ScriptCommandResult(Guid? Id, ScriptEntity Device, string Command, bool Succeeded, CommandState? Outcome, bool AwaitingApproval, ScriptCommandError? Error);

/// <summary>An <c>AlarmRef</c>.</summary>
internal sealed record ScriptAlarmRef(Guid Id);

/// <summary>An <c>AutomationRun</c>.</summary>
internal sealed record ScriptAutomationRun(Guid Run);

/// <summary>An <c>AutomationResult</c>.</summary>
internal sealed record ScriptAutomationResult(Guid Run, bool Succeeded, ScriptCommandError? Error);

/// <summary>An <c>AlarmInfo</c>.</summary>
internal sealed record ScriptAlarm(Guid Id, string Title, string Rule, int Priority, AlarmState State, ScriptEntity Source, DateTimeOffset RaisedAt, int Count);

/// <summary>An <c>EventRecord</c>.</summary>
internal sealed record ScriptEventRecord(Guid Id, DateTimeOffset Time, string Path, Severity Severity, ScriptEntity Source, IReadOnlyDictionary<string, JsonNode?> Payload);

/// <summary>A <c>PropertyChange</c>.</summary>
internal sealed record ScriptPropertyChange(DateTimeOffset Time, ScriptEntity Source, string Property, JsonNode? Value, JsonNode? Previous, Quality Quality);

/// <summary>A <c>ScheduleTick</c>.</summary>
internal sealed record ScriptScheduleTick(DateTimeOffset Time, string? Edge);

/// <summary>A <c>ScriptMessage</c>.</summary>
internal sealed record ScriptMessage(DateTimeOffset Time, string Channel, string From, JsonElement Payload);

/// <summary>A <c>WebhookRequest</c>.</summary>
internal sealed record ScriptWebhookRequest(string Id, DateTimeOffset Time, JsonElement Body);

/// <summary>An <c>AlarmChange</c>.</summary>
internal sealed record ScriptAlarmChange(DateTimeOffset Time, string Transition, ScriptAlarm Alarm);

/// <summary>A <c>CommandGroupResult</c>.</summary>
internal sealed record ScriptCommandGroupResult(int Total, int Succeeded, int Failed, IReadOnlyList<ScriptCommandResult> Results);

/// <summary>The answers of the script API as JSON, and the times in its arguments.</summary>
internal static class ScriptJson
{
    private static readonly JsonSerializerOptions _options = WatchpointJson.Create(JsonProfile.Api, ScriptJsonContext.Default);

    /// <summary>Writes an answer.</summary>
    /// <typeparam name="T">Its type.</typeparam>
    /// <param name="answer">The answer.</param>
    /// <returns>The JSON.</returns>
    public static string Write<T>(T answer) => JsonSerializer.Serialize(answer, (JsonTypeInfo<T>)_options.GetTypeInfo(typeof(T)));

    /// <summary>A value as scripts have it: plain, without its kind. A duration is a number of seconds, as in events.</summary>
    /// <param name="value">The value.</param>
    /// <returns>The JSON; <see langword="null"/> for no value.</returns>
    public static JsonNode? Plain(WpValue? value) => value is not { } v ? null : v.Kind switch
    {
        WpValueKind.Null => null,
        WpValueKind.Bool => JsonValue.Create(v.AsBool()),
        WpValueKind.Int => JsonValue.Create(v.AsInt()),
        WpValueKind.Decimal => JsonValue.Create(v.AsDecimal()),
        WpValueKind.Enum => JsonValue.Create(v.AsEnum()),
        WpValueKind.String => JsonValue.Create(v.AsString()),
        WpValueKind.Timestamp => JsonSerializer.SerializeToNode(v.AsTimestamp(), _options.GetTypeInfo(typeof(DateTimeOffset))),
        WpValueKind.Duration => JsonValue.Create(v.AsDuration().TotalSeconds),
        WpValueKind.Geo => new JsonObject { ["lat"] = v.AsGeo().Latitude, ["lon"] = v.AsGeo().Longitude },
        WpValueKind.List => new JsonArray([.. v.AsList().Select(item => Plain(item))]),
        _ => JsonNode.Parse(v.AsObject().GetRawText()),
    };

    /// <summary>Reads a time from a member of an argument.</summary>
    /// <param name="argument">The argument.</param>
    /// <param name="member">The member.</param>
    /// <param name="path">Where the argument stands.</param>
    /// <returns>The time, or <see langword="null"/> when there is none.</returns>
    public static Result<DateTimeOffset?> Time(JsonElement argument, string member, string path) =>
        argument.TryGetProperty(member, out var value) ? Time(value, path + "/" + member) : (DateTimeOffset?)null;

    /// <summary>Reads a time. One without a zone is refused: it would mean another time on another server.</summary>
    /// <param name="value">The value.</param>
    /// <param name="path">Where it stands.</param>
    /// <returns>The time, or <see langword="null"/> when there is none.</returns>
    public static Result<DateTimeOffset?> Time(JsonElement? value, string path)
    {
        if (value?.GetString() is not { } text)
        {
            return (DateTimeOffset?)null;
        }

        return text.Contains('T', StringComparison.Ordinal) && (text.EndsWith('Z') || text.LastIndexOfAny(['+', '-']) > text.IndexOf('T', StringComparison.Ordinal))
            && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var time)
            ? time
            : Error.Validation(ScriptErrors.ApiInvalidArguments, [CommonErrors.InvalidFormatAt(path, "ISO 8601")]);
    }
}

[JsonSourceGenerationOptions(Converters =
    [typeof(CamelCaseEnumConverter<Category>), typeof(CamelCaseEnumConverter<OverallState>), typeof(CamelCaseEnumConverter<Connectivity>), typeof(CamelCaseEnumConverter<Quality>),
        typeof(CamelCaseEnumConverter<CommandState>), typeof(CamelCaseEnumConverter<AlarmState>), typeof(CamelCaseEnumConverter<Severity>)])]
[JsonSerializable(typeof(ScriptDevice))]
[JsonSerializable(typeof(ScriptDevice[]))]
[JsonSerializable(typeof(ScriptDeviceState))]
[JsonSerializable(typeof(ScriptHistoryPoint[]))]
[JsonSerializable(typeof(ScriptZonedTime))]
[JsonSerializable(typeof(ScriptCommandResult))]
[JsonSerializable(typeof(ScriptCommandGroupResult))]
[JsonSerializable(typeof(ScriptAlarmRef))]
[JsonSerializable(typeof(ScriptAutomationRun))]
[JsonSerializable(typeof(ScriptAutomationResult))]
[JsonSerializable(typeof(ScriptEventRecord))]
[JsonSerializable(typeof(ScriptPropertyChange))]
[JsonSerializable(typeof(ScriptScheduleTick))]
[JsonSerializable(typeof(ScriptMessage))]
[JsonSerializable(typeof(ScriptWebhookRequest))]
[JsonSerializable(typeof(ScriptAlarmChange))]
[JsonSerializable(typeof(ScriptAlarm[]))]
[JsonSerializable(typeof(JsonNode))]
[JsonSerializable(typeof(DateTimeOffset))]
[JsonSerializable(typeof(bool))]
internal sealed partial class ScriptJsonContext : JsonSerializerContext;
