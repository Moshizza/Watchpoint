using System.Text.Json;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Text;

namespace Watchpoint.Configuration.Internal.Api;

/// <summary>An object reference on the wire.</summary>
internal sealed record RefDto(string Type, Guid Id)
{
    public static RefDto Of(ConfigObjectRef reference) => new(reference.Type, reference.Id);

    public ConfigObjectRef ToRef() => new(Type, Id);
}

/// <summary>A fix suggestion (JSON Patch).</summary>
internal sealed record FixDto(string Code, IReadOnlyDictionary<string, object?> Args, JsonElement? Patch)
{
    public static FixDto Of(FixSuggestion fix) => new(fix.Code, fix.Args, fix.Patch);
}

/// <summary>A validation problem (data: code, arguments, object, JSON pointer, fixes).</summary>
internal sealed record ProblemDto(string Severity, string Code, IReadOnlyDictionary<string, object?> Args, RefDto? Object, string? Path, IReadOnlyList<FixDto> Fixes)
{
    /// <remarks>Names only the objects <see cref="VisibleProblems"/> let through for the reader: a caller that forgot it shows none.</remarks>
    public static ProblemDto Of(Problem problem) =>
        new(problem.Severity == ProblemSeverity.Error ? "error" : "warning", problem.Code, VisibleProblems.Shown(problem.Args), problem.Object is { } o ? RefDto.Of(o) : null, problem.Path,
            [.. problem.Fixes.Select(FixDto.Of)]);
}

/// <summary>A draft entry without its document (the draft summary).</summary>
internal sealed record EntrySummaryDto(Guid EntryId, RefDto Ref, EntryOperation Operation, long? BaseVersion, DateTimeOffset UpdatedAt)
{
    public static EntrySummaryDto Of(DraftEntry entry) => new(entry.EntryId, RefDto.Of(entry.Ref), entry.Operation, entry.BaseVersion, entry.UpdatedAt);
}

/// <summary>A draft entry with its document.</summary>
internal sealed record DraftEntryDto(Guid EntryId, RefDto Ref, EntryOperation Operation, long? BaseVersion, JsonElement? Content, DateTimeOffset UpdatedAt)
{
    public static DraftEntryDto Of(DraftEntry entry) => new(entry.EntryId, RefDto.Of(entry.Ref), entry.Operation, entry.BaseVersion, entry.Content, entry.UpdatedAt);
}

/// <summary>Who asked for approval, and when.</summary>
internal sealed record DraftApprovalDto(Guid RequestedBy, DateTimeOffset RequestedAt);

/// <summary>A draft with its entries (summary) and problems (spec CFG §6.1).</summary>
internal sealed record DraftDto(
    Guid Id,
    LocalizedName Name,
    Guid Owner,
    IReadOnlyList<Guid> Collaborators,
    DraftStatus Status,
    IReadOnlyList<EntrySummaryDto> Entries,
    IReadOnlyList<ProblemDto> Problems,
    int Errors,
    int Warnings,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? PublishAt,
    DraftApprovalDto? Approval,
    long Version,
    int HiddenEntries)
{
    /// <summary>A draft for its editor, or for an approver with the number of entries left out.</summary>
    public static DraftDto Of(Draft draft, int hiddenEntries = 0) => new(
        draft.Id.Value, draft.Name, draft.Owner.Value, [.. draft.Collaborators.Select(c => c.Value)], draft.Status, [.. draft.Entries.Select(EntrySummaryDto.Of)],
        [.. draft.Problems.Select(ProblemDto.Of)], draft.Problems.Count(p => p.Severity == ProblemSeverity.Error), draft.Problems.Count(p => p.Severity == ProblemSeverity.Warning),
        draft.CreatedAt, draft.UpdatedAt, draft.PublishAt, draft.Approval is { } a ? new DraftApprovalDto(a.RequestedBy.Value, a.RequestedAt) : null, draft.Version, hiddenEntries);
}

/// <summary>The summary of a draft: list items and the <c>drafts</c> live topic (spec CFG §6.1).</summary>
internal sealed record DraftSummaryDto(Guid Id, LocalizedName Name, Guid Owner, DraftStatus Status, int EntryCount, int Errors, int Warnings, DateTimeOffset UpdatedAt, long Version)
{
    public static DraftSummaryDto Of(Draft draft) => new(
        draft.Id.Value, draft.Name, draft.Owner.Value, draft.Status, draft.Entries.Count, draft.Problems.Count(p => p.Severity == ProblemSeverity.Error),
        draft.Problems.Count(p => p.Severity == ProblemSeverity.Warning), draft.UpdatedAt, draft.Version);
}

/// <summary>The result of changing an entry.</summary>
internal sealed record EntryResultDto(DraftDto Draft, DraftEntryDto? Entry, IReadOnlyList<ProblemDto> Problems);

/// <summary>A configuration document.</summary>
internal sealed record ConfigDocumentDto(RefDto Ref, long Version, JsonElement Content);

/// <summary>An object as the draft would leave it.</summary>
internal sealed record DraftObjectDto(DraftObjectSource Source, ConfigDocumentDto? Document, long? LiveVersion);

/// <summary>One changed field.</summary>
internal sealed record DiffChangeDto(string Path, JsonElement? Before, JsonElement? After)
{
    public static DiffChangeDto Of(DiffChange change) => new(change.Path, change.Before, change.After);
}

/// <summary>An entry's diff against live (spec CFG §7.4); <c>changedMeanwhile</c> when live moved past the entry's base version.</summary>
internal sealed record DraftDiffEntryDto(Guid EntryId, RefDto Ref, EntryOperation Operation, long? BaseVersion, long? LiveVersion, bool ChangedMeanwhile, IReadOnlyList<DiffChangeDto> Changes);

/// <summary>A draft against live: its entries, how many of them the caller may not see, and the names of the objects by id (spec CFG §7.4, §7.5).</summary>
internal sealed record DraftDiffDto(IReadOnlyList<DraftDiffEntryDto> Items, int HiddenEntries, IReadOnlyDictionary<Guid, ObjectNameDto> Names);

/// <summary>A version diff entry.</summary>
internal sealed record DiffEntryDto(RefDto Ref, EntryOperation Operation, IReadOnlyList<DiffChangeDto> Changes)
{
    public static DiffEntryDto Of(DiffEntry entry) => new(RefDto.Of(entry.Ref), entry.Operation, [.. entry.Changes.Select(DiffChangeDto.Of)]);
}

/// <summary>A configuration version (spec CFG §7.3).</summary>
internal sealed record VersionDto(
    long Version, DateTimeOffset PublishedAt, Guid Author, string? AuthorName, string? Comment, Guid Draft, IReadOnlyDictionary<string, int> Summary)
{
    public static VersionDto Of(ConfigVersion version, IUserNames names) =>
        new(version.Version, version.PublishedAt, version.Author.Value, names.NameOf(version.Author), version.Comment, version.Draft.Value, version.Summary);
}

/// <summary>What a version changed.</summary>
internal sealed record AppliedEntryDto(RefDto Ref, EntryOperation Operation, long NewVersion, JsonElement? Before, JsonElement? After)
{
    public static AppliedEntryDto Of(AppliedEntry entry) => new(RefDto.Of(entry.Ref), entry.Operation, entry.NewVersion, entry.Before, entry.After);
}

/// <summary>A version with its entries and diff, and the names of the objects in them by id (spec CFG §7.5).</summary>
internal sealed record VersionDetailDto(
    VersionDto Version, IReadOnlyList<AppliedEntryDto> Entries, IReadOnlyList<DiffEntryDto> Diff, IReadOnlyDictionary<Guid, ObjectNameDto> Names);

/// <summary>What happened to a draft asked to publish (or approved).</summary>
internal sealed record PublishOutcomeDto(DraftStatus Status, long? Version);

/// <summary>The publish settings the configuration UI shows (UIF §5.4).</summary>
internal sealed record ConfigSettingsDto(bool PublishCommentRequired, IReadOnlyList<string> ApprovalRequiredFor);

/// <summary>A rebase (spec CFG §8).</summary>
internal sealed record RebaseDto(
    JsonElement Merged, IReadOnlyList<string> Conflicts, long? LiveVersion, DraftDto Draft, JsonElement? Base, JsonElement? Live, JsonElement? Mine,
    IReadOnlyDictionary<Guid, ObjectNameDto> Names);

/// <summary>A soft lock (spec CFG §9).</summary>
internal sealed record LockDto(Guid Id, RefDto Ref, Guid User, string? UserName, DateTimeOffset AcquiredAt, DateTimeOffset ExpiresAt)
{
    public static LockDto Of(SoftLock softLock, IUserNames names) =>
        new(softLock.Id, RefDto.Of(softLock.Ref), softLock.User.Value, names.NameOf(softLock.User), softLock.AcquiredAt, softLock.ExpiresAt);
}

/// <summary>An import item.</summary>
internal sealed record ImportItemDto(RefDto Source, RefDto Target, ImportAction Action, bool Conflict);

/// <summary>An import report (spec CFG §10.1).</summary>
internal sealed record ImportReportDto(
    IReadOnlyList<ImportItemDto> Items, int Creates, int Updates, int Unchanged, int Matched, int Conflicts, IReadOnlyList<ProblemDto> UnmappedReferences,
    IReadOnlyList<SecretToProvideDto> Secrets, Guid? Draft, int Files)
{
    public static ImportReportDto Of(ImportReport report) => new(
        [.. report.Items.Select(i => new ImportItemDto(RefDto.Of(i.Source), RefDto.Of(i.Target), i.Action, i.Conflict))],
        report.Creates, report.Updates, report.Unchanged, report.Matched, report.Conflicts, [.. report.UnmappedReferences.Select(ProblemDto.Of)],
        [.. report.Secrets.Select(s => new SecretToProvideDto(RefDto.Of(s.Ref), s.Path))], report.Draft?.Value, report.Files);
}

/// <summary>A secret the importer must provide.</summary>
internal sealed record SecretToProvideDto(RefDto Ref, string Path);

/// <summary>A table import (spec CFG §10.2).</summary>
internal sealed record TableImportDto(int Rows, int Creates, int Updates, IReadOnlyList<RowProblemDto> Problems, Guid? Draft)
{
    public static TableImportDto Of(TableImportResult result) =>
        new(result.Rows, result.Creates, result.Updates, [.. result.Problems.Select(p => new RowProblemDto(p.Row, ProblemDto.Of(p.Problem)))], result.Draft?.Value);
}

/// <summary>A problem of a table row.</summary>
internal sealed record RowProblemDto(int Row, ProblemDto Problem);

/// <summary>Body of <c>POST /drafts</c>: the name, as text or as a localized name.</summary>
internal sealed record CreateDraftBody(JsonElement Name);

/// <summary>Body of <c>PUT /drafts/{id}/entries</c>.</summary>
internal sealed record EntryBody(RefDto? Ref, EntryOperation? Operation, long? BaseVersion, JsonElement? Content);

/// <summary>Body of <c>POST /drafts/{id}/discovered</c>: as for the direct import, with the connection.</summary>
internal sealed record AddDiscoveredBody(Guid ConnectionId, IReadOnlyList<string>? NativeIds, IReadOnlyDictionary<string, DiscoveredOverridesBody>? Overrides, Guid? DefaultLocation);

/// <summary>What whoever imports a device decides about it.</summary>
internal sealed record DiscoveredOverridesBody(LocalizedName? Name, Guid? LocationId, IReadOnlyList<Guid>? Tags);

/// <summary>A device that did not go into the draft, and why.</summary>
internal sealed record DiscoveredRefusalDto(string NativeId, string Code, IReadOnlyDictionary<string, object?> Args);

/// <summary>What adding discovered devices to a draft did.</summary>
internal sealed record DiscoveredAddedDto(DraftDto Draft, int Added, IReadOnlyList<DiscoveredRefusalDto> Refused);

/// <summary>Body of <c>POST /drafts/{id}/publish</c>.</summary>
internal sealed record PublishBody(string? Comment, DateTimeOffset? PublishAt, string? StepUpToken = null);

/// <summary>Body of <c>POST /drafts/{id}/reject</c> and of a lock break.</summary>
internal sealed record ReasonBody(string? Reason);

/// <summary>Body of <c>POST /drafts/{id}/collaborators</c>.</summary>
internal sealed record CollaboratorBody(Guid User);

/// <summary>Body of <c>POST /drafts/{id}/entries/{entryId}/rebase</c>.</summary>
internal sealed record RebaseBody(JsonElement? Resolved);

/// <summary>Body of <c>POST /versions/{version}/rollback</c>.</summary>
internal sealed record RollbackBody(bool? Restore);

/// <summary>Body of <c>POST /config/export</c>.</summary>
internal sealed record ExportBody(IReadOnlyList<string>? Types, IReadOnlyList<RefDto>? Objects, Guid? UnderLocation, bool? IncludeDependencies);

/// <summary>Body of <c>POST /config/import</c>: the bundle, or the uploaded ZIP of a bundle with files, and the options.</summary>
internal sealed record ImportBody(JsonElement? Bundle, Guid? File, ImportMode? Mode, bool? DryRun, IReadOnlyDictionary<Guid, Guid>? Mapping, JsonElement? DraftName);
