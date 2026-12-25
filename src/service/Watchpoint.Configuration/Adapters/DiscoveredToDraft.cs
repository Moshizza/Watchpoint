using Watchpoint.Configuration.Contracts;
using Watchpoint.Configuration.Internal;
using Watchpoint.Configuration.Internal.Drafts;
using Watchpoint.Configuration.Internal.Validation;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Configuration.Adapters;

/// <summary>A discovered device that did not go into the draft.</summary>
/// <param name="NativeId">Its native id.</param>
/// <param name="Reason">Why.</param>
internal sealed record DiscoveredRefusal(string NativeId, Error Reason);

/// <summary>What adding discovered devices to a draft did.</summary>
/// <param name="Draft">The draft, with those that went in.</param>
/// <param name="Added">How many went in.</param>
/// <param name="Refused">Those that did not, in the order asked for.</param>
internal sealed record DiscoveredAdded(Draft Draft, int Added, IReadOnlyList<DiscoveredRefusal> Refused);

/// <summary>
/// Puts discovered devices into a draft (spec CFG §6.1): one entry per device, all in one change of the draft. A device that cannot go in is
/// refused with its reason and holds up only its own children.
/// </summary>
/// <param name="drafts">The drafts.</param>
/// <param name="rules">The rules of an imported device.</param>
/// <param name="registry">The live registry.</param>
/// <param name="types">The object types.</param>
/// <param name="authorizer">The rights.</param>
internal sealed class DiscoveredToDraft(DraftService drafts, DiscoveredDeviceRules rules, IRegistryReader registry, IConfigObjectTypeRegistry types, IConfigurationAuthorizer authorizer)
{
    /// <summary>The most devices at once.</summary>
    public const int MaxItems = 500;

    /// <summary>Adds the devices.</summary>
    /// <param name="id">The draft.</param>
    /// <param name="actor">Who asks.</param>
    /// <param name="expectedVersion">The draft version the editor read.</param>
    /// <param name="connection">The connection that reports the devices.</param>
    /// <param name="request">Which devices, their names, places and tags, as for the direct import.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>What went in and what did not; an error when nothing was looked at.</returns>
    public async Task<Result<DiscoveredAdded>> AddAsync(DraftId id, UserId actor, long expectedVersion, ConnectionId connection, Registry.Contracts.ImportRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        List<string> asked = [.. request.NativeIds.Distinct(StringComparer.Ordinal)];
        if (asked.Count is 0 or > MaxItems)
        {
            return CommonErrors.ValidationFailed([asked.Count == 0
                ? FieldError.Create("/nativeIds", CommonErrorCodes.ValueRequired)
                : FieldError.Create("/nativeIds", CommonErrorCodes.ValueOutOfRange, ("min", 1), ("max", MaxItems))]);
        }

        if (!(await drafts.GetAsync(id, actor, ct).ConfigureAwait(false)).TryGetValue(out var draft, out var error))
        {
            return error;
        }

        if (draft.Status != DraftStatus.Open)
        {
            return ConfigurationErrors.NotOpen(id.Value, draft.Status.ToString());
        }

        var items = await rules.VisibleAsync(actor, [.. asked.Select(n => new DiscoveredKey(connection, n))], ct).ConfigureAwait(false);
        var import = new DiscoveredImport(registry, items, draft.Entries);
        var view = new DraftView(types, draft.Entries, actor);
        var servers = registry.GetServersOfConnection(connection).ToDictionary(s => s.NativeId, StringComparer.Ordinal);
        var edit = types.Find(DiscoveredDeviceRules.DeviceType)!.PermissionFor(ConfigAccess.Edit);
        var requests = new List<EntryRequest>();
        var refused = new Dictionary<string, Error>(StringComparer.Ordinal);
        foreach (var native in ParentsFirst(asked, connection, items))
        {
            if (await EntryAsync(native).ConfigureAwait(false) is { } reason)
            {
                refused[native] = reason;
            }
        }

        List<DiscoveredRefusal> refusals = [.. asked.Where(refused.ContainsKey).Select(n => new DiscoveredRefusal(n, refused[n]))];
        if (requests.Count == 0)
        {
            return new DiscoveredAdded(draft, 0, refusals);
        }

        return (await drafts.AddEntriesAsync(id, actor, expectedVersion, requests, validate: true, ct).ConfigureAwait(false)).TryGetValue(out var changed, out var failed)
            ? new DiscoveredAdded(changed, requests.Count, refusals)
            : failed;

        // Adds the entry of one device, or says why not.
        async Task<Error?> EntryAsync(string native)
        {
            var key = new DiscoveredKey(connection, native);
            if (!items.TryGetValue(key, out var item))
            {
                return RegistryErrors.DiscoveredNotFound(native);
            }

            if (import.EntryOf(key) is not null)
            {
                return RegistryErrors.DiscoveredInDraft(native);
            }

            if (!servers.TryGetValue(item.ServerNativeId, out var server))
            {
                return RegistryErrors.ServerNotFound(item.ServerNativeId);
            }

            var parent = item.ParentNativeId is { } parentNative ? Parent(server.Id, parentNative) : null;
            ImportOverrides? own = null;
            request.Overrides?.TryGetValue(native, out own);

            // The place, as for the direct import: its own, that of the parent, that of the request, that of the server.
            var location = own?.LocationId?.Value ?? parent?.Location ?? request.DefaultLocation?.Value ?? server.LocationId.Value;
            var entry = new DraftEntry(Guid.CreateVersion7(), new ConfigObjectRef(DiscoveredDeviceRules.DeviceType, Guid.CreateVersion7()), EntryOperation.Create, null,
                NodeJson.ToElement(RegistryDocuments.ImportDocument(item, server.Id, parent?.Id, location, own)), default);
            import.Set(key, entry);
            var reason = !import.DeviceOf(entry).TryGetValue(out _, out var invalid) ? invalid
                : !await authorizer.MayChangeAsync(actor, edit, entry, view, ct).ConfigureAwait(false) ? ConfigurationErrors.Forbidden(edit.Value)
                : null;
            if (reason is not null)
            {
                import.Set(key, null);
                return reason;
            }

            requests.Add(new EntryRequest(entry.Ref, EntryOperation.Create, null, entry.Content));
            return null;
        }

        (Guid Id, Guid? Location)? Parent(ServerId server, string native)
        {
            if (registry.FindDeviceByNativeId(server, native).TryGetValue(out var live, out _))
            {
                return (live.Id.Value, live.LocationId.Value);
            }

            return import.EntryOf(new DiscoveredKey(connection, native)) is { } created
                ? (created.Ref.Id, Guid.TryParse(DiscoveredDeviceRules.Text(created.Content, "locationId"), out var at) ? at : null)
                : null;
        }
    }

    /// <summary>The devices asked for, each after its parent when that is asked for too.</summary>
    private static List<string> ParentsFirst(List<string> asked, ConnectionId connection, IReadOnlyDictionary<DiscoveredKey, DiscoveredItem> items)
    {
        var wanted = asked.ToHashSet(StringComparer.Ordinal);
        var ordered = new List<string>(asked.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var native in asked)
        {
            // From the device up to the first ancestor that is not asked for or placed already; a circle ends there too.
            var chain = new Stack<string>();
            for (string? at = native; at is not null && wanted.Contains(at) && seen.Add(at); at = items.GetValueOrDefault(new DiscoveredKey(connection, at))?.ParentNativeId)
            {
                chain.Push(at);
            }

            ordered.AddRange(chain);
        }

        return ordered;
    }
}
