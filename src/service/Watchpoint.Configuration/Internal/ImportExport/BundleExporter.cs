using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Configuration.Internal.ImportExport;

/// <summary>
/// Bundle export (spec CFG §10.1). "Everything under location X" is the location, then every object that refers to an exported
/// object, transitively (sub-locations, servers and devices there, their links, rules…). Dependencies are the objects of
/// name-matched types the selection refers to (tags, tag families, calendars…), so another site can map them by key. Objects the
/// user may not view are left out; secrets are never exported.
/// </summary>
internal sealed class BundleExporter(IConfigObjectTypeRegistry types, IConfigurationAuthorizer authorizer, TimeProvider time, IConfigAudit? audit = null)
{
    public const string LocationType = "registry.location";
    public const string SiteType = "registry.site";

    public async Task<Result<ConfigBundle>> ExportAsync(ExportRequest request, UserId actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        foreach (var name in (request.Types ?? []).Concat((request.Objects ?? []).Select(o => o.Type)))
        {
            if (types.Find(name) is null)
            {
                return Error.Create(ErrorKind.Validation, ConfigurationErrors.EntryInvalid, ("reason", "unknown_type"), ("type", name));
            }
        }

        var live = await LiveAsync(ct).ConfigureAwait(false);
        var selected = new HashSet<ConfigObjectRef>();
        foreach (var name in request.Types ?? [])
        {
            selected.UnionWith(live.Keys.Where(r => r.Type == name));
        }

        foreach (var obj in request.Objects ?? [])
        {
            if (!live.ContainsKey(obj))
            {
                return Error.Create(ErrorKind.NotFound, ConfigurationErrors.EntryInvalid, ("reason", "not_found"), ("type", obj.Type), ("id", obj.Id));
            }

            selected.Add(obj);
        }

        if (request.UnderLocation is { } location)
        {
            var root = new ConfigObjectRef(LocationType, location);
            if (!live.ContainsKey(root))
            {
                return Error.Create(ErrorKind.NotFound, ConfigurationErrors.EntryInvalid, ("reason", "not_found"), ("type", LocationType), ("id", location));
            }

            AddReferrers(live, selected, root);
        }

        if (request.IncludeDependencies)
        {
            AddDependencies(live, selected);
        }

        var order = types.All.Select((t, i) => (t.Type, i)).ToDictionary(x => x.Type, x => x.i, StringComparer.Ordinal);
        List<BundleObject> objects = [];
        foreach (var reference in selected.OrderBy(r => order.GetValueOrDefault(r.Type, int.MaxValue)).ThenBy(r => r.Id))
        {
            var type = types.Find(reference.Type)!;
            if (await authorizer.IsAllowedAsync(actor, type.PermissionFor(ConfigAccess.View), reference, ct).ConfigureAwait(false))
            {
                var document = live[reference].Document;
                objects.Add(new BundleObject(reference.Type, reference.Id, document.Version, JsonPointers.StripSecrets(document.Content)));
            }
        }

        // Before the data leaves: without its trace there is no export.
        if (audit is not null)
        {
            await audit.ExportedAsync(actor, "bundle", [.. objects.Select(o => new ConfigObjectRef(o.Type, o.Id))], CancellationToken.None).ConfigureAwait(false);
        }

        return new ConfigBundle(time.GetUtcNow(), Site(live), objects);
    }

    /// <summary>Every live document with the references it makes.</summary>
    private async Task<Dictionary<ConfigObjectRef, (ConfigDocument Document, IReadOnlyList<ConfigObjectRef> References)>> LiveAsync(CancellationToken ct)
    {
        Dictionary<ConfigObjectRef, (ConfigDocument, IReadOnlyList<ConfigObjectRef>)> live = [];
        foreach (var type in types.All)
        {
            await foreach (var document in type.ListAsync(new ConfigListQuery(), ct).ConfigureAwait(false))
            {
                live[document.Ref] = (document, type.GetReferences(document.Content));
            }
        }

        return live;
    }

    private static void AddReferrers(
        Dictionary<ConfigObjectRef, (ConfigDocument Document, IReadOnlyList<ConfigObjectRef> References)> live, HashSet<ConfigObjectRef> selected, ConfigObjectRef root)
    {
        var referrers = new Dictionary<ConfigObjectRef, List<ConfigObjectRef>>();
        foreach (var (reference, (_, targets)) in live)
        {
            foreach (var target in targets)
            {
                if (!referrers.TryGetValue(target, out var list))
                {
                    referrers[target] = list = [];
                }

                list.Add(reference);
            }
        }

        var queue = new Queue<ConfigObjectRef>([root]);
        selected.Add(root);
        while (queue.TryDequeue(out var current))
        {
            foreach (var referrer in referrers.GetValueOrDefault(current) ?? [])
            {
                if (selected.Add(referrer))
                {
                    queue.Enqueue(referrer);
                }
            }
        }
    }

    private void AddDependencies(Dictionary<ConfigObjectRef, (ConfigDocument Document, IReadOnlyList<ConfigObjectRef> References)> live, HashSet<ConfigObjectRef> selected)
    {
        var queue = new Queue<ConfigObjectRef>(selected);
        while (queue.TryDequeue(out var current))
        {
            foreach (var target in live.TryGetValue(current, out var entry) ? entry.References : [])
            {
                if (live.ContainsKey(target) && types.Find(target.Type)?.ImportMatchKey is not null && selected.Add(target))
                {
                    queue.Enqueue(target);
                }
            }
        }
    }

    private static BundleSite Site(Dictionary<ConfigObjectRef, (ConfigDocument Document, IReadOnlyList<ConfigObjectRef> References)> live)
    {
        var site = live.Values.Select(v => v.Document).Where(d => d.Ref.Type == SiteType).OrderBy(d => d.Ref.Id).FirstOrDefault();
        return site is null
            ? new BundleSite(Guid.Empty, string.Empty)
            : new BundleSite(site.Ref.Id, JsonPointers.TryGet(site.Content, "/name/default", out var name) && name.ValueKind == System.Text.Json.JsonValueKind.String ? name.GetString()! : string.Empty);
    }
}
