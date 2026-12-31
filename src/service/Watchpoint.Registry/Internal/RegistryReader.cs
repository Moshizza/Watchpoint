using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Model.Contracts;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Registry.Internal;

internal sealed class RegistryReader : IRegistryReader
{
    private readonly Func<RegistrySnapshot> _snapshotProvider;
    private readonly DeviceEnrichmentCache? _enrichmentCache;
    private readonly RegistryChangeFeed? _feed;
    private readonly ITypeCatalog? _catalog;

    public RegistryReader(Func<RegistrySnapshot> snapshotProvider, DeviceEnrichmentCache? enrichmentCache = null, RegistryChangeFeed? feed = null, ITypeCatalog? catalog = null)
    {
        _catalog = catalog;
        _snapshotProvider = snapshotProvider;
        _enrichmentCache = enrichmentCache;
        _feed = feed;
    }

    private RegistrySnapshot Snapshot => _snapshotProvider();

    public long Revision => Snapshot.Revision;

    public Site Site => Snapshot.Site;

    public event EventHandler<RegistryChangedEventArgs>? Changed
    {
        add { if (_feed != null) _feed.Changed += value; }
        remove { if (_feed != null) _feed.Changed -= value; }
    }

    public Result<Location> GetLocation(LocationId id) =>
        Snapshot.Locations.TryGetValue(id, out var loc) ? loc : RegistryErrors.LocationNotFound(id.Value.ToString());

    public IReadOnlyList<Location> GetLocationTree() => Snapshot.LocationTree;

    public IReadOnlyList<Location> GetAncestors(LocationId id)
    {
        var snapshot = Snapshot;
        if (!snapshot.Locations.TryGetValue(id, out var location))
        {
            return [];
        }

        var ancestors = new List<Location>();
        var current = location;
        while (current.ParentId != null && snapshot.Locations.TryGetValue(current.ParentId.Value, out var parent))
        {
            ancestors.Add(parent);
            current = parent;
        }

        ancestors.Reverse();
        return ancestors;
    }

    public Result<Server> GetServer(ServerId id) =>
        Snapshot.Servers.TryGetValue(id, out var s) ? s : RegistryErrors.ServerNotFound(id.Value.ToString());

    public Result<Device> GetDevice(DeviceId id) =>
        Snapshot.Devices.TryGetValue(id, out var d) ? d : RegistryErrors.DeviceNotFound(id.Value.ToString());

    public Result<Device> FindDeviceByNativeId(ServerId server, string nativeId) =>
        Snapshot.DevicesByServerAndNative.TryGetValue((server, nativeId), out var d) ? d : RegistryErrors.DeviceNotFound(nativeId);

    public IReadOnlyList<Server> GetServersOfConnection(ConnectionId connection) =>
        Snapshot.ServersByConnection.TryGetValue(connection, out var list) ? list : [];

    public IReadOnlyList<Device> GetChildren(DeviceId parent) =>
        Snapshot.DevicesByParent.TryGetValue(parent, out var list) ? list : [];

    public IReadOnlyList<DeviceLink> GetLinks(DeviceId device, LinkKind? kind = null, LinkDirection direction = LinkDirection.Both)
    {
        var snapshot = Snapshot;
        IEnumerable<DeviceLink> links = direction switch
        {
            LinkDirection.Outgoing => snapshot.LinksOutgoing.TryGetValue(device, out var outList) ? outList : [],
            LinkDirection.Incoming => snapshot.LinksIncoming.TryGetValue(device, out var inList) ? inList : [],
            _ => (snapshot.LinksOutgoing.TryGetValue(device, out var o) ? o : [])
                .Concat(snapshot.LinksIncoming.TryGetValue(device, out var i) ? i : []),
        };

        if (kind != null)
        {
            links = links.Where(l => l.Kind == kind.Value);
        }

        return links.ToList();
    }

    public Result<DeviceLink> GetLink(LinkId id) =>
        Snapshot.LinksById.TryGetValue(id, out var link) ? link : RegistryErrors.LinkNotFound(id.Value.ToString());

    public Page<Server> QueryServers(ServerQuery query, PageRequest page)
    {
        var items = Snapshot.Servers.Values.AsEnumerable();

        if (query.Within is { } within)
            items = items.Where(s => within.Contains(s.Id));

        if (query.ConnectionId != null)
            items = items.Where(s => s.ConnectionId == query.ConnectionId);

        if (query.LocationId != null)
            items = items.Where(s => s.LocationId == query.LocationId);

        if (query.Enabled != null)
            items = items.Where(s => s.Enabled == query.Enabled);

        if (!string.IsNullOrWhiteSpace(query.SearchText))
        {
            var norm = TextSearchNormalizer.Normalize(query.SearchText);
            items = items.Where(s =>
                TextSearchNormalizer.Normalize(s.VendorName).Contains(norm, StringComparison.Ordinal)
                || (s.DisplayName != null && (TextSearchNormalizer.Normalize(s.DisplayName.Default).Contains(norm, StringComparison.Ordinal)
                    || s.DisplayName.Translations.Values.Any(v => TextSearchNormalizer.Normalize(v).Contains(norm, StringComparison.Ordinal))))
                || TextSearchNormalizer.Normalize(s.NativeId).Contains(norm, StringComparison.Ordinal));
        }

        var ordered = items.OrderBy(s => s.DisplayName?.Default ?? s.VendorName, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.Id).ToList();
        return Paginate(ordered, page, s => s.Id.Value.ToString());
    }

    public Page<Device> QueryDevices(DeviceQuery query, PageRequest page)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(page);
        var snapshot = Snapshot;
        var filters = new List<Func<Device, bool>>();
        if (query.Within != null)
            filters.Add(d => query.Within.Contains(d.Id));

        if (query.Servers is { Count: > 0 } servers)
            filters.Add(d => servers.Contains(d.ServerId));

        if (query.LocationsSubtree is { Count: > 0 } roots)
        {
            // By the parents, not by the text of the path: "House/2" is not in "House". An unknown root matches its own id only.
            var within = new HashSet<LocationId>();
            var open = new Stack<LocationId>(roots);
            while (open.TryPop(out var at))
            {
                if (within.Add(at))
                {
                    foreach (var child in snapshot.LocationsByParent.GetValueOrDefault(at) ?? [])
                    {
                        open.Push(child.Id);
                    }
                }
            }

            filters.Add(d => within.Contains(d.LocationId));
        }

        if (query.Types is { Count: > 0 } types)
        {
            filters.Add(d => types.Contains(d.Type.Id)
                || (_catalog != null && _catalog.Get(d.Type).TryGetValue(out var def, out _) && types.Any(def.IsA)));
        }

        if (query.Categories is { Count: > 0 } categories)
            filters.Add(d => _catalog != null && _catalog.Get(d.Type).TryGetValue(out var def, out _) && categories.Contains(def.Category));

        if (query.Capabilities is { Count: > 0 } capabilities)
            filters.Add(d => _catalog != null && _catalog.Get(d.Type).TryGetValue(out var def, out _) && capabilities.Any(def.Has));

        if (query.TagsAll is { Count: > 0 } tagsAll)
            filters.Add(d => tagsAll.All(d.Tags.Contains));

        if (query.TagsAny is { Count: > 0 } tagsAny)
            filters.Add(d => tagsAny.Any(d.Tags.Contains));

        if (query.Enabled != null)
            filters.Add(d => d.Enabled == query.Enabled);

        if (query.Maintenance != null)
            filters.Add(d => d.Maintenance == query.Maintenance);

        if (query.Orphaned != null)
            filters.Add(d => d.Orphaned == query.Orphaned);

        if (query.Parent != null)
            filters.Add(d => d.ParentId == query.Parent);

        if (query.RootsOnly)
            filters.Add(d => d.ParentId == null);

        if (!string.IsNullOrWhiteSpace(query.Text))
        {
            var norm = TextSearchNormalizer.Normalize(query.Text);
            filters.Add(d =>
                TextSearchNormalizer.Normalize(d.VendorName).Contains(norm, StringComparison.Ordinal)
                || (d.DisplayName != null && (TextSearchNormalizer.Normalize(d.DisplayName.Default).Contains(norm, StringComparison.Ordinal)
                    || d.DisplayName.Translations.Values.Any(v => TextSearchNormalizer.Normalize(v).Contains(norm, StringComparison.Ordinal))))
                || TextSearchNormalizer.Normalize(d.NativeId).Contains(norm, StringComparison.Ordinal));
        }

        var sort = query.Sort ?? DeviceQuery.DefaultSort;
        bool Matches(Device device) => filters.TrueForAll(f => f(device));

        // Named devices are looked up, not searched for among all of them.
        if (query.Ids is { Count: > 0 } ids)
        {
            return new DeviceOrder(ids.Distinct().Where(snapshot.Devices.ContainsKey).Select(id => snapshot.Devices[id]).Where(Matches), sort, snapshot).Read(static _ => true, page);
        }

        // When one page holds all that match, those are sorted and not the whole site.
        if (string.IsNullOrEmpty(page.Cursor) && page.Limit < snapshot.Devices.Count)
        {
            var found = snapshot.Devices.Values.Where(Matches).Take(page.Limit + 1).ToList();
            if (found.Count <= page.Limit)
            {
                return new DeviceOrder(found, sort, snapshot).Read(static _ => true, page);
            }
        }

        return snapshot.Ordered(sort).Read(Matches, page);
    }

    public IReadOnlyList<Tag> GetTags() =>
        Snapshot.Tags.Values.OrderBy(t => t.Key, StringComparer.OrdinalIgnoreCase).ToList();

    public Result<Tag> GetTag(TagId id) =>
        Snapshot.Tags.TryGetValue(id, out var tag) ? tag : RegistryErrors.TagNotFound(id.Value.ToString());

    public IReadOnlyList<TagFamily> GetTagFamilies() =>
        Snapshot.TagFamilies.Values.OrderBy(f => f.Key, StringComparer.OrdinalIgnoreCase).ToList();

    public IReadOnlyList<CustomFieldDefinition> GetCustomFields(CustomFieldTarget target) =>
        Snapshot.CustomFieldsByTarget.TryGetValue(target, out var list) ? list : [];

    public DeviceEnrichment GetEnrichment(DeviceId id)
    {
        var cached = _enrichmentCache?.Get(id);
        if (cached != null)
        {
            return cached;
        }

        var enrichment = Compute(id);
        _enrichmentCache?.Put(enrichment);
        return enrichment;
    }

    /// <summary>Computes the enrichment of a device from the current snapshot (REG §7.2).</summary>
    internal DeviceEnrichment Compute(DeviceId id)
    {
        var snapshot = Snapshot;
        if (!snapshot.Devices.TryGetValue(id, out var device))
        {
            throw new InvalidOperationException($"Device {id} does not exist; callers must resolve it with GetDevice first.");
        }

        var locationNames = new List<string>();
        var locationPath = string.Empty;
        if (snapshot.Locations.TryGetValue(device.LocationId, out var location))
        {
            locationPath = location.Path;
            locationNames.AddRange(GetAncestors(device.LocationId).Select(l => l.Name.Default));
            locationNames.Add(location.Name.Default);
        }

        var tagKeys = device.Tags
            .Select(t => snapshot.Tags.TryGetValue(t, out var tag) ? tag.Key : null)
            .Where(k => k != null)
            .Select(k => k!)
            .ToList();

        var linkedCameras = GetLinks(id, LinkKind.CameraViews, LinkDirection.Incoming).Select(l => l.From).ToList();

        return new DeviceEnrichment(
            device.Id,
            device.DisplayName?.Default ?? device.VendorName,
            device.ServerId,
            device.LocationId,
            locationPath,
            locationNames,
            tagKeys,
            device.Type,
            linkedCameras,
            device.Enabled,
            device.Maintenance);
    }

    private static Page<T> Paginate<T>(List<T> allItems, PageRequest page, Func<T, string> idSelector)
    {
        var filtered = allItems.AsEnumerable();

        if (!string.IsNullOrEmpty(page.Cursor))
        {
            var skipIndex = allItems.FindIndex(item => idSelector(item) == page.Cursor);
            if (skipIndex >= 0)
                filtered = allItems.Skip(skipIndex + 1);
        }

        var limit = Math.Max(1, page.Limit);
        var pageItems = filtered.Take(limit).ToList();
        string? nextCursor = null;

        if (pageItems.Count == limit)
        {
            var lastItem = pageItems[^1];
            var lastIndex = allItems.FindIndex(item => idSelector(item) == idSelector(lastItem));
            if (lastIndex >= 0 && lastIndex < allItems.Count - 1)
            {
                nextCursor = idSelector(lastItem);
            }
        }

        return new Page<T>(pageItems, nextCursor);
    }
}
