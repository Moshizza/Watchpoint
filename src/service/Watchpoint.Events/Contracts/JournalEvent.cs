using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Events.Contracts;

/// <summary>One entry of the event journal (spec EVT §4).</summary>
/// <param name="Id">The envelope id.</param>
/// <param name="Sequence">The log sequence; 0 for records of the global stream.</param>
/// <param name="Kind">The kind, e.g. <c>doorPosition.forced</c>, <c>health.wentOffline</c>, <c>operator.note</c>.</param>
/// <param name="Category">The category.</param>
/// <param name="Severity">The severity.</param>
/// <param name="SourceTime">The source time, if known.</param>
/// <param name="ReceivedTime">The received time.</param>
/// <param name="Source">The device or server snapshot at the time, if any.</param>
/// <param name="Origin">Who produced the record.</param>
/// <param name="Payload">The payload fields (personal fields are masked at the API layer, not here).</param>
/// <param name="Title">The translatable title with its arguments.</param>
/// <param name="Correlation">The correlation of the record.</param>
/// <param name="PersonalDataFields">The names of the payload fields that carry personal data.</param>
public sealed record JournalEvent(
    Guid Id,
    long Sequence,
    string Kind,
    EventCategory Category,
    Severity Severity,
    DateTimeOffset? SourceTime,
    DateTimeOffset ReceivedTime,
    EventSource? Source,
    RecordOrigin Origin,
    IReadOnlyDictionary<string, WpValue> Payload,
    Message Title,
    RecordCorrelation Correlation,
    IReadOnlyList<string> PersonalDataFields)
{
    /// <summary>Gets a value indicating whether the personal data fields were replaced by the masker (spec EVT §7.1).</summary>
    public bool Masked { get; init; }
}

/// <summary>The device or server an event is about, as it was when the event was recorded.</summary>
/// <param name="EntityId">The device or server id.</param>
/// <param name="IsServer">Whether the entity is a server.</param>
/// <param name="DisplayName">The display name.</param>
/// <param name="TypeId">The type id, if any.</param>
/// <param name="LocationId">The location, if any.</param>
/// <param name="LocationNames">The names of the location path, outermost first.</param>
/// <param name="ServerId">The server hosting the device, if any.</param>
/// <param name="TagKeys">The tag keys of the entity.</param>
public sealed record EventSource(
    Guid EntityId,
    bool IsServer,
    string? DisplayName,
    string? TypeId,
    LocationId? LocationId,
    IReadOnlyList<string> LocationNames,
    ServerId? ServerId,
    IReadOnlyList<string> TagKeys)
{
    /// <summary>Gets the locations from the outermost ancestor to <see cref="LocationId"/>; used to match location subtrees.</summary>
    public IReadOnlyList<LocationId> LocationPath { get; init; } = [];
}
