using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Json;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;

namespace Watchpoint.Federation.Internal.Child;

/// <summary>The kinds of items between two sites (spec FED §5). A name or a member is never given another meaning; new ones may come.</summary>
internal static class ItemKinds
{
    /// <summary>An <see cref="AlarmDocument"/>: the alarm as it is after a change, or as it is open now.</summary>
    public const string Alarm = "alarm";

    /// <summary>An <see cref="EventDocument"/>.</summary>
    public const string Event = "event";

    /// <summary>A <see cref="StateDocument"/>.</summary>
    public const string State = "state";

    /// <summary>A <see cref="DeviceDocument"/>.</summary>
    public const string Device = "device";

    /// <summary>A <see cref="LocationDocument"/>.</summary>
    public const string Location = "location";

    /// <summary>A <see cref="HealthDocument"/>.</summary>
    public const string Health = "health";

    /// <summary>A <see cref="SetDocument"/>: what follows is all there is of a kind, until <see cref="SetEnd"/>; what is not in it is gone.</summary>
    public const string SetBegin = "set.begin";

    /// <summary>A <see cref="SetDocument"/>.</summary>
    public const string SetEnd = "set.end";

    /// <summary>A <see cref="RemovedDocument"/>.</summary>
    public const string Removed = "removed";

    /// <summary>A <see cref="GapDocument"/>.</summary>
    public const string Gap = "gap";

    /// <summary>A <see cref="SkippedDocument"/>.</summary>
    public const string Skipped = "skipped";

    /// <summary>An <see cref="ErasureDocument"/>.</summary>
    public const string Erase = "erase";

    /// <summary>A <see cref="PersonalLimitDocument"/>.</summary>
    public const string PersonalLimit = "personalLimit";
}

/// <summary>Somebody who works at the child. Without a name only that it was somebody: "operator of the site".</summary>
internal sealed record OperatorDocument(string? Name);

/// <summary>An alarm as it is after a change. <c>Personal</c>: its names, title and text went out with the right to personal data, so at the central they are for readers who have it too.</summary>
internal sealed record AlarmDocument(
    Guid Id,
    string Change,
    Guid RuleId,
    string RuleKey,
    LocalizedName? RuleName,
    AlarmHistoryState State,
    int Priority,
    int Count,
    string TitleKey,
    IReadOnlyDictionary<string, string> TitleArgs,
    Guid? Device,
    DateTimeOffset RaisedAt,
    DateTimeOffset LastOccurrenceAt,
    DateTimeOffset? AcknowledgedAt,
    OperatorDocument? AcknowledgedBy,
    DateTimeOffset? ResolvedAt,
    DateTimeOffset? ClosedAt,
    OperatorDocument? ClosedBy,
    OperatorDocument? By,
    string? Text,
    int EscalationLevel,
    bool Personal);

internal sealed record SourceDocument(Guid Id, bool IsServer, string? Name, string? TypeId, Guid? LocationId, IReadOnlyList<string> LocationNames);

/// <summary>An event. <c>PersonalFields</c>: the fields of the payload, and the arguments of the title made of them, that are for readers with the right to personal data only, as is the name in <c>By</c>.</summary>
internal sealed record EventDocument(
    Guid Id,
    string Kind,
    EventCategory Category,
    Severity Severity,
    DateTimeOffset? SourceTime,
    DateTimeOffset ReceivedTime,
    SourceDocument? Source,
    OperatorDocument? By,
    string TitleKey,
    IReadOnlyDictionary<string, string> TitleArgs,
    IReadOnlyDictionary<string, WpValue> Payload,
    IReadOnlyList<string> PersonalFields);

internal sealed record PropertyDocument(WpValue? Value, Quality Quality, DateTimeOffset? At);

/// <summary>The state of a device. <c>PersonalProperties</c>: those that are for readers with the right to personal data only; all of them when this site does not know the type.</summary>
internal sealed record StateDocument(
    Guid Id,
    OverallState Overall,
    OverallState Underlying,
    Connectivity Connectivity,
    IReadOnlyList<string> Faults,
    bool ServerUnavailable,
    IReadOnlyDictionary<string, PropertyDocument> Properties,
    IReadOnlyList<string> PersonalProperties,
    DateTimeOffset UpdatedAt);

internal sealed record DeviceDocument(Guid Id, string Name, string TypeId, string TypeVersion, Guid LocationId, bool Enabled, bool Maintenance);

internal sealed record LocationDocument(Guid Id, Guid? ParentId, LocalizedName Name, string Kind, int SortOrder);

internal sealed record HealthDocument(string Overall, int NodesUp, int Nodes, IReadOnlyList<string> Problems);

/// <param name="Of">One of <see cref="ItemKinds"/>.</param>
internal sealed record SetDocument(string Of);

internal sealed record RemovedDocument(string Of, IReadOnlyList<Guid> Ids);

/// <summary>Records of a log that are gone for good: nobody can send them any more.</summary>
/// <param name="Log">The log.</param>
/// <param name="Replaced">The log was made anew, or restored; else its retention was over before the records were sent.</param>
/// <param name="Records">How many records the log no longer has, of any kind; 0 when that is not known.</param>
internal sealed record GapDocument(string Log, bool Replaced, long Records);

/// <summary>Events that were left out because of the limit of the link.</summary>
internal sealed record SkippedDocument(DateTimeOffset Second, int Events);

/// <summary>What the central has to delete, whenever it came.</summary>
/// <param name="What"><c>person</c>, <c>personalData</c> or <c>everything</c>.</param>
/// <param name="Person">The reference of the person in the access system.</param>
/// <param name="Before">Everything from before this time; a person may come again later.</param>
internal sealed record ErasureDocument(string What, string? Person, DateTimeOffset Before);

/// <summary>How long this site keeps personal data; <see langword="null"/> without a limit of its own.</summary>
internal sealed record PersonalLimitDocument(int? Days);

internal static class Documents
{
    /// <summary>Values keep their kind, members that are not known are passed over.</summary>
    public static JsonSerializerOptions Json { get; } = WatchpointJson.Create(JsonProfile.Log, new DefaultJsonTypeInfoResolver());

    public static byte[] Write<T>(T document) => JsonSerializer.SerializeToUtf8Bytes(document, Json);

    public static T? Read<T>(ReadOnlySpan<byte> document) => JsonSerializer.Deserialize<T>(document, Json);
}
