using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using Watchpoint.Configuration.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.History.Internal.Storage;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.History.Internal.Configuration;

/// <summary>
/// The configuration documents of the history module (spec CFG §4). <c>history.settings</c> is one document of the site,
/// <c>{ retentionDays: { events, alarms, … } }</c>, with the retention in force (defaults included); <c>history.policyOverride</c> is one
/// property history policy of a device or a device type.
/// </summary>
internal static class HistoryDocuments
{
    /// <summary>The module name.</summary>
    public const string Module = "History";

    /// <summary>The settings type.</summary>
    public const string SettingsType = "history.settings";

    /// <summary>The policy override type.</summary>
    public const string OverrideType = "history.policyOverride";

    /// <summary>The id of the site's one settings document.</summary>
    public static readonly Guid SettingsId = Guid.Parse("b157b157-5e77-4000-8000-000000000001");

    /// <summary>The shortest sampling interval.</summary>
    public static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(1);

    /// <summary>The longest sampling interval.</summary>
    public static readonly TimeSpan MaxInterval = TimeSpan.FromDays(1);

    /// <summary>The settings document.</summary>
    /// <param name="stored">The stored days by category; a missing or invalid one shows its default, which is what applies.</param>
    /// <param name="version">The version.</param>
    /// <returns>The document.</returns>
    public static ConfigDocument Settings(IReadOnlyDictionary<string, int> stored, long version)
    {
        var r = HistoryRetentionSettings.Resolve(stored);
        var days = new JsonObject
        {
            [HistoryRetentionCategories.Events] = r.Events.Days,
            [HistoryRetentionCategories.Alarms] = r.Alarms.Days,
            [HistoryRetentionCategories.Commands] = r.Commands.Days,
            [HistoryRetentionCategories.PropertyChanges] = r.PropertyChanges.Days,
            [HistoryRetentionCategories.Aggregates] = r.Aggregates.Days,
            [HistoryRetentionCategories.PersonalFields] = r.PersonalFields.Days,
        };
        return new ConfigDocument(new ConfigObjectRef(SettingsType, SettingsId), version, Element(new JsonObject { ["retentionDays"] = days }));
    }

    /// <summary>Reads a settings document.</summary>
    /// <param name="content">The document.</param>
    /// <returns>The days by category, and the errors with the JSON pointers of the values.</returns>
    public static (IReadOnlyDictionary<string, int> Days, IReadOnlyList<(Error Error, string Path)> Errors) ReadSettings(JsonElement content)
    {
        var days = new Dictionary<string, int>(StringComparer.Ordinal);
        List<(Error, string)> errors = [];
        if (!content.TryGetProperty("retentionDays", out var retention) || retention.ValueKind != JsonValueKind.Object)
        {
            return (days, [(Required(), "/retentionDays")]);
        }

        foreach (var category in HistoryRetentionCategories.All)
        {
            if (!retention.TryGetProperty(category, out var value))
            {
                errors.Add((Required(), "/retentionDays/" + category));
            }
            else if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number))
            {
                errors.Add((CommonErrors.InvalidFormat("integer"), "/retentionDays/" + category));
            }
            else
            {
                days[category] = number;
            }
        }

        var events = days.GetValueOrDefault(HistoryRetentionCategories.Events, int.MaxValue);
        errors.AddRange(days.Where(d => !HistoryRetentionSettings.TryValidate(d.Key, d.Value, events, out _))
            .Select(d => (HistoryRetentionSettings.Validate(d.Key, d.Value, events).Error, "/retentionDays/" + d.Key)));
        return (days, errors);
    }

    /// <summary>The document of a policy override.</summary>
    /// <param name="row">The stored override.</param>
    /// <returns>The document.</returns>
    public static ConfigDocument Override(PolicyOverrideRecord row)
    {
        ArgumentNullException.ThrowIfNull(row);
        HistoryPolicyDocument? policy = null;
        try
        {
            policy = JsonSerializer.Deserialize(row.Policy, HistoryJson.Info<HistoryPolicyDocument>());
        }
        catch (JsonException)
        {
            // A malformed policy is ignored by the writer: the definition applies until it is edited or deleted.
        }

        var o = new JsonObject
        {
            ["scope"] = row.Scope,
            [row.Scope == "device" ? "deviceId" : "typeId"] = row.Key,
            ["path"] = row.Path,
            ["mode"] = policy?.Mode ?? "everyChange",
        };
        if (policy?.Type is { } kind)
        {
            o["kind"] = kind;
        }

        if (policy?.Threshold is { } threshold)
        {
            o["threshold"] = threshold;
        }

        if (policy?.Interval is { } interval)
        {
            o["interval"] = XmlConvert.ToString(interval);
        }

        return new ConfigDocument(new ConfigObjectRef(OverrideType, row.Id), row.Version, Element(o));
    }

    /// <summary>Reads a policy override document.</summary>
    /// <param name="id">The override.</param>
    /// <param name="version">The version to give it.</param>
    /// <param name="content">The document.</param>
    /// <returns>The row, and the errors with the JSON pointers of the values (the row is not usable when there are any).</returns>
    public static (PolicyOverrideRecord Row, IReadOnlyList<(Error Error, string Path)> Errors) ReadOverride(Guid id, long version, JsonElement content)
    {
        List<(Error, string)> errors = [];
        var scope = Text(content, "scope");
        var mode = Text(content, "mode");
        var row = new PolicyOverrideRecord { Id = id, Version = version, Scope = scope ?? string.Empty, Path = Text(content, "path") ?? string.Empty };
        var (field, other) = scope == "device" ? ("deviceId", "typeId") : ("typeId", "deviceId");
        if (scope is not ("device" or "type"))
        {
            errors.Add((NotAllowed("device", "type"), "/scope"));
        }
        else if (Text(content, field) is not { Length: > 0 } key)
        {
            errors.Add((Required(), "/" + field));
        }
        else if (scope == "type")
        {
            row.Key = key;
        }
        else if (Guid.TryParseExact(key, "D", out var device))
        {
            // The writer looks devices up by the text of their id.
            row.Key = DeviceId.From(device).ToString();
        }
        else
        {
            errors.Add((CommonErrors.InvalidFormat("uuid"), "/deviceId"));
        }

        if (content.TryGetProperty(other, out _))
        {
            errors.Add((NotAllowed(field), "/" + other));
        }

        if (row.Path.Length == 0)
        {
            errors.Add((Required(), "/path"));
        }

        if (mode is not ("everyChange" or "deadband" or "periodic" or "none"))
        {
            errors.Add((NotAllowed("everyChange", "deadband", "periodic", "none"), "/mode"));
        }

        double? threshold = content.TryGetProperty("threshold", out var number) && number.ValueKind == JsonValueKind.Number ? number.GetDouble() : null;
        if (mode == "deadband" && threshold is null)
        {
            errors.Add((Required(), "/threshold"));
        }

        TimeSpan? interval = null;
        if (Text(content, "interval") is { } text)
        {
            interval = Duration(text);
            if (interval is null || interval < MinInterval || interval > MaxInterval)
            {
                errors.Add((CommonErrors.InvalidFormat("ISO 8601 duration from PT1S to P1D"), "/interval"));
            }
        }
        else if (mode == "periodic")
        {
            errors.Add((Required(), "/interval"));
        }

        row.Policy = HistoryJson.Serialize(new HistoryPolicyDocument(mode, Text(content, "kind"), threshold, interval));
        return (row, errors);
    }

    private static string? Text(JsonElement content, string field) =>
        content.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static TimeSpan? Duration(string text)
    {
        try
        {
            return XmlConvert.ToTimeSpan(text);
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            return null;
        }
    }

    private static Error Required() => Error.Create(ErrorKind.Validation, CommonErrorCodes.ValueRequired.Value);

    private static Error NotAllowed(params string[] allowed) => Error.Create(ErrorKind.Validation, CommonErrorCodes.ValueNotAllowed.Value, ("allowed", allowed));

    private static JsonElement Element(JsonNode node)
    {
        using var document = JsonDocument.Parse(node.ToJsonString());
        return document.RootElement.Clone();
    }
}
