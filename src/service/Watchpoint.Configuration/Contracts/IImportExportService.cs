using System.Text.Json;
using Watchpoint.Api.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;

namespace Watchpoint.Configuration.Contracts;

/// <summary>The site a bundle was exported from.</summary>
/// <param name="Id">The site id.</param>
/// <param name="Name">The site name.</param>
public sealed record BundleSite(Guid Id, string Name);

/// <summary>One object of a bundle.</summary>
/// <param name="Type">The object type.</param>
/// <param name="Id">The object id.</param>
/// <param name="Version">The object's version when exported.</param>
/// <param name="Content">The document; secrets are <c>{ "$secretRequired": true }</c>.</param>
public sealed record BundleObject(string Type, Guid Id, long Version, JsonElement Content);

/// <summary>A file the documents of a bundle use (spec CFG §10.1). Its content is beside the list, in the same ZIP.</summary>
/// <param name="Id">The file's id where the bundle was exported, as the documents name it.</param>
/// <param name="Name">The display name.</param>
/// <param name="ContentType">The media type.</param>
/// <param name="Category">The file category.</param>
/// <param name="Size">The size in bytes.</param>
/// <param name="Sha256">The SHA-256 of the content, in lower case hexadecimal.</param>
/// <param name="Missing">The file was gone when the bundle was exported: there is no content, and only the id and the category are known.</param>
public sealed record BundleFile(Guid Id, string Name, string ContentType, string Category, long Size, string Sha256, bool Missing = false);

/// <summary>A configuration bundle (spec CFG §10.1): <c>watchpoint.config-bundle</c> version 1, or version 2 when it has files.</summary>
/// <param name="ExportedAt">When exported.</param>
/// <param name="Site">The site.</param>
/// <param name="Objects">The objects, in catalogue order then id.</param>
public sealed record ConfigBundle(DateTimeOffset ExportedAt, BundleSite Site, IReadOnlyList<BundleObject> Objects)
{
    /// <summary>The <c>format</c> of a bundle.</summary>
    public const string FormatName = "watchpoint.config-bundle";

    /// <summary>The format version of a bundle without files: one JSON file.</summary>
    public const int FormatVersion = 1;

    /// <summary>The format version of a bundle with files: a ZIP of the JSON and the files.</summary>
    public const int FilesFormatVersion = 2;

    /// <summary>The files the documents use, each once; none in version 1.</summary>
    public IReadOnlyList<BundleFile> Files { get; init; } = [];

    /// <summary>Something of the selection, or that it depends on, was left out because the person who exported may not see it.</summary>
    public bool Incomplete { get; init; }
}

/// <summary>What to export.</summary>
/// <param name="Types">Every object of these types.</param>
/// <param name="Objects">These objects.</param>
/// <param name="UnderLocation">Everything under this location: its sub-locations and every object that refers to them or is placed there, transitively (devices, links, rules, plans…).</param>
/// <param name="IncludeDependencies">Also export the objects of name-matched types (<see cref="IConfigurableObjectType.ImportMatchKey"/>: tags, calendars…) the selection refers to, so an import on another site can map them, and those that go with what points at them (<see cref="IConfigurableObjectType.ExportedWithReferrers"/>: smart symbols).</param>
public sealed record ExportRequest(
    IReadOnlyList<string>? Types = null, IReadOnlyList<ConfigObjectRef>? Objects = null, Guid? UnderLocation = null, bool IncludeDependencies = true);

/// <summary>Where a bundle is imported.</summary>
public enum ImportMode
{
    /// <summary>The site it came from: ids are kept, existing objects are updated.</summary>
    SameSite,

    /// <summary>Another site: new ids, references re-mapped, name-matched types mapped to the target's objects.</summary>
    OtherSite,
}

/// <summary>How to import.</summary>
/// <param name="Mode">Same site or other site.</param>
/// <param name="DryRun">Only report what would happen; no draft is created.</param>
/// <param name="Mapping">Explicit mapping of bundle ids to target ids (answers the unmapped references of a dry run).</param>
/// <param name="DraftName">The name of the draft, or <see langword="null"/> for "Import".</param>
public sealed record ImportRequest(ImportMode Mode, bool DryRun = false, IReadOnlyDictionary<Guid, Guid>? Mapping = null, LocalizedName? DraftName = null);

/// <summary>What an import does with a bundle object.</summary>
public enum ImportAction
{
    /// <summary>A new object.</summary>
    Create,

    /// <summary>Updates the existing object.</summary>
    Update,

    /// <summary>The live object has the same document: nothing to do.</summary>
    Unchanged,

    /// <summary>Mapped to an existing object of the target by its key (other site); the bundle's document is not imported.</summary>
    Matched,
}

/// <summary>One object of an import report.</summary>
/// <param name="Source">The object in the bundle.</param>
/// <param name="Target">The object in the target configuration.</param>
/// <param name="Action">What the import does.</param>
/// <param name="Conflict">The live object changed since the export (same site: its version differs from the bundle's).</param>
public sealed record ImportItem(ConfigObjectRef Source, ConfigObjectRef Target, ImportAction Action, bool Conflict);

/// <summary>A secret the user must provide before publishing (exports leave secrets out).</summary>
/// <param name="Ref">The object in the target configuration.</param>
/// <param name="Path">The JSON pointer of the field.</param>
public sealed record SecretToProvide(ConfigObjectRef Ref, string Path);

/// <summary>The report of an import, or of a dry run (spec CFG §10.1).</summary>
/// <param name="Creates">Objects created.</param>
/// <param name="Updates">Objects updated.</param>
/// <param name="Unchanged">Objects with nothing to change.</param>
/// <param name="Matched">Objects mapped by key to existing ones.</param>
/// <param name="Conflicts">Updated objects that changed since the export.</param>
/// <param name="Items">Every bundle object and what happens to it.</param>
/// <param name="UnmappedReferences">References to objects neither in the bundle nor in the target (<c>config.import.unmapped_reference</c>, args <c>type</c>, <c>id</c>).</param>
/// <param name="Secrets">Secrets to provide.</param>
/// <param name="Draft">The draft created; <see langword="null"/> for a dry run.</param>
/// <param name="Files">Files stored, or that would be: not those the site has already.</param>
public sealed record ImportReport(
    int Creates,
    int Updates,
    int Unchanged,
    int Matched,
    int Conflicts,
    IReadOnlyList<ImportItem> Items,
    IReadOnlyList<Problem> UnmappedReferences,
    IReadOnlyList<SecretToProvide> Secrets,
    DraftId? Draft,
    int Files = 0);

/// <summary>A file format of tabular import and export.</summary>
public enum TableFormat
{
    /// <summary>CSV, UTF-8 with BOM; <c>;</c> or <c>,</c> delimiter (detected on import).</summary>
    Csv,

    /// <summary>Excel workbook (first worksheet).</summary>
    Xlsx,
}

/// <summary>A problem of a tabular import, with the row it is on (1-based, as the spreadsheet shows it).</summary>
/// <param name="Row">The row.</param>
/// <param name="Problem">The problem (its path is the field's JSON pointer).</param>
public sealed record RowProblem(int Row, Problem Problem);

/// <summary>The result of a tabular import.</summary>
/// <param name="Rows">The data rows read.</param>
/// <param name="Creates">Rows that create an object.</param>
/// <param name="Updates">Rows that update one.</param>
/// <param name="Problems">The problems, by row: cells that cannot be read, and the validation problems of the objects.</param>
/// <param name="Draft">The draft created; <see langword="null"/> for a dry run or when a cell could not be read.</param>
public sealed record TableImportResult(int Rows, int Creates, int Updates, IReadOnlyList<RowProblem> Problems, DraftId? Draft);

/// <summary>Import and export of configuration (spec CFG §10). Imports create a draft: nothing is live until it is published.</summary>
public interface IImportExportService
{
    /// <summary>Exports a selection as a bundle; objects the user may not view are left out (<see cref="ConfigBundle.Incomplete"/>), secrets are never exported.</summary>
    /// <param name="request">The selection.</param>
    /// <param name="actor">The user.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>
    /// The bundle, with the list of the files its documents use; <c>config.entry.invalid</c> for an unknown type or location,
    /// <c>config.export.file_unavailable</c> or <c>config.bundle.too_large</c>.
    /// </returns>
    Task<Result<ConfigBundle>> ExportAsync(ExportRequest request, UserId actor, CancellationToken ct);

    /// <summary>Writes an exported bundle and its files as a ZIP.</summary>
    /// <param name="bundle">The bundle, as <see cref="ExportAsync"/> gave it.</param>
    /// <param name="target">Where to; it need not seek.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task; it fails when a file has gone since the export, and what was written is then no valid ZIP.</returns>
    Task WritePackageAsync(ConfigBundle bundle, Stream target, CancellationToken ct);

    /// <summary>Imports the ZIP of a bundle with files, which the user has uploaded (category <c>config.import</c>).</summary>
    /// <param name="file">The uploaded ZIP.</param>
    /// <param name="request">How.</param>
    /// <param name="user">The user: the right to edit every type imported, and to store the files.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>
    /// The report, as for <see cref="ImportAsync"/>; also <c>files.file.not_found</c>, <c>config.bundle.too_large</c>,
    /// <c>config.import.file_missing</c>, <c>config.import.file_changed</c> or <c>config.import.file_refused</c>.
    /// </returns>
    Task<Result<ImportReport>> ImportPackageAsync(FileId file, ImportRequest request, ICurrentUser user, CancellationToken ct);

    /// <summary>Imports a bundle into a new draft (or only reports, for a dry run).</summary>
    /// <param name="bundle">The bundle.</param>
    /// <param name="request">How.</param>
    /// <param name="actor">The user (edit permission of every type imported).</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The report; <c>config.import.invalid_bundle</c>, <c>config.draft.too_large</c> (also for a dry run) or <c>common.forbidden</c>.</returns>
    Task<Result<ImportReport>> ImportAsync(ConfigBundle bundle, ImportRequest request, UserId actor, CancellationToken ct);

    /// <summary>Exports the objects of a tabular type: localised headers, then a row of field keys, then one row per object.</summary>
    /// <param name="type">The object type.</param>
    /// <param name="format">CSV or XLSX.</param>
    /// <param name="culture">The language of the headers.</param>
    /// <param name="actor">The user.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The file; <c>config.import.invalid_table</c> (reason <c>not_tabular</c>).</returns>
    Task<Result<byte[]>> ExportTableAsync(string type, TableFormat format, string culture, UserId actor, CancellationToken ct);

    /// <summary>Imports rows of a tabular type into a new draft: an empty or unknown <c>id</c> creates an object, a live one is updated.</summary>
    /// <param name="type">The object type.</param>
    /// <param name="format">CSV or XLSX.</param>
    /// <param name="content">The file.</param>
    /// <param name="dryRun">Only check the rows.</param>
    /// <param name="actor">The user.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The result with per-row problems; <c>config.import.invalid_table</c> when the file cannot be read.</returns>
    Task<Result<TableImportResult>> ImportTableAsync(string type, TableFormat format, ReadOnlyMemory<byte> content, bool dryRun, UserId actor, CancellationToken ct);
}

/// <summary>The kind of value in a column of a tabular mapping.</summary>
public enum TabularValueKind
{
    /// <summary>A string.</summary>
    Text,

    /// <summary><c>true</c>/<c>false</c> (also <c>1</c>/<c>0</c>, <c>yes</c>/<c>no</c>).</summary>
    Boolean,

    /// <summary>A number (invariant culture).</summary>
    Number,

    /// <summary>A list of strings, separated by <c>,</c>, <c>;</c> or <c>|</c> (references such as tags).</summary>
    List,
}

/// <summary>A column of a tabular type.</summary>
/// <param name="Field">The JSON pointer of the field in the document (its key in the hidden key row), e.g. <c>/name/default</c>.</param>
/// <param name="Header">The localised header.</param>
/// <param name="Kind">The kind of value.</param>
public sealed record TabularColumn(string Field, LocalizedName Header, TabularValueKind Kind = TabularValueKind.Text);

/// <summary>The columns of a tabular type (spec CFG §10.2). The first column is always the object id (key <c>id</c>).</summary>
/// <param name="Columns">The columns after the id.</param>
public sealed record TabularMapping(IReadOnlyList<TabularColumn> Columns);
