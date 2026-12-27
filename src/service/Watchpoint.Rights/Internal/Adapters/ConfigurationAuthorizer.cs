using System.Runtime.CompilerServices;
using System.Text.Json;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Registry.Contracts;
using Watchpoint.Rights.Contracts;

namespace Watchpoint.Rights.Internal.Adapters;

/// <summary>
/// The configuration's <see cref="IConfigurationAuthorizer"/> backed by the grants (spec RGT §6.2; replaces the fallback that lets
/// administrators only). A grant limited to a part of the site counts for the objects that are there: a change needs it for the place the
/// object has now <em>and</em> for the one it gets, so nothing is moved in or out of somebody's part behind their back. A place is a whole
/// location: a grant for some of its devices lets nobody change the location or add to it. What has no place needs a site-wide grant.
/// </summary>
internal sealed class ConfigurationAuthorizer(
    IRightsEvaluator evaluator, IPermissionCatalogue catalogue, IRegistryReader registry, TimeProvider time, IConfigObjectTypeRegistry? types = null) : IConfigurationAuthorizer
{
    private const string LocationType = "registry.location";
    private const string ServerType = "registry.server";
    private const string DeviceType = "registry.device";
    private const string LinkType = "registry.link";

    /// <summary>The parents of the locations a draft creates or changes, read once per view: a large draft asks for each of its entries.</summary>
    private static readonly ConditionalWeakTable<IDraftView, Dictionary<LocationId, LocationId?>> _parents = [];
    private readonly RegistryPlaces _places = new(registry);

    public async ValueTask<bool> IsAllowedAsync(UserId user, PermissionCode permission, ConfigObjectRef? scope, CancellationToken ct)
    {
        if (!evaluator.HasPermission(user, permission, time.GetUtcNow()))
        {
            return false;
        }

        if (scope is not { } reference || !HasPlaces(permission))
        {
            return true;
        }

        var places = Placed(reference.Type) is { } placed
            ? await NowAsync(placed, reference.Id, ct).ConfigureAwait(false)
            : Now(reference);
        return Covers(user, permission, places ?? [RegistryPlaces.Site]);
    }

    public ValueTask<bool> IsAllowedAsync(UserId user, PermissionCode permission, ConfigObjectRef reference, ConfigDocument? live, CancellationToken ct) =>
        Placed(reference.Type) is { } placed
            ? ValueTask.FromResult(evaluator.HasPermission(user, permission, time.GetUtcNow())
                && (!HasPlaces(permission) || Covers(user, permission, [live is null ? RegistryPlaces.Site : At(live.Content, placed, null)])))
            : IsAllowedAsync(user, permission, reference, ct);

    public async ValueTask<bool> MayChangeAsync(UserId user, PermissionCode permission, DraftEntry entry, IDraftView draft, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(draft);
        if (!evaluator.HasPermission(user, permission, time.GetUtcNow()))
        {
            return false;
        }

        if (!HasPlaces(permission))
        {
            return true;
        }

        if (Placed(entry.Ref.Type) is not { } placed)
        {
            return CoversChange(user, permission, entry, draft);
        }

        // Where the object is and where the change puts it: moving it needs both.
        var before = await NowAsync(placed, entry.Ref.Id, ct).ConfigureAwait(false);
        return (before is null || Covers(user, permission, before))
            && (entry.Operation == EntryOperation.Delete
                ? before is not null || Covers(user, permission, [RegistryPlaces.Site])
                : Covers(user, permission, [At(entry.Content, placed, draft)]));
    }

    /// <summary>A type that says which property of its documents places them (spec CFG §4).</summary>
    private IConfigurableObjectType? Placed(string type) => types?.Find(type) is { LocationProperty: not null } found ? found : null;

    private async ValueTask<AuthorizationTarget[]?> NowAsync(IConfigurableObjectType type, Guid id, CancellationToken ct) =>
        await type.LoadAsync(id, ct).ConfigureAwait(false) is { } live ? [At(live.Content, type, null)] : null;

    private AuthorizationTarget At(JsonElement? content, IConfigurableObjectType type, IDraftView? draft) =>
        _places.At(Location(content, type.LocationProperty!), id => draft is null ? null : _parents.GetValue(draft, Parents).GetValueOrDefault(id));

    private bool CoversChange(UserId user, PermissionCode permission, DraftEntry entry, IDraftView draft)
    {
        var before = Now(entry.Ref);
        if (before is not null && !Covers(user, permission, before))
        {
            return false;
        }

        // Deleting something needs the place it has; something that is not there has none.
        return entry.Operation == EntryOperation.Delete ? before is not null || Covers(user, permission, [RegistryPlaces.Site])
            : Covers(user, permission, After(entry, draft));
    }

    private static string? Text(JsonElement? content, string field) =>
        content is { ValueKind: JsonValueKind.Object } c && c.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static Guid? Id(JsonElement? content, string field) => Guid.TryParse(Text(content, field), out var id) ? id : null;

    private static bool SameTags(IReadOnlyList<TagId> tags, JsonElement? content)
    {
        List<string?> after = content is { ValueKind: JsonValueKind.Object } c && c.TryGetProperty("tags", out var value) && value.ValueKind == JsonValueKind.Array
            ? [.. value.EnumerateArray().Select(t => t.ValueKind == JsonValueKind.String ? t.GetString() : null)]
            : [];
        return after.All(t => Guid.TryParse(t, out _)) && after.Select(t => Guid.Parse(t!)).ToHashSet().SetEquals(tags.Select(t => t.Value));
    }

    /// <summary>Whether grants of a permission can be limited to a part of the site.</summary>
    private bool HasPlaces(PermissionCode permission) => !catalogue.Get(permission).TryGetValue(out var definition, out _) || definition.ScopeKind != PermissionScopeKind.None;

    private bool Covers(UserId user, PermissionCode permission, IEnumerable<AuthorizationTarget> places) =>
        places.All(p => evaluator.Authorize(user, permission, p, time.GetUtcNow()).Allowed);

    /// <summary>Where the live object is, or <see langword="null"/> when there is none.</summary>
    private AuthorizationTarget[]? Now(ConfigObjectRef reference) => reference.Type switch
    {
        LocationType => registry.GetLocation(LocationId.From(reference.Id)).IsSuccess ? [RegistryPlaces.Whole(LocationId.From(reference.Id))] : null,
        ServerType => registry.GetServer(ServerId.From(reference.Id)).TryGetValue(out var server, out _) ? [RegistryPlaces.Whole(server.LocationId)] : null,
        DeviceType => registry.GetDevice(DeviceId.From(reference.Id)).IsSuccess ? [RegistryPlaces.On(DeviceId.From(reference.Id))] : null,
        LinkType => registry.GetLink(LinkId.From(reference.Id)).TryGetValue(out var link, out _) ? [RegistryPlaces.On(link.From), RegistryPlaces.On(link.To)] : null,
        _ => [RegistryPlaces.Site],
    };

    /// <summary>Where the entry puts the object.</summary>
    private AuthorizationTarget[] After(DraftEntry entry, IDraftView draft)
    {
        switch (entry.Ref.Type)
        {
            case LocationType:
                var parent = Location(entry.Content, "parentId");
                return registry.GetLocation(LocationId.From(entry.Ref.Id)).TryGetValue(out var location, out _) && location.ParentId == parent ? [] : [Place(parent)];
            case ServerType:
                return [Place(Location(entry.Content, "locationId"))];
            case DeviceType:
                // A device that keeps its place and its tags stays covered as it was: a grant may name the device or its category, not its location.
                // With other tags it could leave (or enter) the part of a grant limited by tags, so that needs the whole location.
                var target = Location(entry.Content, "locationId");
                return registry.GetDevice(DeviceId.From(entry.Ref.Id)).TryGetValue(out var device, out _) && device.LocationId == target && SameTags(device.Tags, entry.Content)
                    ? []
                    : [Place(target)];
            case LinkType:
                return [End("from"), End("to")];
            default:
                return [RegistryPlaces.Site];
        }

        AuthorizationTarget Place(LocationId? at) => _places.At(at, id => _parents.GetValue(draft, Parents).GetValueOrDefault(id));

        AuthorizationTarget End(string field) => _places.At(Id(entry.Content, field) is { } id ? DeviceId.From(id) : (DeviceId?)null);
    }

    private static Dictionary<LocationId, LocationId?> Parents(IDraftView draft) =>
        draft.Entries.Where(e => e.Ref.Type == LocationType).ToDictionary(e => LocationId.From(e.Ref.Id), e => Location(e.Content, "parentId"));

    private static LocationId? Location(JsonElement? content, string field) => Id(content, field) is { } id ? LocationId.From(id) : null;
}
