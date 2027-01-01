using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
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
internal sealed record ScriptPropertyState(WpValue? Value, Quality Quality, DateTimeOffset? Time);

/// <summary>A <c>HistoryPoint</c>.</summary>
internal sealed record ScriptHistoryPoint(DateTimeOffset Time, WpValue? Value, decimal? Min, decimal? Avg, decimal? Max, int Count);

/// <summary>A <c>ZonedTime</c>.</summary>
internal sealed record ScriptZonedTime(string Zone, int Year, int Month, int Day, int Hour, int Minute, int Second, int Weekday, int OffsetMinutes);

/// <summary>The answers of the script API as JSON, and the times in its arguments.</summary>
internal static class ScriptJson
{
    private static readonly JsonSerializerOptions _options = WatchpointJson.Create(JsonProfile.Api, ScriptJsonContext.Default);

    /// <summary>Writes an answer.</summary>
    /// <typeparam name="T">Its type.</typeparam>
    /// <param name="answer">The answer.</param>
    /// <returns>The JSON.</returns>
    public static string Write<T>(T answer) => JsonSerializer.Serialize(answer, (JsonTypeInfo<T>)_options.GetTypeInfo(typeof(T)));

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

[JsonSerializable(typeof(ScriptDevice))]
[JsonSerializable(typeof(ScriptDevice[]))]
[JsonSerializable(typeof(ScriptDeviceState))]
[JsonSerializable(typeof(ScriptHistoryPoint[]))]
[JsonSerializable(typeof(ScriptZonedTime))]
[JsonSerializable(typeof(WpValue?))]
[JsonSerializable(typeof(bool))]
internal sealed partial class ScriptJsonContext : JsonSerializerContext;
