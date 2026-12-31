using System.Runtime.CompilerServices;
using System.Text.Json;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Model.Contracts;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Configuration.Adapters;

/// <summary>
/// The devices a draft creates (spec CFG §4): each is a discovered device that its document names by connection and native id. The document says
/// where the device goes and what it is called; type, vendor data and parent are those of the discovered device, so nobody can invent one.
/// </summary>
/// <param name="registry">The live registry.</param>
/// <param name="discovered">The discovered devices.</param>
/// <param name="catalog">The types.</param>
/// <param name="authorizer">Who may see a connection.</param>
internal sealed class DiscoveredDeviceRules(IRegistryReader registry, IDiscoveredDevices discovered, ITypeCatalog catalog, IConfigurationAuthorizer authorizer)
{
    public const string DeviceType = "registry.device";

    private static readonly PermissionCode _viewConnections = PermissionCode.FromTrusted("config.integrations.view");

    // Read once for all the entries of a draft.
    private readonly ConditionalWeakTable<IDraftView, Task<DiscoveredImport>> _drafts = [];

    /// <summary>The rule of <c>registry.device</c> for a device the draft creates.</summary>
    /// <param name="entry">The entry.</param>
    /// <param name="draft">The draft.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>The problems.</returns>
    public async ValueTask<IReadOnlyList<Problem>> ValidateAsync(DraftEntry entry, IDraftView draft, CancellationToken ct)
    {
        if (entry.Ref.Type != DeviceType || entry.Operation != EntryOperation.Create || entry.Content is not { ValueKind: JsonValueKind.Object })
        {
            return [];
        }

        // A device that was deleted does not come back with a rollback: the integration has to report it again.
        if (draft.IsRollback || KeyOf(entry) is not { } key)
        {
            return [Problem(NotSupported())];
        }

        var import = await _drafts.GetValue(draft, d => ImportOfAsync(d, ct)).ConfigureAwait(false);
        if (!import.DeviceOf(entry).TryGetValue(out var device, out var error))
        {
            return [Problem(error)];
        }

        return catalog.Get(device.Type).TryGetValue(out _, out var unknown) ? [] : [Problem(unknown)];
    }

    private async Task<DiscoveredImport> ImportOfAsync(IDraftView draft, CancellationToken ct) => new(registry,
        await VisibleAsync(draft.Actor, [.. DiscoveredImport.Creates(draft.Entries).Select(KeyOf).OfType<DiscoveredKey>()], ct).ConfigureAwait(false), draft.Entries);

    /// <summary>The discovered devices a user may know of: those of a connection they may not see are not there.</summary>
    /// <param name="user">The user; nobody sees nothing.</param>
    /// <param name="keys">The devices looked for.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>Those found.</returns>
    public async Task<IReadOnlyDictionary<DiscoveredKey, DiscoveredItem>> VisibleAsync(UserId? user, IReadOnlyCollection<DiscoveredKey> keys, CancellationToken ct) =>
        user is { } reader && await authorizer.IsAllowedAsync(reader, _viewConnections, null, ct).ConfigureAwait(false)
            ? await discovered.FindAsync(keys, ct).ConfigureAwait(false)
            : new Dictionary<DiscoveredKey, DiscoveredItem>();

    /// <summary>The discovered device a document names, or <see langword="null"/> when it names none.</summary>
    /// <param name="entry">The entry.</param>
    /// <returns>The key.</returns>
    public static DiscoveredKey? KeyOf(DraftEntry entry) =>
        Text(entry.Content, "nativeId") is { Length: > 0 } native && Guid.TryParse(Text(entry.Content, "connectionId"), out var connection)
            ? new DiscoveredKey(ConnectionId.From(connection), native)
            : null;

    /// <summary>The answer for a device that no discovered device stands for.</summary>
    /// <returns>The error.</returns>
    public static Error NotSupported() => Error.Create(ErrorKind.Unprocessable, ConfigurationErrors.PublishNotSupported, ("type", DeviceType), ("module", "Registry"), ("operation", "create"));

    internal static string? Text(JsonElement? content, string member) =>
        content is { ValueKind: JsonValueKind.Object } c && c.TryGetProperty(member, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static Problem Problem(Error error) => new(ProblemSeverity.Error, error.Code.Value, error.Args, null, null, []);
}

/// <summary>Makes devices of the entries of a draft that import discovered devices.</summary>
/// <param name="registry">The live registry.</param>
/// <param name="items">The discovered devices.</param>
/// <param name="entries">All the entries of the draft: a parent may be imported with its children.</param>
internal sealed class DiscoveredImport(IRegistryReader registry, IReadOnlyDictionary<DiscoveredKey, DiscoveredItem> items, IEnumerable<DraftEntry> entries)
{
    private readonly Dictionary<DiscoveredKey, DraftEntry> _created = Creates(entries).Select(e => (Key: DiscoveredDeviceRules.KeyOf(e), Entry: e))
        .Where(e => e.Key is not null).GroupBy(e => e.Key!.Value).ToDictionary(g => g.Key, g => g.First().Entry);

    /// <summary>The entry that imports a discovered device, or <see langword="null"/>.</summary>
    /// <param name="key">The discovered device.</param>
    /// <returns>The entry.</returns>
    public DraftEntry? EntryOf(DiscoveredKey key) => _created.GetValueOrDefault(key);

    /// <summary>Adds an entry that imports a discovered device, or takes it back.</summary>
    /// <param name="key">The discovered device.</param>
    /// <param name="entry">The entry; <see langword="null"/> to take it back.</param>
    public void Set(DiscoveredKey key, DraftEntry? entry)
    {
        _created.Remove(key);
        if (entry is not null)
        {
            _created[key] = entry;
        }
    }

    /// <summary>The entries that create a device.</summary>
    /// <param name="entries">The entries of a draft.</param>
    /// <returns>Those that create one.</returns>
    public static IEnumerable<DraftEntry> Creates(IEnumerable<DraftEntry> entries) =>
        entries.Where(e => e.Ref.Type == DiscoveredDeviceRules.DeviceType && e.Operation == EntryOperation.Create);

    /// <summary>The device an entry creates, or why it cannot be.</summary>
    /// <param name="entry">The entry.</param>
    /// <param name="published">The custom field definitions as the publish leaves them.</param>
    /// <returns>The device.</returns>
    public Result<Device> DeviceOf(DraftEntry entry, IReadOnlyDictionary<CustomFieldId, CustomFieldDefinition>? published = null)
    {
        // Vendor data comes from the discovered device: a document with attributes is one of a device that was, not of one to import.
        if (DiscoveredDeviceRules.KeyOf(entry) is not { } key || entry.Content!.Value.TryGetProperty("attributes", out _))
        {
            return DiscoveredDeviceRules.NotSupported();
        }

        if (!items.TryGetValue(key, out var item))
        {
            return RegistryErrors.DiscoveredNotFound(key.NativeId);
        }

        if (registry.GetServersOfConnection(key.Connection).FirstOrDefault(s => s.NativeId == item.ServerNativeId) is not { } server)
        {
            return RegistryErrors.ServerNotFound(item.ServerNativeId);
        }

        if (registry.FindDeviceByNativeId(server.Id, key.NativeId).IsSuccess || _created[key].Ref != entry.Ref)
        {
            return RegistryErrors.DeviceDuplicateNativeId(key.NativeId);
        }

        if (item.Status == DiscoveredStatus.Ignored)
        {
            return RegistryErrors.DiscoveredIgnored(key.NativeId);
        }

        Guid? parent = null;
        if (item.ParentNativeId is { } parentNative)
        {
            parent = registry.FindDeviceByNativeId(server.Id, parentNative).TryGetValue(out var live, out _) ? live.Id.Value
                : _created.TryGetValue(new DiscoveredKey(key.Connection, parentNative), out var created) ? created.Ref.Id
                : null;
            if (parent is null)
            {
                return RegistryErrors.DiscoveredParentMissing(key.NativeId, parentNative);
            }
        }

        return Differs(entry.Content.Value, item.Type, server.Id, parent) is { } field
            ? RegistryErrors.DiscoveredChanged(key.NativeId, field)
            : RegistryDocuments.NewDevice(registry, entry, item, server.Id, parent is { } p ? DeviceId.From(p) : null, published);
    }

    /// <summary>
    /// What the document says of the discovered device and is not so (any more): who approved the draft approved that. Another minor version of the
    /// type is the same type, as for the devices that are there.
    /// </summary>
    private static string? Differs(JsonElement content, TypeRef type, ServerId server, Guid? parent)
    {
        var said = DiscoveredDeviceRules.Text(content, "type")?.Split('@');
        if (said is not [var id, var version] || id != type.Id.ToString() || version.Split('.')[0] != type.Version.Major.ToString(System.Globalization.CultureInfo.InvariantCulture))
        {
            return "type";
        }

        if (!Guid.TryParse(DiscoveredDeviceRules.Text(content, "serverId"), out var saidServer) || saidServer != server.Value)
        {
            return "serverId";
        }

        // Left out, it is not said; a parent that is imported before its children gets its id from its own entry.
        return DiscoveredDeviceRules.Text(content, "parentId") is { } saidParent && (!Guid.TryParse(saidParent, out var given) || given != parent) ? "parentId" : null;
    }
}
