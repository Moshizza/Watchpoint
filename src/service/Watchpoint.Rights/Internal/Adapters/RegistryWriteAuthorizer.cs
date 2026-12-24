using Watchpoint.Kernel.Ids;
using Watchpoint.Registry.Contracts;
using Watchpoint.Rights.Contracts;

namespace Watchpoint.Rights.Internal.Adapters;

/// <summary>
/// The registry's <see cref="IRegistryWriteAuthorizer"/>: direct writes follow the rule of the configuration (spec RGT §6.2, <see cref="ConfigurationAuthorizer"/>), a grant
/// for the place before and after. What a deletion takes with it (the devices of a server, the children of a device) needs a grant too.
/// </summary>
internal sealed class RegistryWriteAuthorizer(IRightsEvaluator evaluator, IRegistryReader registry, TimeProvider time) : IRegistryWriteAuthorizer
{
    private static readonly PermissionCode _edit = PermissionCode.FromTrusted(RegistryEndpoints.EditPermission);

    private readonly RegistryPlaces _places = new(registry);

    public bool MayWriteAt(UserId user, LocationId? location) => Covers(user, location is { } at ? RegistryPlaces.Whole(at) : RegistryPlaces.Site);

    public bool MayApply(UserId user, RegistryChangeBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);

        // A site-wide grant (and an administrator) needs no look at the changes.
        if (Covers(user, RegistryPlaces.Site))
        {
            return true;
        }

        var created = new Dictionary<LocationId, LocationId?>();
        foreach (var location in batch.Changes.OfType<RegistryChange.UpsertLocation>())
        {
            created[location.Location.Id] = location.Location.ParentId;
        }

        var links = new Lazy<Dictionary<LinkId, DeviceLink>>(() => _places.Links().DistinctBy(l => l.Id).ToDictionary(l => l.Id));
        return batch.Changes.SelectMany(c => Places(c, id => created.GetValueOrDefault(id), links)).Distinct().All(p => Covers(user, p));
    }

    private static bool Same(IReadOnlyList<TagId> a, IReadOnlyList<TagId> b) => a.ToHashSet().SetEquals(b);

    private bool Covers(UserId user, AuthorizationTarget place) => evaluator.Authorize(user, _edit, place, time.GetUtcNow()).Allowed;

    /// <summary>Every place a change touches: where the object is, where it goes, and what goes with it.</summary>
    private IEnumerable<AuthorizationTarget> Places(RegistryChange change, Func<LocationId, LocationId?> parentOf, Lazy<Dictionary<LinkId, DeviceLink>> links)
    {
        switch (change)
        {
            case RegistryChange.UpsertLocation { Location: var location }:
                if (!registry.GetLocation(location.Id).TryGetValue(out var before, out _))
                {
                    return [_places.At(location.ParentId, parentOf)];
                }

                return before.ParentId == location.ParentId ? [RegistryPlaces.Whole(location.Id)] : [RegistryPlaces.Whole(location.Id), _places.At(location.ParentId, parentOf)];
            case RegistryChange.DeleteLocation delete:
                return delete.ReassignTo is { } target ? [_places.At(delete.Id, parentOf), _places.At(target, parentOf)] : [_places.At(delete.Id, parentOf)];
            case RegistryChange.UpsertServer { Server: var server }:
                return registry.GetServer(server.Id).TryGetValue(out var old, out _)
                    ? [RegistryPlaces.Whole(old.LocationId), _places.At(server.LocationId, parentOf)]
                    : [_places.At(server.LocationId, parentOf)];
            case RegistryChange.DeleteServer delete:
                return registry.GetServer(delete.Id).TryGetValue(out var gone, out _)
                    ? [RegistryPlaces.Whole(gone.LocationId), .. _places.Devices(new DeviceQuery(Servers: [delete.Id])).Select(d => RegistryPlaces.On(d.Id))]
                    : [RegistryPlaces.Site];
            case RegistryChange.UpsertDevice { Device: var device }:
                if (!registry.GetDevice(device.Id).TryGetValue(out var was, out _))
                {
                    return [_places.At(device.LocationId, parentOf)];
                }

                // What a grant can be limited by: as long as it stays, the device stays covered as it was.
                var stays = was.LocationId == device.LocationId && was.ServerId == device.ServerId && was.Type == device.Type && Same(was.Tags, device.Tags);
                return stays ? [RegistryPlaces.On(device.Id)] : [RegistryPlaces.On(device.Id), _places.At(device.LocationId, parentOf)];
            case RegistryChange.PatchDevice { Patch: var patch } change2:
                if (!registry.GetDevice(change2.Id).TryGetValue(out var patched, out _))
                {
                    return [RegistryPlaces.Site];
                }

                var to = patch.Location.IsSpecified ? patch.Location.Value : patched.LocationId;
                var retagged = patch.TagsSet.IsSpecified || patch.TagsAdd is { Count: > 0 } || patch.TagsRemove is { Count: > 0 };
                return to == patched.LocationId && !retagged ? [RegistryPlaces.On(change2.Id)] : [RegistryPlaces.On(change2.Id), _places.At(to, parentOf)];
            case RegistryChange.DeleteDevice delete:
                return registry.GetDevice(delete.Id).IsSuccess ? [RegistryPlaces.On(delete.Id), .. Descendants(delete.Id).Select(RegistryPlaces.On)] : [RegistryPlaces.Site];
            case RegistryChange.UpsertLink { Link: var link }:
                return links.Value.TryGetValue(link.Id, out var changed)
                    ? [_places.At(changed.From), _places.At(changed.To), _places.At(link.From), _places.At(link.To)]
                    : [_places.At(link.From), _places.At(link.To)];
            case RegistryChange.DeleteLink delete:
                return links.Value.TryGetValue(delete.Id, out var removed) ? [_places.At(removed.From), _places.At(removed.To)] : [RegistryPlaces.Site];
            default:
                return [RegistryPlaces.Site];
        }
    }

    private IEnumerable<DeviceId> Descendants(DeviceId device)
    {
        var seen = new HashSet<DeviceId> { device };
        var queue = new Queue<DeviceId>([device]);
        while (queue.TryDequeue(out var parent))
        {
            foreach (var child in registry.GetChildren(parent).Where(c => seen.Add(c.Id)))
            {
                yield return child.Id;
                queue.Enqueue(child.Id);
            }
        }
    }
}
