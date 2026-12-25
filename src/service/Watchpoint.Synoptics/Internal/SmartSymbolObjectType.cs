using System.Text.Json;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Synoptics.Contracts;

namespace Watchpoint.Synoptics.Internal;

/// <summary>
/// The smart symbols of the site (spec SYN §10): a group of elements with named slots, and no device of its own, so that a
/// symbol says nothing about the site to whoever may see it.
/// </summary>
internal sealed class SmartSymbolObjectType(SynopticDocuments documents, SynopticsSettings settings) : IConfigurableObjectType
{
    public string Type => SynopticTypes.SmartSymbol;

    public string Module => SynopticTypes.Module;

    public bool SupportsSoftLock => false;

    public bool Tabular => false;

    public JsonElement? Schema => null;

    public PermissionCode PermissionFor(ConfigAccess access) => SynopticPermissions.For(access);

    public Task<ConfigDocument?> LoadAsync(Guid id, CancellationToken ct) => documents.LoadAsync(Type, id, ct);

    public Task<IReadOnlyList<ConfigDocument>> LoadManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) => documents.LoadManyAsync(Type, ids, ct);

    public IAsyncEnumerable<ConfigDocument> ListAsync(ConfigListQuery query, CancellationToken ct)
    {
        var all = documents.ListAsync(Type, ct);
        return query?.Take is { } take ? all.Take(take) : all;
    }

    public ValueTask<IReadOnlyList<Problem>> ValidateAsync(DraftEntry entry, IDraftView draft, CancellationToken ct)
    {
        if (entry.Operation == EntryOperation.Delete)
        {
            return ValueTask.FromResult<IReadOnlyList<Problem>>([]);
        }

        var content = entry.Content!.Value;
        if (System.Text.Encoding.UTF8.GetByteCount(content.GetRawText()) > settings.MaxDocumentBytes)
        {
            return ValueTask.FromResult<IReadOnlyList<Problem>>([Problem(SynopticErrors.DocumentTooLarge, string.Empty, ("limit", "bytes"))]);
        }

        var violations = SynopticSchema.ValidateSmartSymbol(content);
        if (violations.Count > 0)
        {
            return ValueTask.FromResult<IReadOnlyList<Problem>>(
                [.. violations.Select(v => Problem(SynopticErrors.DocumentInvalid, v.Path, ("reason", "schema"), ("keyword", v.Keyword)))]);
        }

        List<Problem> problems = [];
        if (Guid.Parse(Bindings.Text(content, "id")!) != entry.Ref.Id)
        {
            problems.Add(Problem(SynopticErrors.DocumentInvalid, "/id", ("reason", "id_mismatch")));
        }

        problems.AddRange(Slots(content, string.Empty));
        return ValueTask.FromResult<IReadOnlyList<Problem>>(problems);
    }

    /// <summary>Every slot an element of a definition names is a parameter of the kind it needs.</summary>
    public static IEnumerable<Problem> Slots(JsonElement definition, string path)
    {
        Dictionary<string, string> parameters = new(StringComparer.Ordinal);
        foreach (var parameter in Bindings.Items(definition, "parameters"))
        {
            parameters.TryAdd(Bindings.Text(parameter, "name")!, Bindings.Text(parameter, "kind")!);
        }

        var index = 0;
        foreach (var element in Bindings.Items(definition, "elements"))
        {
            var at = path + "/elements/" + index++;
            foreach (var (field, kind) in new[] { ("device", "device"), ("text", "text") })
            {
                if (Bindings.Text(element, field) is { } slot && parameters.GetValueOrDefault(slot[1..]) != kind)
                {
                    yield return Problem(SynopticErrors.DocumentInvalid, at + "/" + field, ("reason", "slot_unknown"));
                }
            }
        }
    }

    public IReadOnlyList<ConfigObjectRef> GetReferences(JsonElement content) => [];

    private static Problem Problem(string code, string path, params (string Name, object? Value)[] args) =>
        new(ProblemSeverity.Error, code, args.ToDictionary(a => a.Name, a => a.Value, StringComparer.Ordinal), null, path, []);
}
