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
internal sealed record PlanItem(Guid Id, string Kind, IReadOnlyDictionary<string, string> Name, Guid? Location, long Version);

/// <summary>Published plans as one user gets them (spec SYN §5.2). Every node reads the database: nothing is kept in memory.</summary>
internal sealed class SynopticReader(
    ISynopticStore store, SynopticDocuments documents, IRegistryReader registry, ITypeCatalog types, IFileStore files, PlanOpening opening)
{
    public async Task<Result<(JsonObject Document, long Version)>> GetAsync(Guid id, ISight sight, CancellationToken ct)
    {
        var all = await PlansAsync(ct).ConfigureAwait(false);
        if (!all.TryGetValue(id, out var plan) || !opening.Opens(plan.Summary, sight)
            || await documents.LoadAsync(SynopticTypes.Document, id, ct).ConfigureAwait(false) is not { } document)
        {
            return Error.NotFound(SynopticErrors.NotFound, ("id", id.ToString("D")));
        }

        HashSet<Guid> present = [];
        foreach (var binding in Bindings.Of(document.Content).Where(b => b.Kind == BindingKind.File))
        {
            if ((await files.GetInfoAsync(FileId.From(binding.Id), ct).ConfigureAwait(false)).TryGetValue(out var info, out _) && info.State == FileState.Available)
            {
                present.Add(binding.Id);
            }
        }

        var view = new PlanView(sight, registry, types, other => all.TryGetValue(other, out var linked) && opening.Opens(linked.Summary, sight),
            present.Contains, PlanOpening.Covers(plan.Summary, sight));
        return (view.Of(document.Content), document.Version);
    }

    /// <summary>The plans the user may open, by id.</summary>
    public async Task<IReadOnlyList<PlanItem>> ListAsync(ISight sight, Guid? location, string? kind, string? text, CancellationToken ct) =>
    [
        .. (await PlansAsync(ct).ConfigureAwait(false))
            .Where(p => (location is null || p.Value.Summary.Location == location) && (kind is null || p.Value.Summary.Kind == kind)
                && (text is null || p.Value.Summary.Name.Values.Any(n => n.Contains(text, StringComparison.CurrentCultureIgnoreCase)))
                && opening.Opens(p.Value.Summary, sight))
            .Select(p => Item(p.Key, p.Value))
            .OrderBy(p => p.Id),
    ];

    /// <summary>The plan of a location: one placed there, else one of the nearest location above that has one.</summary>
    public async Task<PlanItem?> ForLocationAsync(LocationId location, ISight sight, CancellationToken ct)
    {
        if (!registry.GetLocation(location).IsSuccess || !sight.SeesLocation(location))
        {
            return null;
        }

        var all = await PlansAsync(ct).ConfigureAwait(false);
        foreach (var at in registry.GetAncestors(location).Select(a => a.Id).Append(location).Reverse())
        {
            var found = all.Where(p => p.Value.Summary.Location == at.Value && opening.Opens(p.Value.Summary, sight)).OrderBy(p => p.Key).Take(1).ToList();
            if (found.Count > 0)
            {
                return Item(found[0].Key, found[0].Value);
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
            .. (await PlansAsync(ct).ConfigureAwait(false))
                .Where(p => p.Value.Summary.Devices.Contains(device.Value))
                .OrderByDescending(p => p.Value.Summary.Location is { } at ? registry.GetAncestors(LocationId.From(at)).Count + 1 : 0)
                .ThenBy(p => p.Key)
                .Select(p => Item(p.Key, p.Value)),
        ];
    }

    private static PlanItem Item(Guid id, (long Version, PlanSummary Summary) plan) =>
        new(id, plan.Summary.Kind, plan.Summary.Name, plan.Summary.Location, plan.Version);

    private async Task<Dictionary<Guid, (long Version, PlanSummary Summary)>> PlansAsync(CancellationToken ct) =>
        (await store.SummariesAsync(ct).ConfigureAwait(false)).ToDictionary(s => s.Id, s => (s.Version, PlanSummary.Read(s.Summary)));
}
