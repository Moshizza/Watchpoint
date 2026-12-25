using System.Runtime.CompilerServices;
using System.Text.Json;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Configuration.Adapters;

/// <summary>A reference a document makes: the JSON pointer of a UUID string (or an array of UUID strings) and the type of the object it names.</summary>
/// <param name="FieldPath">The JSON pointer, e.g. <c>/locationId</c> or <c>/tags</c>; <c>*</c> stands for every item of an array, e.g. <c>/holidaySets/*/set</c>.</param>
/// <param name="TargetType">The object type, e.g. <c>registry.location</c>.</param>
public sealed record ReferenceRule(string FieldPath, string TargetType);

/// <summary>The permissions of an object type: codes of the catalogue (spec RGT §4.1), written out so that ARCH-11 finds them.</summary>
/// <param name="View">Reading.</param>
/// <param name="Edit">Changing in a draft.</param>
public sealed record ObjectTypePermissions(PermissionCode View, PermissionCode Edit)
{
    /// <summary>Publishing: one permission for all types.</summary>
    public static readonly PermissionCode Publish = PermissionCode.FromTrusted("config.publish");
}

/// <summary>The description of a configurable object type of a module: permissions, schema, references, and the module-specific validator.</summary>
/// <param name="Type">The type name.</param>
/// <param name="Module">The module.</param>
/// <param name="Permissions">The permissions to view and edit; publishing is <see cref="ObjectTypePermissions.Publish"/> for every type.</param>
/// <param name="SchemaJson">The document schema (subset of <c>DocumentSchema</c>).</param>
/// <param name="References">The references the document makes.</param>
public sealed record ObjectTypeDefinition(string Type, string Module, ObjectTypePermissions Permissions, string SchemaJson, IReadOnlyList<ReferenceRule> References)
{
    /// <summary>Gets a value indicating whether the type needs soft locks (large documents).</summary>
    public bool SupportsSoftLock { get; init; }

    /// <summary>Gets the members a quick edit may change under somebody else's lock.</summary>
    public IReadOnlyList<string> LockFreeMembers { get; init; } = [];

    /// <summary>Gets a value indicating whether CSV/XLSX import and export is supported.</summary>
    public bool Tabular { get; init; }

    /// <summary>Gets the columns of CSV/XLSX import and export, when <see cref="Tabular"/>.</summary>
    public TabularMapping? Mapping { get; init; }

    /// <summary>Gets the JSON pointer of the field that names an object across sites (import on another site), or <see langword="null"/>.</summary>
    public string? MatchKey { get; init; }

    /// <summary>Gets a value indicating whether the objects are persons.</summary>
    public bool IsPerson { get; init; }

    /// <summary>Gets a module rule beyond the schema, or <see langword="null"/>.</summary>
    public Func<DraftEntry, IDraftView, CancellationToken, ValueTask<IReadOnlyList<Problem>>>? Rule { get; init; }

    /// <summary>Gets the rule of the module on all its entries together, or <see langword="null"/>.</summary>
    public Func<IDraftView, CancellationToken, ValueTask<IReadOnlyList<Problem>>>? DraftRule { get; init; }

    /// <summary>Gets whether publishing an entry needs a step-up proof, or <see langword="null"/> when it never does.</summary>
    public Func<DraftEntry, IDraftView, CancellationToken, ValueTask<bool>>? StepUp { get; init; }
}

/// <summary>
/// A configurable object type described by an <see cref="ObjectTypeDefinition"/> and reading its live documents from an
/// <see cref="IConfigDocumentSource"/>: the adapter of a module whose own service is not document-oriented. References are
/// extracted by the declared JSON pointers; validation is the schema plus the module's rule.
/// </summary>
public sealed class DocumentObjectType : IConfigurableObjectType
{
    private readonly ObjectTypeDefinition _definition;
    private readonly IConfigDocumentSource _source;

    /// <summary>Initializes a new instance of the <see cref="DocumentObjectType"/> class.</summary>
    /// <param name="definition">The definition.</param>
    /// <param name="source">The live documents.</param>
    public DocumentObjectType(ObjectTypeDefinition definition, IConfigDocumentSource source)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(source);
        _definition = definition;
        _source = source;
        Schema = JsonDocument.Parse(definition.SchemaJson).RootElement.Clone();
    }

    /// <inheritdoc />
    public string Type => _definition.Type;

    /// <inheritdoc />
    public string Module => _definition.Module;

    /// <inheritdoc />
    public bool SupportsSoftLock => _definition.SupportsSoftLock;

    /// <inheritdoc />
    public IReadOnlyList<string> LockFreeMembers => _definition.LockFreeMembers;

    /// <inheritdoc />
    public bool Tabular => _definition.Tabular;

    /// <inheritdoc />
    public TabularMapping? TabularMapping => _definition.Mapping;

    /// <inheritdoc />
    public string? ImportMatchKey => _definition.MatchKey;

    /// <inheritdoc />
    public bool IsPerson => _definition.IsPerson;

    /// <inheritdoc />
    public JsonElement? Schema { get; }

    /// <inheritdoc />
    public PermissionCode PermissionFor(ConfigAccess access) => access switch
    {
        ConfigAccess.View => _definition.Permissions.View,
        ConfigAccess.Edit => _definition.Permissions.Edit,
        _ => ObjectTypePermissions.Publish,
    };

    /// <inheritdoc />
    public Task<ConfigDocument?> LoadAsync(Guid id, CancellationToken ct) => _source.LoadAsync(Type, id, ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<ConfigDocument>> LoadManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) => _source.LoadManyAsync(Type, ids, ct);

    /// <inheritdoc />
    public IAsyncEnumerable<ConfigDocument> ListAsync(ConfigListQuery query, CancellationToken ct) => TakeAsync(_source.ListAsync(Type, ct), query?.Take, ct);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<Problem>> ValidateAsync(DraftEntry entry, IDraftView draft, CancellationToken ct) =>
        _definition.Rule is { } rule ? rule(entry, draft, ct) : ValueTask.FromResult<IReadOnlyList<Problem>>([]);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<Problem>> ValidateDraftAsync(IDraftView draft, CancellationToken ct) =>
        _definition.DraftRule is { } rule ? rule(draft, ct) : ValueTask.FromResult<IReadOnlyList<Problem>>([]);

    /// <inheritdoc />
    public ValueTask<bool> RequiresStepUpAsync(DraftEntry entry, IDraftView draft, CancellationToken ct) =>
        _definition.StepUp is { } needed ? needed(entry, draft, ct) : ValueTask.FromResult(false);

    /// <inheritdoc />
    public IReadOnlyList<ConfigObjectRef> GetReferences(JsonElement content)
    {
        List<ConfigObjectRef> references = [];
        foreach (var rule in _definition.References)
        {
            foreach (var value in Values(content, rule.FieldPath.Split('/', StringSplitOptions.RemoveEmptyEntries)))
            {
                var items = value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToList() : [value];
                foreach (var item in items)
                {
                    if (item.ValueKind == JsonValueKind.String && Guid.TryParseExact(item.GetString(), "D", out var id))
                    {
                        references.Add(new ConfigObjectRef(rule.TargetType, id));
                    }
                }
            }
        }

        return references;
    }

    private static async IAsyncEnumerable<ConfigDocument> TakeAsync(IAsyncEnumerable<ConfigDocument> source, int? take, [EnumeratorCancellation] CancellationToken ct)
    {
        var count = 0;
        await foreach (var document in source.WithCancellation(ct).ConfigureAwait(false))
        {
            if (take is { } limit && count++ >= limit)
            {
                yield break;
            }

            yield return document;
        }
    }

    /// <summary>The values a pointer names, <c>*</c> naming every item of an array.</summary>
    private static IEnumerable<JsonElement> Values(JsonElement root, ReadOnlyMemory<string> pointer)
    {
        if (pointer.IsEmpty)
        {
            return [root];
        }

        var token = pointer.Span[0];
        if (token == "*")
        {
            return root.ValueKind == JsonValueKind.Array ? root.EnumerateArray().SelectMany(item => Values(item, pointer[1..])) : [];
        }

        return root.ValueKind == JsonValueKind.Object && root.TryGetProperty(token, out var value) ? Values(value, pointer[1..]) : [];
    }
}
