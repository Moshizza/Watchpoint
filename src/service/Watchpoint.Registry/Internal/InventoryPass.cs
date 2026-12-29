using System.Text.Json;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Registry.Internal;

/// <summary>What a reconciliation did so far.</summary>
internal sealed record InventoryCounts(int Unchanged, int Updated, int Orphaned, int Restored, int Imported)
{
    public static InventoryCounts Zero { get; } = new(0, 0, 0, 0, 0);

    public InventoryCounts Plus(InventoryCounts other) => new(Unchanged + other.Unchanged, Updated + other.Updated, Orphaned + other.Orphaned,
        Restored + other.Restored, Imported + other.Imported);
}

/// <summary>
/// One pass over an inventory report (spec REG §8): servers, devices with the parents before their children, devices that are gone, then links, written
/// in parts that the registry and the event log take. Each part is made from the registry as it is at that moment, so what others wrote since the part
/// before is kept; what is written stays when a later part fails.
/// </summary>
internal sealed class InventoryPass(IRegistryReader reader, IRegistryWriter writer, ITypeCatalog types, ConnectionId connection, InventoryReport report, ReconcileOptions options,
    DateTimeOffset now, int partSize)
{
    /// <summary>How often a part is made again because somebody else wrote meanwhile, before the pass gives up; the next report goes on.</summary>
    private const int MaxTries = 5;

    private readonly Dictionary<TypeRef, HashSet<string>> _vendorKeys = [];

    /// <summary>Gets what is written.</summary>
    public InventoryCounts Counts { get; private set; } = InventoryCounts.Zero;

    /// <summary>Gets the warnings of what is written.</summary>
    public List<ReconcileWarning> Warnings { get; } = [];

    /// <summary>Writes the report; stops at the first part that the registry refuses, and between two parts when <paramref name="ct"/> is cancelled.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The refusal, if any.</returns>
    public async Task<Result> RunAsync(CancellationToken ct)
    {
        var context = new ChangeContext(Actor: null, Origin: $"integration:{connection.Value}");
        var steps = Steps();
        var (at, size, tries) = (0, partSize, 0);
        while (at < steps.Count)
        {
            ct.ThrowIfCancellationRequested();
            var part = new Part(reader, connection);
            var next = at;
            while (next < steps.Count && part.Changes.Count < size)
            {
                steps[next++](part);
            }

            if (part.Changes.Count > 0)
            {
                var written = await writer.ApplyAsync(new RegistryChangeBatch(part.Changes), context, ct).ConfigureAwait(false);
                if (!written.IsSuccess)
                {
                    if (written.Error.Code == RegistryErrors.BatchTooLargeCode && part.Changes.Count > 1)
                    {
                        // The record is too large for the log: how large it gets is known only to who writes it.
                        size = part.Changes.Count / 2;
                        continue;
                    }

                    if (reader.Revision != part.Revision && ++tries < MaxTries)
                    {
                        continue;
                    }

                    return written.Error;
                }
            }

            (at, tries) = (next, 0);
            Counts = Counts.Plus(part.Counts);
            Warnings.AddRange(part.Warnings);
        }

        return Result.Success();
    }

    /// <summary>What there is to do, in the order in which it is written. A step adds at most one change.</summary>
    private List<Action<Part>> Steps()
    {
        var steps = new List<Action<Part>>(report.Servers.Count + report.Devices.Count);
        steps.AddRange(ParentsFirst(report.Servers, s => (string.Empty, s.NativeId), s => s.ParentNativeId is { } parent ? (string.Empty, parent) : null)
            .Select(Action<Part> (s) => part => Server(part, s)));
        steps.AddRange(ParentsFirst(report.Devices, d => (d.ServerNativeId, d.NativeId), d => d.ParentNativeId is { } parent ? (d.ServerNativeId, parent) : null)
            .Select(Action<Part> (d) => part => Device(part, d)));
        if (report.IsComplete)
        {
            steps.AddRange(Missing().Select(Action<Part> (id) => part => Gone(part, id)));
        }

        steps.AddRange(report.Devices.SelectMany(d => d.Links.Select(Action<Part> (l) => part => Link(part, d, l))));
        return steps;
    }

    /// <summary>The items, each after its parent when that is among them. A circle is cut at the item met first. Without recursion: the depth is up to the other system.</summary>
    private static List<T> ParentsFirst<T>(IReadOnlyList<T> items, Func<T, (string Server, string Native)> key, Func<T, (string Server, string Native)?> parentOf)
        where T : class
    {
        var byKey = new Dictionary<(string, string), T>(items.Count);
        foreach (var item in items)
        {
            byKey[key(item)] = item;
        }

        var ordered = new List<T>(items.Count);
        var seen = new HashSet<(string, string)>(items.Count);
        var path = new Stack<T>();
        foreach (var item in items)
        {
            for (var at = item; at is not null && seen.Add(key(at)); at = parentOf(at) is { } parent ? byKey.GetValueOrDefault(parent) : null)
            {
                path.Push(at);
            }

            while (path.TryPop(out var next))
            {
                ordered.Add(next);
            }
        }

        return ordered;
    }

    /// <summary>The registered devices of the connection that the report does not have.</summary>
    private List<DeviceId> Missing()
    {
        var servers = reader.GetServersOfConnection(connection).ToDictionary(s => s.Id, s => s.NativeId);
        if (servers.Count == 0)
        {
            return [];
        }

        var reported = report.Devices.Select(d => (d.ServerNativeId, d.NativeId)).ToHashSet();
        return [.. reader.QueryDevices(new DeviceQuery(Servers: [.. servers.Keys]), new PageRequest(int.MaxValue)).Items
            .Where(d => !reported.Contains((servers[d.ServerId], d.NativeId))).Select(d => d.Id)];
    }

    private void Server(Part part, InventoryServer reported)
    {
        var parent = reported.ParentNativeId is { } native && part.Servers.TryGetValue(native, out var above) ? above.Id : (ServerId?)null;
        if (!part.Servers.TryGetValue(reported.NativeId, out var existing))
        {
            var server = new Server(ServerId.New(), reported.Type, connection, parent, reported.NativeId, DisplayName: null, reported.VendorName, options.DefaultLocation, Tags: [],
                reported.VendorAttributes, Enabled: true, Maintenance: false, Version: 0);
            part.Servers[server.NativeId] = server;
            part.Changes.Add(new RegistryChange.UpsertServer(server));
            part.Imported++;
            return;
        }

        var updated = existing with
        {
            VendorName = reported.VendorName,
            CustomFields = VendorAttributes(existing.CustomFields, reported.VendorAttributes, reported.Type),
            ParentId = parent ?? existing.ParentId,
        };
        if (existing.VendorName == updated.VendorName && Same(existing.CustomFields, updated.CustomFields) && existing.ParentId == updated.ParentId)
        {
            part.Unchanged++;
            return;
        }

        part.Changes.Add(new RegistryChange.UpsertServer(updated, ExpectedVersion: existing.Version));
        part.Updated++;
    }

    private void Device(Part part, InventoryDevice reported)
    {
        if (!part.Servers.TryGetValue(reported.ServerNativeId, out var server))
        {
            return; // Server unknown yet.
        }

        if (part.Find(server.Id, reported.NativeId) is { } existing)
        {
            Existing(part, existing, reported);
            return;
        }

        if (!options.AutoImportNew)
        {
            return; // It goes to the discovered items.
        }

        var parent = reported.ParentNativeId is { } native ? part.Find(server.Id, native) : null;
        part.Import(new Device(DeviceId.New(), reported.Type, server.Id, parent?.Id, reported.NativeId, DisplayName: null, reported.VendorName, parent?.LocationId ?? options.DefaultLocation,
            Tags: [], reported.VendorAttributes, CustomFields: new Dictionary<CustomFieldId, WpValue>(), reported.UnsupportedOptionalCapabilities, Geometry: null, Enabled: true,
            Maintenance: false, Orphaned: false, CreatedAt: now, Version: 0));
    }

    private void Existing(Part part, Device existing, InventoryDevice reported)
    {
        // A minor or patch upgrade of the type is applied; a major change is only told.
        var type = existing.Type;
        if (type != reported.Type)
        {
            if (type.Id == reported.Type.Id && type.Version.Major == reported.Type.Version.Major)
            {
                type = reported.Type;
            }
            else
            {
                part.Warnings.Add(new ReconcileWarning(RegistryErrors.ReconcileTypeMajorChange, reported.NativeId, new Dictionary<string, string>
                {
                    ["nativeId"] = reported.NativeId,
                    ["from"] = existing.Type.ToString(),
                    ["to"] = reported.Type.ToString(),
                }));
            }
        }

        var updated = existing with
        {
            VendorName = reported.VendorName,
            Attributes = VendorAttributes(existing.Attributes, reported.VendorAttributes, reported.Type),
            UnsupportedCaps = existing.UnsupportedCaps.SetEquals(reported.UnsupportedOptionalCapabilities) ? existing.UnsupportedCaps : reported.UnsupportedOptionalCapabilities,
            Type = type,
            Orphaned = false,
        };
        if (!existing.Orphaned && existing.VendorName == updated.VendorName && existing.Type == type && ReferenceEquals(existing.UnsupportedCaps, updated.UnsupportedCaps)
            && Same(existing.Attributes, updated.Attributes))
        {
            part.Unchanged++;
            return;
        }

        part.Changes.Add(new RegistryChange.UpsertDevice(updated, ExpectedVersion: existing.Version));
        if (existing.Orphaned)
        {
            part.Restored++;
        }
        else
        {
            part.Updated++;
        }
    }

    private void Gone(Part part, DeviceId id)
    {
        if (!reader.GetDevice(id).TryGetValue(out var device, out _))
        {
            return; // Deleted meanwhile.
        }

        if (device.Orphaned)
        {
            part.Unchanged++;
            return;
        }

        part.Changes.Add(new RegistryChange.UpsertDevice(device with { Orphaned = true }, ExpectedVersion: device.Version));
        part.Orphaned++;
    }

    private void Link(Part part, InventoryDevice reported, InventoryLink link)
    {
        if (!part.Servers.TryGetValue(reported.ServerNativeId, out var server) || part.Find(server.Id, reported.NativeId) is not { } from)
        {
            return;
        }

        if (Peer(part, server.Id, link) is not { } to)
        {
            part.Warnings.Add(new ReconcileWarning(RegistryErrors.ReconcileLinkUnresolved, reported.NativeId, new Dictionary<string, string>
            {
                ["nativeId"] = reported.NativeId,
                ["toNativeId"] = link.ToNativeId,
            }));
            return;
        }

        var kind = Enum.Parse<LinkKind>(link.Kind, ignoreCase: true);
        if (part.Links.Add((kind, from.Id, to.Id)) && !reader.GetLinks(from.Id, kind, LinkDirection.Outgoing).Any(l => l.To == to.Id))
        {
            part.Changes.Add(new RegistryChange.UpsertLink(new DeviceLink(LinkId.New(), kind, from.Id, to.Id, Version: 0)));
        }
    }

    /// <summary>The other end of a link: on the server that the link names, else on the server of the device, else wherever the connection has that native id.</summary>
    private static Device? Peer(Part part, ServerId own, InventoryLink link)
    {
        var named = link.ToServerNativeId is { } native && part.Servers.TryGetValue(native, out var server) ? server.Id : own;
        return part.Find(named, link.ToNativeId) ?? part.Servers.Values.Select(s => part.Find(s.Id, link.ToNativeId)).FirstOrDefault(d => d is not null);
    }

    /// <summary>The attributes with those that the other system manages (<c>x-wp-vendor</c> in the schema of the type) as it reports them.</summary>
    private Dictionary<string, WpValue> VendorAttributes(IReadOnlyDictionary<string, WpValue> current, IReadOnlyDictionary<string, WpValue> reported, TypeRef type)
    {
        if (!_vendorKeys.TryGetValue(type, out var keys))
        {
            _vendorKeys[type] = keys = VendorKeys(type);
        }

        var result = new Dictionary<string, WpValue>(current, StringComparer.Ordinal);
        foreach (var (key, value) in reported)
        {
            if (keys.Count == 0 || keys.Contains(key))
            {
                result[key] = value;
            }
        }

        return result;
    }

    private HashSet<string> VendorKeys(TypeRef type) =>
        types.Get(type).TryGetValue(out var definition, out _)
        && definition.Attributes.RawElement.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object
            ? properties.EnumerateObject().Where(p => p.Value.TryGetProperty("x-wp-vendor", out var vendor) && vendor.ValueKind == JsonValueKind.True)
                .Select(p => p.Name).ToHashSet(StringComparer.Ordinal)
            : [];

    private static bool Same(IReadOnlyDictionary<string, WpValue> a, IReadOnlyDictionary<string, WpValue> b) =>
        a.Count == b.Count && a.All(e => b.TryGetValue(e.Key, out var other) && e.Value.Equals(other));

    /// <summary>The changes that are written together, and what the registry will have with them.</summary>
    private sealed class Part
    {
        private readonly IRegistryReader _reader;
        private readonly Dictionary<(ServerId, string), Device> _imported = [];

        public Part(IRegistryReader reader, ConnectionId connection)
        {
            // The revision first: a write after it is noticed.
            Revision = reader.Revision;
            _reader = reader;
            Servers = reader.GetServersOfConnection(connection).ToDictionary(s => s.NativeId, StringComparer.Ordinal);
        }

        /// <summary>Gets the revision of the registry that the part is made from, or an older one.</summary>
        public long Revision { get; }

        public List<RegistryChange> Changes { get; } = [];

        public List<ReconcileWarning> Warnings { get; } = [];

        /// <summary>Gets the servers of the connection by native id, with those of this part.</summary>
        public Dictionary<string, Server> Servers { get; }

        /// <summary>Gets the links looked at in this part: a report may name one twice.</summary>
        public HashSet<(LinkKind Kind, DeviceId From, DeviceId To)> Links { get; } = [];

        public int Unchanged { get; set; }

        public int Updated { get; set; }

        public int Orphaned { get; set; }

        public int Restored { get; set; }

        public int Imported { get; set; }

        public InventoryCounts Counts => new(Unchanged, Updated, Orphaned, Restored, Imported);

        public Device? Find(ServerId server, string nativeId) =>
            _imported.TryGetValue((server, nativeId), out var device) || _reader.FindDeviceByNativeId(server, nativeId).TryGetValue(out device, out _) ? device : null;

        public void Import(Device device)
        {
            _imported[(device.ServerId, device.NativeId)] = device;
            Changes.Add(new RegistryChange.UpsertDevice(device));
            Imported++;
        }
    }
}
