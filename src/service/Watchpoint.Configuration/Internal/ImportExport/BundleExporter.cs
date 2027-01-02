using System.Text.Json;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Configuration.Internal.ImportExport;

/// <summary>
/// Bundle export (spec CFG §10.1). "Everything under location X" is the location, then every object that refers to an exported
/// object or is placed at an exported location, transitively (sub-locations, servers and devices there, their links, rules, plans…).
/// Dependencies are the objects of name-matched types the selection refers to (tags, tag families, calendars…), so another site can
/// map them by key, and those of types that go with what points at them (smart symbols). Objects the user may not view are left
/// out, which the bundle says without naming them; secrets are never exported.
/// </summary>
internal sealed class BundleExporter(IConfigObjectTypeRegistry types, IConfigurationAuthorizer authorizer, TimeProvider time, IConfigAudit? audit = null, IFileStore? files = null)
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
        var ofScripts = TakeOutOfScripts(live);
        var selected = new HashSet<ConfigObjectRef>();
        foreach (var name in request.Types ?? [])
        {
            selected.UnionWith(live.Keys.Where(r => r.Type == name));
        }

        foreach (var obj in request.Objects ?? [])
        {
            if (ofScripts.Contains(obj))
            {
                continue;
            }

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

        var (exported, leftOut) = await VisibleAsync(live, selected, request.IncludeDependencies, actor, ct).ConfigureAwait(false);
        var order = types.All.Select((t, i) => (t.Type, i)).ToDictionary(x => x.Type, x => x.i, StringComparer.Ordinal);
        List<BundleObject> objects = [];
        foreach (var reference in exported.OrderBy(r => order.GetValueOrDefault(r.Type, int.MaxValue)).ThenBy(r => r.Id))
        {
            var document = live[reference].Document;
            objects.Add(new BundleObject(reference.Type, reference.Id, document.Version, JsonPointers.StripSecrets(document.Content)));
        }

        if (!(await FilesAsync(objects, ct).ConfigureAwait(false)).TryGetValue(out var used, out var unavailable))
        {
            return unavailable;
        }

        var bundle = new ConfigBundle(time.GetUtcNow(), Site(live), objects) { Files = used, Incomplete = leftOut || (request.Objects ?? []).Any(ofScripts.Contains) };
        if (used.Count > 0 && !BundlePackage.Fits(bundle, ConfigBundleJson.Write(bundle).LongLength))
        {
            return BundlePackage.TooLarge();
        }

        // Before the data leaves: without its trace there is no export.
        if (audit is not null)
        {
            await audit.ExportedAsync(actor, "bundle", [.. objects.Select(o => new ConfigObjectRef(o.Type, o.Id))], CancellationToken.None).ConfigureAwait(false);
        }

        return bundle;
    }

    /// <summary>
    /// The files the documents use, each once: whoever may see a document may see its files. A file that is gone, or is not of the kind the
    /// document needs, is only named; with no other there is nothing to add to the documents.
    /// </summary>
    private async Task<Result<IReadOnlyList<BundleFile>>> FilesAsync(IReadOnlyList<BundleObject> objects, CancellationToken ct)
    {
        Dictionary<Guid, BundleFile> found = [];
        HashSet<ConfigFileUse> asked = [];
        if (files is null)
        {
            return found.Values.ToList();
        }

        foreach (var obj in objects)
        {
            foreach (var use in types.Find(obj.Type)!.GetFiles(obj.Content))
            {
                if (!asked.Add(use) || (found.TryGetValue(use.File, out var known) && !known.Missing))
                {
                    continue;
                }

                var id = FileId.From(use.File);
                if (!(await files.GetInfoAsync(id, ct).ConfigureAwait(false)).TryGetValue(out var info, out _) || info.State != FileState.Available || !use.Takes(info.Category.Code))
                {
                    found[use.File] = new BundleFile(use.File, string.Empty, string.Empty, use.Categories[0], 0, string.Empty, Missing: true);
                    continue;
                }

                // Asked before the first byte leaves: a ZIP that has begun cannot say why it ends.
                if (!(await files.OpenAsync(id, info.Size == 0 ? null : new ByteRange(0, 1), ct).ConfigureAwait(false)).TryGetValue(out var content, out _))
                {
                    return Error.Unavailable(ConfigurationErrors.ExportFileUnavailable, ("document", BundleFiles.NameOf(obj, SupportedCultures.Default)), ("file", info.Name));
                }

                await content.DisposeAsync().ConfigureAwait(false);
                found[use.File] = new BundleFile(use.File, info.Name, info.ContentType, info.Category.Code, info.Size, info.Sha256);
            }
        }

        return found.Values.All(f => f.Missing) ? new List<BundleFile>() : found.Values.ToList();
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

    /// <summary>
    /// Takes the devices out that scripts define, with their servers and links: the script is their source, and defines them again where it goes (SCR §8).
    /// </summary>
    /// <returns>What was taken out.</returns>
    private static HashSet<ConfigObjectRef> TakeOutOfScripts(Dictionary<ConfigObjectRef, (ConfigDocument Document, IReadOnlyList<ConfigObjectRef> References)> live)
    {
        HashSet<ConfigObjectRef> gone = [.. live.Values.Select(v => v.Document)
            .Where(d => d.Ref.Type == "registry.server" && Text(d, "type")?.StartsWith(ScriptServers.Type + "@", StringComparison.Ordinal) == true).Select(d => d.Ref)];
        if (gone.Count > 0)
        {
            gone.UnionWith(live.Where(v => v.Key.Type == "registry.device" && v.Value.References.Any(gone.Contains)).Select(v => v.Key).ToList());
            gone.UnionWith(live.Where(v => v.Key.Type == "registry.link" && v.Value.References.Any(gone.Contains)).Select(v => v.Key).ToList());
            foreach (var reference in gone)
            {
                live.Remove(reference);
            }
        }

        return gone;
    }

    private static string? Text(ConfigDocument document, string field) =>
        document.Content.ValueKind == JsonValueKind.Object && document.Content.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private void AddReferrers(
        Dictionary<ConfigObjectRef, (ConfigDocument Document, IReadOnlyList<ConfigObjectRef> References)> live, HashSet<ConfigObjectRef> selected, ConfigObjectRef root)
    {
        var referrers = new Dictionary<ConfigObjectRef, List<ConfigObjectRef>>();
        foreach (var (reference, (document, targets)) in live)
        {
            foreach (var target in Place(document) is { } place ? targets.Append(place).Distinct() : targets)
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

    /// <summary>The location a document is at (<see cref="IConfigurableObjectType.LocationProperty"/>).</summary>
    private ConfigObjectRef? Place(ConfigDocument document) =>
        types.Find(document.Ref.Type)!.LocationProperty is { } property && document.Content.ValueKind == JsonValueKind.Object
        && document.Content.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String && value.TryGetGuid(out var id)
            ? new ConfigObjectRef(LocationType, id)
            : null;

    /// <summary>
    /// What the user may view of the selection, with what that depends on; and whether anything was left out. An object that is left out brings
    /// nothing along: its dependencies would tell of it.
    /// </summary>
    private async Task<(HashSet<ConfigObjectRef> Exported, bool LeftOut)> VisibleAsync(
        Dictionary<ConfigObjectRef, (ConfigDocument Document, IReadOnlyList<ConfigObjectRef> References)> live, HashSet<ConfigObjectRef> selected, bool dependencies, UserId actor,
        CancellationToken ct)
    {
        HashSet<ConfigObjectRef> exported = [], asked = [.. selected];
        var queue = new Queue<ConfigObjectRef>(selected);
        while (queue.TryDequeue(out var current))
        {
            var type = types.Find(current.Type)!;
            if (!await authorizer.IsAllowedAsync(actor, type.PermissionFor(ConfigAccess.View), current, ct).ConfigureAwait(false))
            {
                continue;
            }

            exported.Add(current);
            if (!dependencies)
            {
                continue;
            }

            var (document, references) = live[current];
            foreach (var target in references.Where(r => types.Find(r.Type)?.ImportMatchKey is not null)
                .Concat(type.GetSoftReferences(document.Content).Where(r => types.Find(r.Type)?.ExportedWithReferrers == true)))
            {
                if (live.ContainsKey(target) && asked.Add(target))
                {
                    queue.Enqueue(target);
                }
            }
        }

        return (exported, exported.Count < asked.Count);
    }

    private static BundleSite Site(Dictionary<ConfigObjectRef, (ConfigDocument Document, IReadOnlyList<ConfigObjectRef> References)> live)
    {
        var site = live.Values.Select(v => v.Document).Where(d => d.Ref.Type == SiteType).OrderBy(d => d.Ref.Id).FirstOrDefault();
        return site is null
            ? new BundleSite(Guid.Empty, string.Empty)
            : new BundleSite(site.Ref.Id, JsonPointers.TryGet(site.Content, "/name/default", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString()! : string.Empty);
    }
}
