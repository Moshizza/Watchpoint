using System.Globalization;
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

/// <summary>What is different when a person imports devices of their choice: they say who, where and with which names, and what is there already stays as it is.</summary>
/// <param name="Request">What they chose.</param>
/// <param name="Context">Who asks.</param>
/// <param name="Refuse">Whether the person may not write this part: it goes where its parents are now, not where they were at the start.</param>
/// <param name="Written">Called with each part that is written.</param>
internal sealed record ImportByHand(ImportRequest Request, ChangeContext Context, Func<RegistryChangeBatch, Error?> Refuse, Func<IReadOnlyList<RegistryChange>, Task> Written);

/// <summary>
/// One pass over an inventory report (spec REG §8): servers, devices with the parents before their children, devices that are gone, then links, written
/// in parts that the registry and the event log take. Each part is made from the registry as it is at that moment, so what others wrote since the part
/// before is kept; what is written stays when a later part fails. An item that the registry refuses for what it is, is looked for by halves and left out
/// with what hangs on it.
/// </summary>
internal sealed class InventoryPass(IRegistryReader reader, IRegistryWriter writer, ITypeCatalog types, ConnectionId connection, InventoryReport report, ReconcileOptions options,
    IReadOnlySet<string> ignored, DateTimeOffset now, int partSize, ImportByHand? byHand = null)
{
    /// <summary>How often a part is made again because somebody else wrote meanwhile, before the pass gives up; the next report goes on.</summary>
    private const int MaxTries = 5;

    /// <summary>How many items the registry may refuse for what they are before the pass ends.</summary>
    internal const int MaxRefused = 100;

    /// <summary>How many refusals are given with their reasons.</summary>
    private const int MaxReasons = 10;

    /// <summary>The server of the key of a server.</summary>
    private const string OfServer = "";

    private readonly Dictionary<TypeRef, HashSet<string>> _vendorKeys = [];

    /// <summary>The servers and devices that are not in the registry because they, or what they are on or under, were refused.</summary>
    private readonly HashSet<(string Server, string Native)> _leftOut = [];

    /// <summary>The devices that somebody ignored, and those under them.</summary>
    private readonly HashSet<(string Server, string Native)> _ignored = [];

    private static readonly Step _nothing = new(_ => { }, string.Empty, string.Empty);

    private readonly List<InventoryRefusal> _refusals = [];

    private int _dependent;

    /// <summary>How many links there are to write.</summary>
    private int _links;

    /// <summary>Gets what is written.</summary>
    public InventoryCounts Counts { get; private set; } = InventoryCounts.Zero;

    /// <summary>Gets the warnings of what is written.</summary>
    public List<ReconcileWarning> Warnings { get; } = [];

    /// <summary>Gets what the registry refused, all of it.</summary>
    public IReadOnlyList<InventoryRefusal> Refusals => _refusals;

    /// <summary>Gets what is left out.</summary>
    public InventoryLeftOut? LeftOut => _refusals.Count == 0 ? null : new InventoryLeftOut(_refusals.Count, _dependent, [.. _refusals.Take(MaxReasons)]);

    /// <summary>Everything the pass would write if nothing were refused.</summary>
    /// <returns>The changes, which may be more than a batch takes.</returns>
    public RegistryChangeBatch Preview()
    {
        var all = new Part(reader, connection);
        foreach (var step in Steps())
        {
            step.Do(all);
        }

        return new RegistryChangeBatch(all.Changes);
    }

    /// <summary>Writes the report; stops when a part cannot be written for a reason that is not one of its items, and between two parts when <paramref name="ct"/> is cancelled.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The refusal, if any.</returns>
    public async Task<Result> RunAsync(CancellationToken ct)
    {
        var context = byHand?.Context ?? new ChangeContext(Actor: null, Origin: $"integration:{connection.Value}");
        var steps = Steps();
        var (at, size, tries) = (0, partSize, 0);

        // How many steps a part goes over at most, and where the last refused one ended: something before that is refused.
        var (window, refusedTo) = (steps.Count, 0);
        Tell(at, steps.Count);
        while (at < steps.Count)
        {
            ct.ThrowIfCancellationRequested();
            var part = new Part(reader, connection);
            var (next, last) = (at, at);
            while (next < steps.Count && next - at < window && part.Changes.Count < size)
            {
                var before = part.Changes.Count;
                steps[next].Do(part);
                last = part.Changes.Count > before ? next : last;
                next++;
            }

            if (part.Changes.Count > 0)
            {
                var batch = new RegistryChangeBatch(part.Changes);
                if (byHand?.Refuse(batch) is { } refused)
                {
                    return refused;
                }

                var written = await writer.ApplyAsync(batch, context, ct).ConfigureAwait(false);
                if (!written.IsSuccess)
                {
                    if (written.Error.Code.Value == RegistryErrors.ConnectionNotFoundCode)
                    {
                        return written.Error;
                    }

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

                    if (!IsOfAnItem(written.Error))
                    {
                        return written.Error;
                    }

                    if (part.Changes.Count > 1)
                    {
                        (refusedTo, window) = (next, Math.Max(1, (next - at) / 2));
                        continue;
                    }

                    var tooMany = Refuse(steps[last], written.Error);
                    Tell(at, steps.Count);
                    if (tooMany is not null)
                    {
                        return tooMany;
                    }

                    // Refused ones are often neighbours: the next one alone, then in parts that grow.
                    steps[last] = _nothing;
                    (refusedTo, window) = (0, last + 2 - at);
                    if (written.Error.Code == RegistryErrors.BatchTooLargeCode)
                    {
                        size = partSize; // It was made small for this one.
                    }

                    continue;
                }
            }

            if (byHand is not null && part.Changes.Count > 0)
            {
                await byHand.Written(part.Changes).ConfigureAwait(false);
            }

            (at, tries) = (next, 0);
            window = at < refusedTo ? Math.Max(1, (refusedTo - at) / 2) : (int)Math.Min(steps.Count, 2L * window);
            Counts = Counts.Plus(part.Counts);
            Warnings.AddRange(part.Warnings);
            _ignored.UnionWith(part.Ignored);
            _leftOut.UnionWith(part.LeftOut);
            _dependent += part.LeftOut.Count;
            Tell(at, steps.Count);
        }

        return Result.Success();
    }

    /// <summary>Says how far it is: the servers are the first steps, the devices follow them, the links are the last.</summary>
    private void Tell(int done, int steps)
    {
        if (options.Progress is { } progress)
        {
            progress.Report(new InventoryProgress(Math.Clamp(done - report.Servers.Count, 0, report.Devices.Count), report.Devices.Count, Math.Max(0, done - (steps - _links)), _links)
            {
                LeftOut = LeftOut,
            });
        }
    }

    /// <summary>Whether the registry refuses what an item is; else it is the database, another node or a race.</summary>
    private static bool IsOfAnItem(Error error) => error.Kind is ErrorKind.Validation or ErrorKind.Unprocessable or ErrorKind.NotFound;

    /// <summary>Notes what the registry refused.</summary>
    /// <returns>The end of the pass when it is too much.</returns>
    private Error? Refuse(Step step, Error reason)
    {
        _refusals.Add(new InventoryRefusal(step.NativeId, step.Name, reason));
        if (step.Key is { } key)
        {
            _leftOut.Add(key);
        }

        return _refusals.Count < MaxRefused ? null : RegistryErrors.ReconcileTooManyRefused(_refusals.Count, _refusals[0].NativeId);
    }

    /// <summary>What there is to do, in the order in which it is written. A step adds at most one change.</summary>
    private List<Step> Steps()
    {
        var steps = new List<Step>(report.Servers.Count + report.Devices.Count);
        steps.AddRange(ParentsFirst(report.Servers, s => (OfServer, s.NativeId), s => s.ParentNativeId is { } parent ? (OfServer, parent) : null)
            .Select(s => new Step(part => Server(part, s), s.NativeId, s.VendorName, (OfServer, s.NativeId))));
        steps.AddRange(ParentsFirst(report.Devices, d => (d.ServerNativeId, d.NativeId), d => d.ParentNativeId is { } parent ? (d.ServerNativeId, parent) : null)
            .Select(d => new Step(part => Device(part, d), d.NativeId, d.VendorName, (d.ServerNativeId, d.NativeId))));
        if (report.IsComplete)
        {
            steps.AddRange(Missing().Select(d => new Step(part => Gone(part, d.Id), d.NativeId, d.VendorName)));
        }

        var unknown = new Dictionary<string, (string NativeId, int Count)>(StringComparer.Ordinal);
        foreach (var device in report.Devices)
        {
            foreach (var link in device.Links)
            {
                if (KindOf(link.Kind) is { } kind)
                {
                    _links++;
                    steps.Add(new Step(part => Link(part, device, link, kind), device.NativeId, device.VendorName));
                }
                else
                {
                    var (first, count) = unknown.GetValueOrDefault(link.Kind, (device.NativeId, 0));
                    unknown[link.Kind] = (first, count + 1);
                }
            }
        }

        Warnings.AddRange(unknown.Select(u => new ReconcileWarning(RegistryErrors.ReconcileLinkKindUnknown, u.Value.NativeId, new Dictionary<string, string>
        {
            ["kind"] = u.Key,
            ["count"] = u.Value.Count.ToString(CultureInfo.InvariantCulture),
            ["nativeId"] = u.Value.NativeId,
        })));
        return steps;
    }

    /// <summary>The kind by its name; a number is none.</summary>
    private static LinkKind? KindOf(string text) =>
        Enum.GetNames<LinkKind>().Contains(text, StringComparer.OrdinalIgnoreCase) ? Enum.Parse<LinkKind>(text, ignoreCase: true) : null;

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
    private List<Device> Missing()
    {
        var servers = reader.GetServersOfConnection(connection).ToDictionary(s => s.Id, s => s.NativeId);
        if (servers.Count == 0)
        {
            return [];
        }

        var reported = report.Devices.Select(d => (d.ServerNativeId, d.NativeId)).ToHashSet();
        return [.. reader.QueryDevices(new DeviceQuery(Servers: [.. servers.Keys]), new PageRequest(int.MaxValue)).Items
            .Where(d => !reported.Contains((servers[d.ServerId], d.NativeId)))];
    }

    private void Server(Part part, InventoryServer reported)
    {
        var parent = reported.ParentNativeId is { } native && part.Servers.TryGetValue(native, out var above) ? above.Id : (ServerId?)null;
        if (!part.Servers.TryGetValue(reported.NativeId, out var existing))
        {
            if (parent is null && reported.ParentNativeId is { } missing && IsLeftOut(part, OfServer, missing))
            {
                part.LeftOut.Add((OfServer, reported.NativeId));
                return;
            }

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
            if (IsLeftOut(part, OfServer, reported.ServerNativeId))
            {
                part.LeftOut.Add((reported.ServerNativeId, reported.NativeId));
            }

            return; // Server unknown yet.
        }

        if (part.Find(server.Id, reported.NativeId) is { } existing)
        {
            if (byHand is null)
            {
                Existing(part, existing, reported);
            }

            return;
        }

        if (!options.AutoImportNew)
        {
            return; // It goes to the discovered items.
        }

        if (ignored.Contains(reported.NativeId))
        {
            part.Ignored.Add((server.NativeId, reported.NativeId));
            return;
        }

        var parent = reported.ParentNativeId is { } native ? part.Find(server.Id, native) : null;
        if (parent is null && reported.ParentNativeId is { } missing)
        {
            // The parent of a device is never set later: without it the device would stay on top for good.
            if (IsLeftOut(part, server.NativeId, missing))
            {
                part.LeftOut.Add((server.NativeId, reported.NativeId));
                return;
            }

            if (_ignored.Contains((server.NativeId, missing)) || part.Ignored.Contains((server.NativeId, missing)))
            {
                part.Ignored.Add((server.NativeId, reported.NativeId));
                return;
            }
        }

        var chosen = byHand?.Request.Overrides?.GetValueOrDefault(reported.NativeId);
        var top = byHand is null ? options.DefaultLocation : byHand.Request.DefaultLocation ?? server.LocationId;
        part.Import(new Device(DeviceId.New(), reported.Type, server.Id, parent?.Id, reported.NativeId, chosen?.DisplayName, reported.VendorName,
            chosen?.LocationId ?? parent?.LocationId ?? top, chosen?.Tags ?? [], InventoryDevice.AttributesOfDevice(reported.VendorAttributes), CustomFields: new Dictionary<CustomFieldId, WpValue>(), reported.UnsupportedOptionalCapabilities, Geometry: null, Enabled: true,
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
            Attributes = VendorAttributes(existing.Attributes, InventoryDevice.AttributesOfDevice(reported.VendorAttributes), reported.Type),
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

    private void Link(Part part, InventoryDevice reported, InventoryLink link, LinkKind kind)
    {
        if (!part.Servers.TryGetValue(reported.ServerNativeId, out var server) || part.Find(server.Id, reported.NativeId) is not { } from)
        {
            return;
        }

        if (Peer(part, server.Id, link) is not { } to)
        {
            if (IsLeftOut(part, link.ToServerNativeId ?? server.NativeId, link.ToNativeId))
            {
                return; // Told with the device.
            }

            part.Warnings.Add(new ReconcileWarning(RegistryErrors.ReconcileLinkUnresolved, reported.NativeId, new Dictionary<string, string>
            {
                ["nativeId"] = reported.NativeId,
                ["toNativeId"] = link.ToNativeId,
            }));
            return;
        }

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

    private bool IsLeftOut(Part part, string server, string nativeId) => _leftOut.Contains((server, nativeId)) || part.LeftOut.Contains((server, nativeId));

    /// <summary>One thing to do, with whose it is.</summary>
    /// <param name="Do">Adds the change, if any, to a part.</param>
    /// <param name="NativeId">The native id for a person.</param>
    /// <param name="Name">The name in the other system.</param>
    /// <param name="Key">The server or device that is not there without it; <see langword="null"/> for what is there already and for links.</param>
    private sealed record Step(Action<Part> Do, string NativeId, string Name, (string Server, string Native)? Key = null);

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

        /// <summary>Gets the servers and devices left out in this part because what they are on or under is.</summary>
        public HashSet<(string Server, string Native)> LeftOut { get; } = [];

        /// <summary>Gets the devices not imported in this part because somebody ignored them or what they are under.</summary>
        public HashSet<(string Server, string Native)> Ignored { get; } = [];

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
