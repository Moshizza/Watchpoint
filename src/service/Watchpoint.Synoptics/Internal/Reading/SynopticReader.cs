using System.Text.Json.Nodes;
using Watchpoint.Files.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Model.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Synoptics.Contracts;
using Watchpoint.Synoptics.Internal.Storage;

namespace Watchpoint.Synoptics.Internal.Reading;

/// <summary>A plan in a list.</summary>
internal sealed record PlanItem(Guid Id, string Kind, IReadOnlyDictionary<string, string> Name, Guid? Location, long Version, bool Thumbnail);

/// <summary>Published plans as one user gets them (spec SYN §5.2). Every node asks the database what is published.</summary>
internal sealed class SynopticReader(
    ISynopticStore store, PlanIndex index, SynopticDocuments documents, IRegistryReader registry, ITypeCatalog types, IFileStore files, PlanOpening opening)
{
    /// <summary>The member of an answer that holds the smart symbols of the site. No document has it.</summary>
    public const string Library = "librarySymbols";

    public async Task<Result<(JsonObject Document, long Version)>> GetAsync(Guid id, ISight sight, CancellationToken ct)
    {
        var own = await PlansAsync([id], ct).ConfigureAwait(false);
        if (!own.TryGetValue(id, out var plan) || !opening.Opens(plan.Summary, sight)
            || await documents.LoadAsync(SynopticTypes.Document, id, ct).ConfigureAwait(false) is not { } document)
        {
            return Error.NotFound(SynopticErrors.NotFound, ("id", id.ToString("D")));
        }

        var bound = Bindings.Of(document.Content).Where(b => b.Kind is BindingKind.Synoptic or BindingKind.File).ToList();
        var links = bound.Where(b => b.Kind == BindingKind.Synoptic).Select(b => b.Id).ToHashSet();
        var linked = links.Count == 0 ? [] : await PlansAsync(links, ct).ConfigureAwait(false);

        HashSet<Guid> present = [];
        foreach (var binding in bound.Where(b => b.Kind == BindingKind.File).DistinctBy(b => b.Id))
        {
            if ((await files.GetInfoAsync(FileId.From(binding.Id), ct).ConfigureAwait(false)).TryGetValue(out var info, out _) && info.State == FileState.Available)
            {
                present.Add(binding.Id);
            }
        }

        var view = new PlanView(sight, registry, types, linked.ContainsKey, other => linked.TryGetValue(other, out var to) && opening.Opens(to.Summary, sight),
            present.Contains, PlanOpening.Covers(plan.Summary, sight));
        var seen = view.Of(document.Content);
        await AddLibraryAsync(seen, ct).ConfigureAwait(false);
        return (seen, document.Version);
    }

    /// <summary>
    /// Gives the published smart symbols of the site that what is left of the plan uses, beside those the plan itself holds
    /// (spec SYN §10): a changed symbol changes what is read, and so every open plan with it (§7.4).
    /// </summary>
    private async Task AddLibraryAsync(JsonObject plan, CancellationToken ct)
    {
        var own = (plan["smartSymbols"] as JsonArray ?? []).Select(d => (string?)d!["id"]).ToHashSet(StringComparer.Ordinal);
        var used = plan["elements"]!.AsArray().Select(e => (string?)e!["definition"]).Where(d => !own.Contains(d))
            .Select(d => Guid.TryParse(d, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).ToHashSet();
        if (used.Count == 0)
        {
            return;
        }

        var found = await documents.LoadManyAsync(SynopticTypes.SmartSymbol, used, ct).ConfigureAwait(false);
        if (found.Count > 0)
        {
            plan[Library] = new JsonArray([.. found.OrderBy(d => d.Ref.Id).Select(d => (JsonNode)JsonObject.Create(d.Content)!)]);
        }
    }

    /// <summary>The small picture of a plan the user may open.</summary>
    public async Task<Result<byte[]>> ThumbnailAsync(Guid id, ISight sight, CancellationToken ct) =>
        (await PlansAsync([id], ct).ConfigureAwait(false)).TryGetValue(id, out var plan) && opening.Opens(plan.Summary, sight)
        && await store.ThumbnailAsync(id, ct).ConfigureAwait(false) is { } png
            ? png
            : Error.NotFound(SynopticErrors.NotFound, ("id", id.ToString("D")));

    /// <summary>The plans the user may open, by id.</summary>
    public async Task<IReadOnlyList<PlanItem>> ListAsync(ISight sight, Guid? location, string? kind, string? text, CancellationToken ct) =>
    [
        .. (await index.AllAsync(ct).ConfigureAwait(false))
            .Where(p => (location is null || (p.Value.Summary.Location == location && sight.SeesLocation(LocationId.From(location.Value)))) && (kind is null || p.Value.Summary.Kind == kind)
                && (text is null || p.Value.Summary.Name.Values.Any(n => n.Contains(text, StringComparison.CurrentCultureIgnoreCase)))
                && opening.Opens(p.Value.Summary, sight))
            .Select(p => Item(p.Key, p.Value, sight))
            .OrderBy(p => p.Id),
    ];

    /// <summary>The plan of a location: one placed there, else one of the nearest location above that has one.</summary>
    public async Task<PlanItem?> ForLocationAsync(LocationId location, ISight sight, CancellationToken ct)
    {
        if (!registry.GetLocation(location).IsSuccess || !sight.SeesLocation(location))
        {
            return null;
        }

        var all = await index.AllAsync(ct).ConfigureAwait(false);
        foreach (var at in registry.GetAncestors(location).Select(a => a.Id).Append(location).Reverse())
        {
            var found = all.Where(p => p.Value.Summary.Location == at.Value && opening.Opens(p.Value.Summary, sight)).OrderBy(p => p.Key).Take(1).ToList();
            if (found.Count > 0)
            {
                return Item(found[0].Key, found[0].Value, sight);
            }
        }

        return null;
    }

    /// <summary>The plans that show the device, the one placed deepest first; none for a device the user does not see.</summary>
    public async Task<IReadOnlyList<PlanItem>> ForDeviceAsync(DeviceId device, ISight sight, CancellationToken ct)
    {
        if (!registry.GetDevice(device).IsSuccess || !sight.Sees(device))
        {
            return [];
        }

        return
        [
            .. (await index.AllAsync(ct).ConfigureAwait(false))
                .Where(p => p.Value.Summary.Devices.Contains(device.Value))
                .OrderByDescending(p => p.Value.Summary.Location is { } at ? registry.GetAncestors(LocationId.From(at)).Count + 1 : 0)
                .ThenBy(p => p.Key)
                .Select(p => Item(p.Key, p.Value, sight)),
        ];
    }

    /// <summary>A plan as a list gives it: its location only to someone who sees that location.</summary>
    private static PlanItem Item(Guid id, (long Version, PlanSummary Summary) plan, ISight sight) =>
        new(id, plan.Summary.Kind, plan.Summary.Name, plan.Summary.Location is { } at && sight.SeesLocation(LocationId.From(at)) ? at : null, plan.Version, plan.Summary.Thumbnail);

    private async Task<Dictionary<Guid, (long Version, PlanSummary Summary)>> PlansAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        (await store.SummariesAsync(ids, ct).ConfigureAwait(false)).ToDictionary(s => s.Id, s => (s.Version, PlanSummary.Read(s.Summary)));
}
