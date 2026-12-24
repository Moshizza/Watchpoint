using System.Text.Json;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Registry.Contracts;
using Watchpoint.Rights.Contracts;

namespace Watchpoint.Rights.Internal.Adapters;

/// <summary>
/// The configuration's <see cref="IConfigurationAuthorizer"/> backed by the grants (spec RGT §6.2; replaces the fallback that lets
/// administrators only). A grant limited to a part of the site counts for the objects that are there: a change needs it for the place the
/// object has now <em>and</em> for the one it gets, so nothing is moved in or out of somebody's part behind their back. A place is a whole
/// location: a grant for some of its devices lets nobody change the location or add to it. What has no place needs a site-wide grant.
/// </summary>
internal sealed class ConfigurationAuthorizer(IRightsEvaluator evaluator, IPermissionCatalogue catalogue, IRegistryReader registry, TimeProvider time) : IConfigurationAuthorizer
{
    private const string LocationType = "registry.location";
    private const string ServerType = "registry.server";
    private const string DeviceType = "registry.device";
    private const string LinkType = "registry.link";

    /// <summary>Locations nest far less deep; a draft with a cycle ends here (and is refused by the registry's own rules).</summary>
    private const int MaxDepth = 64;

    /// <summary>No place on the site: only a site-wide grant covers it.</summary>
    private static readonly AuthorizationTarget _site = new AuthorizationTarget.System();

    public ValueTask<bool> IsAllowedAsync(UserId user, PermissionCode permission, ConfigObjectRef? scope, CancellationToken ct) =>
        ValueTask.FromResult(evaluator.HasPermission(user, permission, time.GetUtcNow())
            && (scope is not { } reference || !HasPlaces(permission) || Covers(user, permission, Now(reference) ?? [_site])));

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

        var before = Now(entry.Ref);
        if (before is not null && !Covers(user, permission, before))
        {
            return false;
        }

        // Deleting something needs the place it has; something that is not there has none.
        return entry.Operation == EntryOperation.Delete ? before is not null || Covers(user, permission, [_site])
            : Covers(user, permission, await AfterAsync(entry, draft, ct).ConfigureAwait(false));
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
        LocationType => registry.GetLocation(LocationId.From(reference.Id)).IsSuccess ? [new AuthorizationTarget.WholeLocation(LocationId.From(reference.Id))] : null,
        ServerType => registry.GetServer(ServerId.From(reference.Id)).TryGetValue(out var server, out _) ? [new AuthorizationTarget.WholeLocation(server.LocationId)] : null,
        DeviceType => registry.GetDevice(DeviceId.From(reference.Id)).IsSuccess ? [new AuthorizationTarget.Device(DeviceId.From(reference.Id))] : null,
        LinkType => FindLink(reference.Id) is { } link ? [new AuthorizationTarget.Device(link.From), new AuthorizationTarget.Device(link.To)] : null,
        _ => [_site],
    };

    /// <summary>Where the entry puts the object.</summary>
    private async ValueTask<IEnumerable<AuthorizationTarget>> AfterAsync(DraftEntry entry, IDraftView draft, CancellationToken ct)
    {
        switch (entry.Ref.Type)
        {
            case LocationType:
                var parent = Id(entry.Content, "parentId");
                return registry.GetLocation(LocationId.From(entry.Ref.Id)).TryGetValue(out var location, out _) && location.ParentId?.Value == parent
                    ? []
                    : [await PlaceAsync(parent, draft, ct).ConfigureAwait(false)];
            case ServerType:
                return [await PlaceAsync(Id(entry.Content, "locationId"), draft, ct).ConfigureAwait(false)];
            case DeviceType:
                // A device that keeps its place and its tags stays covered as it was: a grant may name the device or its category, not its location.
                // With other tags it could leave (or enter) the part of a grant limited by tags, so that needs the whole location.
                var target = Id(entry.Content, "locationId");
                return registry.GetDevice(DeviceId.From(entry.Ref.Id)).TryGetValue(out var device, out _) && device.LocationId.Value == target
                    && SameTags(device.Tags, entry.Content)
                    ? []
                    : [await PlaceAsync(target, draft, ct).ConfigureAwait(false)];
            case LinkType:
                return [Of(Id(entry.Content, "from")), Of(Id(entry.Content, "to"))];
            default:
                return [_site];
        }

        AuthorizationTarget Of(Guid? device) => device is { } id && registry.GetDevice(DeviceId.From(id)).IsSuccess ? new AuthorizationTarget.Device(DeviceId.From(id)) : _site;
    }

    /// <summary>The first live location at or above one: a location the draft creates is where its parent is.</summary>
    private async ValueTask<AuthorizationTarget> PlaceAsync(Guid? location, IDraftView draft, CancellationToken ct)
    {
        for (var depth = 0; location is { } id && depth < MaxDepth; depth++)
        {
            if (registry.GetLocation(LocationId.From(id)).IsSuccess)
            {
                return new AuthorizationTarget.WholeLocation(LocationId.From(id));
            }

            location = Id((await draft.GetAsync(new ConfigObjectRef(LocationType, id), ct).ConfigureAwait(false)).Document?.Content, "parentId");
        }

        return _site;
    }

    private DeviceLink? FindLink(Guid id) => Devices().SelectMany(d => registry.GetLinks(d.Id, null, LinkDirection.Outgoing)).FirstOrDefault(l => l.Id.Value == id);

    private IEnumerable<Device> Devices()
    {
        var page = new PageRequest(1000);
        while (true)
        {
            var devices = registry.QueryDevices(new DeviceQuery(), page);
            foreach (var device in devices.Items)
            {
                yield return device;
            }

            if (devices.NextCursor is not { } next)
            {
                yield break;
            }

            page = new PageRequest(1000, next);
        }
    }
}
