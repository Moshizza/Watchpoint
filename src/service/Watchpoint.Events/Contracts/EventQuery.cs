using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Model.Contracts;
using Watchpoint.Api.Contracts;

namespace Watchpoint.Events.Contracts;

/// <summary>A journal query (spec EVT §7). The range is limited to <see cref="EventJournalLimits.MaxQueryDays"/> days.</summary>
/// <param name="From">The start of the range (received time, inclusive).</param>
/// <param name="To">The end of the range (exclusive).</param>
/// <param name="Categories">The categories, or all.</param>
/// <param name="Kinds">The kinds: exact, or a prefix with a trailing <c>.*</c>.</param>
/// <param name="MinSeverity">The lowest severity.</param>
/// <param name="LocationsSubtree">The locations whose subtrees are searched.</param>
/// <param name="Servers">The servers.</param>
/// <param name="Entities">The devices or servers.</param>
/// <param name="Tags">The tags.</param>
/// <param name="PersonRef">A holder or credential reference; needs personal data permission.</param>
/// <param name="Operator">The operator who wrote a note or acted.</param>
/// <param name="Text">A text search over payloads and notes.</param>
/// <param name="IncludeAlarmActivity">Whether alarm records are included.</param>
/// <param name="IncludeCommandActivity">Whether command records are included.</param>
/// <param name="Scope">The visible scope of the caller; <see langword="null"/> means everything.</param>
/// <param name="Descending">Whether the newest event comes first.</param>
public sealed record EventQuery(
    DateTimeOffset From,
    DateTimeOffset To,
    IReadOnlyList<EventCategory>? Categories = null,
    IReadOnlyList<string>? Kinds = null,
    Severity? MinSeverity = null,
    IReadOnlyList<LocationId>? LocationsSubtree = null,
    IReadOnlyList<ServerId>? Servers = null,
    IReadOnlyList<Guid>? Entities = null,
    IReadOnlyList<TagId>? Tags = null,
    string? PersonRef = null,
    UserId? Operator = null,
    string? Text = null,
    bool IncludeAlarmActivity = false,
    bool IncludeCommandActivity = false,
    IVisibleScope? Scope = null,
    bool Descending = true)
{
    /// <summary>Gets a value indicating whether the caller holds <c>admin.systemEvents.view</c> (system events without a source).</summary>
    public bool CanViewSystemEvents { get; init; }

    /// <summary>Gets a value indicating whether the caller holds <c>operate.personalData.view</c>.</summary>
    public bool CanViewPersonalData { get; init; }
}

/// <summary>Limits of the journal.</summary>
public static class EventJournalLimits
{
    /// <summary>The longest query range in days.</summary>
    public const int MaxQueryDays = 31;

    /// <summary>The longest operator note in characters.</summary>
    public const int MaxNoteLength = 2000;

    /// <summary>The most rows of one export.</summary>
    public const int MaxExportRows = 1_000_000;

    /// <summary>The number of events sent as the snapshot of the live topic.</summary>
    public const int LiveSnapshotSize = 200;
}

/// <summary>Permission codes of the events module (spec EVT §9).</summary>
public static class EventPermissions
{
    /// <summary>Read the journal.</summary>
    public const string View = "operate.events.view";

    /// <summary>Write operator notes.</summary>
    public const string CreateNotes = "operate.notes.create";

    /// <summary>Export the journal.</summary>
    public const string Export = "operate.events.export";

    /// <summary>See system events and personal data.</summary>
    public const string SystemEventsView = "admin.systemEvents.view";

    /// <summary>See unmasked personal data.</summary>
    public const string PersonalDataView = Watchpoint.Model.Contracts.PersonalData.Permission;
}
