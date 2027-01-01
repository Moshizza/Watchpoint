using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;

namespace Watchpoint.Configuration.Contracts;

/// <summary>The kind of access a configurable object type needs permissions for.</summary>
public enum ConfigAccess
{
    /// <summary>Reading.</summary>
    View,

    /// <summary>Changing (drafts).</summary>
    Edit,

    /// <summary>Publishing.</summary>
    Publish,
}

/// <summary>A filter of <see cref="IConfigurableObjectType.ListAsync"/>.</summary>
/// <param name="Take">The most objects to return; <see langword="null"/> for all.</param>
public sealed record ConfigListQuery(int? Take = null);

/// <summary>What the draft looks like to a type's validator: the other entries of the draft and the live objects.</summary>
public interface IDraftView
{
    /// <summary>Gets who the draft is checked for: its editor, or the publisher when it is published; <see langword="null"/> when nobody is known.</summary>
    UserId? Actor => null;

    /// <summary>
    /// Gets a value indicating whether the draft undoes or restores a version (CFG §7.3): what such a draft brings back may name
    /// things that are gone since, which a module reports as a warning and not as an error.
    /// </summary>
    bool IsRollback => false;

    /// <summary>Gets the version the draft undoes (CFG §7.3), or <see langword="null"/> when it does not undo one.</summary>
    long? UndoesVersion => null;

    /// <summary>
    /// Gets those who make the draft: its owner and whoever saved one of its entries, not those only invited; empty when nobody is known. A rule that depends on what an
    /// editor may see holds when one of them may, so that the publisher of a draft is not refused what its editor put there.
    /// </summary>
    IReadOnlyCollection<UserId> Editors => [];

    /// <summary>Gets the live document of an object, whatever the draft does to it.</summary>
    /// <param name="reference">The object.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The document, or <see langword="null"/> when there is none.</returns>
    ValueTask<ConfigDocument?> GetLiveAsync(ConfigObjectRef reference, CancellationToken ct) => ValueTask.FromResult<ConfigDocument?>(null);

    /// <summary>Gets the entries of the draft.</summary>
    IReadOnlyCollection<DraftEntry> Entries => [];

    /// <summary>Gets an object as the draft would leave it: the entry's content, or the live document.</summary>
    /// <param name="reference">The object.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The state and document of the object.</returns>
    ValueTask<DraftObjectState> GetAsync(ConfigObjectRef reference, CancellationToken ct);
}

/// <summary>Where an object comes from in a draft view.</summary>
public enum DraftObjectSource
{
    /// <summary>The object does not exist, live or in the draft.</summary>
    Missing,

    /// <summary>The draft changes (creates or updates) it: the document is the entry's.</summary>
    Draft,

    /// <summary>The draft does not touch it: the document is the live one.</summary>
    Live,

    /// <summary>The draft deletes it.</summary>
    Deleted,
}

/// <summary>An object as seen through a draft.</summary>
/// <param name="Source">Where it comes from.</param>
/// <param name="Document">The document (draft or live); <see langword="null"/> when missing or deleted.</param>
/// <param name="LiveVersion">The live version, when the object exists live.</param>
public sealed record DraftObjectState(DraftObjectSource Source, ConfigDocument? Document, long? LiveVersion);

/// <summary>The result of applying an entry (T3.02).</summary>
/// <param name="Ref">The object.</param>
/// <param name="Operation">The operation.</param>
/// <param name="NewVersion">The new version.</param>
/// <param name="Before">The document before.</param>
/// <param name="After">The document after.</param>
public sealed record AppliedEntry(ConfigObjectRef Ref, EntryOperation Operation, long NewVersion, JsonElement? Before, JsonElement? After)
{
    /// <summary>Gets how many devices or locations lost their value with a deleted custom field, for the audit; <see langword="null"/> for every other entry.</summary>
    public int? ValuesDeleted { get; init; }
}

/// <summary>
/// A kind of configuration object a module makes configurable (spec CFG §4). Modules register their types at start-up
/// (<see cref="IConfigObjectTypeRegistry"/>). The apply methods of the spec (<c>PrepareApply</c>, <c>CompleteApply</c>,
/// <c>Reload</c>) arrive with publishing (T3.02); everything here is read-only towards the live configuration.
/// </summary>
public interface IConfigurableObjectType
{
    /// <summary>Gets the type name, <c>&lt;module&gt;.&lt;object&gt;</c>.</summary>
    string Type { get; }

    /// <summary>Gets the owning module.</summary>
    [SuppressMessage("Naming", "CA1716:Identifiers should not match keywords", Justification = "Name fixed by spec CFG §4.")]
    string Module { get; }

    /// <summary>Gets the permission needed for <paramref name="access"/>.</summary>
    /// <param name="access">The access.</param>
    /// <returns>The permission code.</returns>
    PermissionCode PermissionFor(ConfigAccess access);

    /// <summary>Gets a value indicating whether documents of this type are large enough to need soft locks (T3.03).</summary>
    bool SupportsSoftLock { get; }

    /// <summary>
    /// Gets the members of the document a quick edit may change while somebody else holds the lock (spec CFG §9): what must be possible at any time,
    /// e.g. putting a device in maintenance.
    /// </summary>
    IReadOnlyList<string> LockFreeMembers => [];

    /// <summary>Gets a value indicating whether CSV/XLSX import and export is supported (T3.03).</summary>
    bool Tabular { get; }

    /// <summary>Gets the columns of CSV/XLSX import and export (T3.03), or <see langword="null"/> when the type is not <see cref="Tabular"/>.</summary>
    TabularMapping? TabularMapping => null;

    /// <summary>
    /// Gets the JSON pointer of the field that names an object across sites (T3.03), e.g. <c>/key</c> for tags and calendars, or
    /// <see langword="null"/>. An import on another site maps the objects of such types to the target's objects with the same value.
    /// </summary>
    string? ImportMatchKey => null;

    /// <summary>Gets the JSON Schema subset the documents must satisfy (see <c>DocumentSchema</c> in the spec), or <see langword="null"/> for none.</summary>
    JsonElement? Schema { get; }

    /// <summary>
    /// Gives a document the spelling this type writes, e.g. of the values of enums. A draft or a version may hold one that was written before, or by a client that
    /// spells otherwise: the configuration module asks for every document it takes in or reads back, so that what leaves the service is always spelled the same.
    /// </summary>
    /// <param name="content">The document.</param>
    /// <returns>The same document; unchanged when it is not one of this type.</returns>
    JsonElement Respell(JsonElement content) => content;

    /// <summary>Loads a live object.</summary>
    /// <param name="id">The object id.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The document, or <see langword="null"/> when it does not exist.</returns>
    Task<ConfigDocument?> LoadAsync(Guid id, CancellationToken ct);

    /// <summary>Loads several live objects. A type that reads them from a database does it with one query.</summary>
    /// <param name="ids">The object ids.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The documents, in any order; one that does not exist is absent.</returns>
    async Task<IReadOnlyList<ConfigDocument>> LoadManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var found = new List<ConfigDocument>(ids.Count);
        foreach (var id in ids)
        {
            if (await LoadAsync(id, ct).ConfigureAwait(false) is { } document)
            {
                found.Add(document);
            }
        }

        return found;
    }

    /// <summary>Lists live objects.</summary>
    /// <param name="query">The query.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The documents.</returns>
    IAsyncEnumerable<ConfigDocument> ListAsync(ConfigListQuery query, CancellationToken ct);

    /// <summary>
    /// Validates one entry in the context of the whole draft (module rules beyond the schema). Must be deterministic: the same
    /// entry and the same view give the same problems. Problems carry code, arguments and path, never message text; the
    /// framework adds the object reference.
    /// </summary>
    /// <param name="entry">The entry (never a delete).</param>
    /// <param name="draft">The draft view.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The problems.</returns>
    ValueTask<IReadOnlyList<Problem>> ValidateAsync(DraftEntry entry, IDraftView draft, CancellationToken ct);

    /// <summary>
    /// Validates what only all the entries of the type's module decide together (a last administrator, a quota). Called once per module that
    /// the draft touches, on one of its types, at every validation. The problems have no object: they are about the draft.
    /// </summary>
    /// <param name="draft">The draft view.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The problems.</returns>
    ValueTask<IReadOnlyList<Problem>> ValidateDraftAsync(IDraftView draft, CancellationToken ct) => ValueTask.FromResult<IReadOnlyList<Problem>>([]);

    /// <summary>
    /// Whether who publishes the entry must confirm it with a step-up proof (spec CFG §7.1), as for a critical command: an automation that
    /// sends critical commands does it later without anybody. Asked for entries that are valid.
    /// </summary>
    /// <param name="entry">The entry.</param>
    /// <param name="draft">The draft.</param>
    /// <param name="ct">Cancels the check.</param>
    /// <returns><see langword="true"/> when a proof is needed.</returns>
    ValueTask<bool> RequiresStepUpAsync(DraftEntry entry, IDraftView draft, CancellationToken ct) => ValueTask.FromResult(false);

    /// <summary>Returns the references a document makes to other configuration objects (for delete checks).</summary>
    /// <param name="content">The document.</param>
    /// <returns>The references.</returns>
    IReadOnlyList<ConfigObjectRef> GetReferences(JsonElement content);

    /// <summary>
    /// Returns the objects a document points at without needing them: they are mapped on import like references, but they never
    /// block a delete or a publish. The module says itself what is missing.
    /// </summary>
    /// <param name="content">The document.</param>
    /// <returns>The references.</returns>
    IReadOnlyList<ConfigObjectRef> GetSoftReferences(JsonElement content) => [];

    /// <summary>
    /// Returns the files a document uses. The draft references them while it can still be published (FIL §7); the module
    /// references those of its published versions itself, in the publish transaction.
    /// </summary>
    /// <param name="content">The document.</param>
    /// <returns>The files.</returns>
    IReadOnlyList<ConfigFileUse> GetFiles(JsonElement content) => [];

    /// <summary>Gets the name a document has for people (spec CFG §4): by default its <c>name</c>, else its <c>displayName</c>, else its <c>key</c>.</summary>
    /// <param name="content">The document.</param>
    /// <returns>The name, or <see langword="null"/> when documents of this type have none.</returns>
    LocalizedName? NameOf(JsonElement content) => DocumentName.Of(content);

    /// <summary>Gets the object whose name an object of this type goes by, e.g. the user of the grants of a user; <see langword="null"/> for its own.</summary>
    /// <param name="id">The object.</param>
    /// <returns>The other object, or <see langword="null"/>.</returns>
    ConfigObjectRef? NamedBy(Guid id) => null;

    /// <summary>Gets a value indicating whether the objects are persons: the name of a deleted one is not shown again (spec IDN §4).</summary>
    bool IsPerson => false;

    /// <summary>
    /// Gets the name of the property of the document that holds the id of the location the object is at, or
    /// <see langword="null"/> when the type has no place: grants limited to locations are then checked against it.
    /// </summary>
    string? LocationProperty => null;

    /// <summary>
    /// Gets a value indicating whether an export takes an object of this type along, as a dependency, with the exported documents that point at it
    /// (spec CFG §10.1): one that has no key another site could know it by, such as a symbol that plans are drawn with.
    /// </summary>
    bool ExportedWithReferrers => false;
}

/// <summary>The object types of the node, registered by the modules at start-up.</summary>
public interface IConfigObjectTypeRegistry
{
    /// <summary>Registers a type.</summary>
    /// <param name="type">The type.</param>
    /// <exception cref="InvalidOperationException">A type with that name is registered already.</exception>
    void Register(IConfigurableObjectType type);

    /// <summary>Gets all types, in registration order (the order publishing applies them in).</summary>
    IReadOnlyList<IConfigurableObjectType> All { get; }

    /// <summary>Finds a type.</summary>
    /// <param name="name">The type name.</param>
    /// <returns>The type, or <see langword="null"/>.</returns>
    IConfigurableObjectType? Find(string name);
}
