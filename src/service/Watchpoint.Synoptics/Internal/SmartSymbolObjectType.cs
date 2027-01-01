using System.Text.Json;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Synoptics.Contracts;
using Watchpoint.Synoptics.Internal.Reading;

namespace Watchpoint.Synoptics.Internal;

/// <summary>
/// The smart symbols of the site (spec SYN §10): a group of elements with named slots, and no device of its own, so that a
/// symbol says nothing about the site to whoever may see it.
/// </summary>
internal sealed class SmartSymbolObjectType(SynopticDocuments documents, SynopticsSettings settings, PlanIndex index) : IConfigurableObjectType
{
    public string Type => SynopticTypes.SmartSymbol;

    public string Module => SynopticTypes.Module;

    public bool SupportsSoftLock => false;

    public bool Tabular => false;

    public JsonElement? Schema => null;

    public bool ExportedWithReferrers => true;

    public PermissionCode PermissionFor(ConfigAccess access) => SynopticPermissions.For(access);

    public Task<ConfigDocument?> LoadAsync(Guid id, CancellationToken ct) => documents.LoadAsync(Type, id, ct);

    public Task<IReadOnlyList<ConfigDocument>> LoadManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) => documents.LoadManyAsync(Type, ids, ct);

    public IAsyncEnumerable<ConfigDocument> ListAsync(ConfigListQuery query, CancellationToken ct)
    {
        var all = documents.ListAsync(Type, ct);
        return query?.Take is { } take ? all.Take(take) : all;
    }

    public async ValueTask<IReadOnlyList<Problem>> ValidateAsync(DraftEntry entry, IDraftView draft, CancellationToken ct)
    {
        if (entry.Operation == EntryOperation.Delete)
        {
            var plans = await PlansAsync(entry.Ref.Id, draft, ct).ConfigureAwait(false);
            return plans.Count == 0 ? [] : [Warning(SynopticErrors.SymbolInUse, string.Empty, ("plans", plans.Count))];
        }

        var content = entry.Content!.Value;
        if (System.Text.Encoding.UTF8.GetByteCount(content.GetRawText()) > settings.MaxDocumentBytes)
        {
            return [Problem(SynopticErrors.DocumentTooLarge, string.Empty, ("limit", "bytes"))];
        }

        var violations = SynopticSchema.ValidateSmartSymbol(content);
        if (violations.Count > 0)
        {
            return [.. violations.Select(v => Problem(SynopticErrors.DocumentInvalid, v.Path, ("reason", "schema"), ("keyword", v.Keyword)))];
        }

        List<Problem> problems = [];
        if (Guid.Parse(Bindings.Text(content, "id")!) != entry.Ref.Id)
        {
            problems.Add(Problem(SynopticErrors.DocumentInvalid, "/id", ("reason", "id_mismatch")));
        }

        problems.AddRange(Slots(content, string.Empty));
        if (problems.Count == 0)
        {
            var empty = (await PlansAsync(entry.Ref.Id, draft, ct).ConfigureAwait(false))
                .Count(plan => Bindings.Items(plan, "elements").Any(e => Uses(e, entry.Ref.Id) && EmptySlots(content, e).Any()));
            if (empty > 0)
            {
                problems.Add(Warning(SynopticErrors.SlotEmptyInPlans, "/parameters", ("plans", empty)));
            }
        }

        return problems;
    }

    /// <summary>The slots of a definition that an instance does not fill.</summary>
    public static IEnumerable<string> EmptySlots(JsonElement definition, JsonElement instance)
    {
        var given = Bindings.Object(instance, "parameters");
        foreach (var name in Bindings.Items(definition, "parameters").Select(p => Bindings.Text(p, "name")!))
        {
            if (given is not { } filled || !filled.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
            {
                yield return name;
            }
        }
    }

    private static bool Uses(JsonElement element, Guid symbol) => Guid.TryParse(Bindings.Text(element, "definition"), out var id) && id == symbol;

    /// <summary>The published plans that use the symbol, as they are after the draft; one that the draft itself changes says so itself.</summary>
    private async Task<List<JsonElement>> PlansAsync(Guid symbol, IDraftView draft, CancellationToken ct)
    {
        List<Guid> left = [];
        foreach (var id in (await index.AllAsync(ct).ConfigureAwait(false)).Where(p => p.Value.Summary.Symbols.Contains(symbol)).Select(p => p.Key))
        {
            if ((await draft.GetAsync(new ConfigObjectRef(SynopticTypes.Document, id), ct).ConfigureAwait(false)).Source == DraftObjectSource.Live)
            {
                left.Add(id);
            }
        }

        return left.Count == 0 ? [] : [.. (await documents.LoadManyAsync(SynopticTypes.Document, left, ct).ConfigureAwait(false)).Select(d => d.Content)];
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

    private static Problem Warning(string code, string path, params (string Name, object? Value)[] args) =>
        new(ProblemSeverity.Warning, code, args.ToDictionary(a => a.Name, a => a.Value, StringComparer.Ordinal), null, path, []);

    private static Problem Problem(string code, string path, params (string Name, object? Value)[] args) =>
        new(ProblemSeverity.Error, code, args.ToDictionary(a => a.Name, a => a.Value, StringComparer.Ordinal), null, path, []);
}
