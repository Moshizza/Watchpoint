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
    /// <summary>Locations nest far less deep; a batch with a cycle ends here (and is refused by the registry's own rules).</summary>
    private const int MaxDepth = 64;

    private static readonly PermissionCode _edit = PermissionCode.FromTrusted(RegistryEndpoints.EditPermission);

    /// <summary>No place on the site: only a site-wide grant covers it.</summary>
    private static readonly AuthorizationTarget _site = new AuthorizationTarget.System();

    public bool MayWriteAt(UserId user, LocationId? location) => Covers(user, location is { } at ? new AuthorizationTarget.WholeLocation(at) : _site);

    public bool MayApply(UserId user, RegistryChangeBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);

        // A site-wide grant (and an administrator) needs no look at the changes.
        if (Covers(user, _site))
        {
            return true;
        }

        var created = new Dictionary<LocationId, LocationId?>();
        foreach (var location in batch.Changes.OfType<RegistryChange.UpsertLocation>())
        {
            created[location.Location.Id] = location.Location.ParentId;
        }

        var links = new Lazy<Dictionary<LinkId, DeviceLink>>(() => RegistryScan.Devices(registry, new DeviceQuery())
            .SelectMany(d => registry.GetLinks(d.Id, null, LinkDirection.Outgoing)).DistinctBy(l => l.Id).ToDictionary(l => l.Id));
        return batch.Changes.SelectMany(c => Places(c, created, links)).Distinct().All(p => Covers(user, p));
    }

    private static bool Same(IReadOnlyList<TagId> a, IReadOnlyList<TagId> b) => a.ToHashSet().SetEquals(b);

    private bool Covers(UserId user, AuthorizationTarget place) => evaluator.Authorize(user, _edit, place, time.GetUtcNow()).Allowed;

    /// <summary>Every place a change touches: where the object is, where it goes, and what goes with it.</summary>
    private IEnumerable<AuthorizationTarget> Places(RegistryChange change, Dictionary<LocationId, LocationId?> created, Lazy<Dictionary<LinkId, DeviceLink>> links)
    {
        switch (change)
        {
            case RegistryChange.UpsertLocation { Location: var location }:
                if (!registry.GetLocation(location.Id).TryGetValue(out var before, out _))
                {
                    return [Place(location.ParentId, created)];
                }

                return before.ParentId == location.ParentId ? [Whole(location.Id)] : [Whole(location.Id), Place(location.ParentId, created)];
            case RegistryChange.DeleteLocation delete:
                return delete.ReassignTo is { } target ? [Place(delete.Id, created), Place(target, created)] : [Place(delete.Id, created)];
            case RegistryChange.UpsertServer { Server: var server }:
                return registry.GetServer(server.Id).TryGetValue(out var old, out _)
                    ? [Whole(old.LocationId), Place(server.LocationId, created)]
                    : [Place(server.LocationId, created)];
            case RegistryChange.DeleteServer delete:
                return registry.GetServer(delete.Id).TryGetValue(out var gone, out _)
                    ? [Whole(gone.LocationId), .. RegistryScan.Devices(registry, new DeviceQuery(Servers: [delete.Id])).Select(d => On(d.Id))]
                    : [_site];
            case RegistryChange.UpsertDevice { Device: var device }:
                if (!registry.GetDevice(device.Id).TryGetValue(out var was, out _))
                {
                    return [Place(device.LocationId, created)];
                }

                // What a grant can be limited by: as long as it stays, the device stays covered as it was.
                var stays = was.LocationId == device.LocationId && was.ServerId == device.ServerId && was.Type == device.Type && Same(was.Tags, device.Tags);
                return stays ? [On(device.Id)] : [On(device.Id), Place(device.LocationId, created)];
            case RegistryChange.PatchDevice { Patch: var patch } change2:
                if (!registry.GetDevice(change2.Id).TryGetValue(out var patched, out _))
                {
                    return [_site];
                }

                var to = patch.Location.IsSpecified ? patch.Location.Value : patched.LocationId;
                var retagged = patch.TagsSet.IsSpecified || patch.TagsAdd is { Count: > 0 } || patch.TagsRemove is { Count: > 0 };
                return to == patched.LocationId && !retagged ? [On(change2.Id)] : [On(change2.Id), Place(to, created)];
            case RegistryChange.DeleteDevice delete:
                return registry.GetDevice(delete.Id).IsSuccess ? [On(delete.Id), .. Descendants(delete.Id).Select(On)] : [_site];
            case RegistryChange.UpsertLink { Link: var link }:
                return links.Value.TryGetValue(link.Id, out var changed)
                    ? [End(changed.From), End(changed.To), End(link.From), End(link.To)]
                    : [End(link.From), End(link.To)];
            case RegistryChange.DeleteLink delete:
                return links.Value.TryGetValue(delete.Id, out var removed) ? [End(removed.From), End(removed.To)] : [_site];
            default:
                return [_site];
        }
    }

    private static AuthorizationTarget.Device On(DeviceId device) => new(device);

    private static AuthorizationTarget.WholeLocation Whole(LocationId location) => new(location);

    private AuthorizationTarget End(DeviceId device) => registry.GetDevice(device).IsSuccess ? On(device) : _site;

    /// <summary>The first live location at or above one: a location the batch creates is where its parent is.</summary>
    private AuthorizationTarget Place(LocationId? location, Dictionary<LocationId, LocationId?> created)
    {
        for (var depth = 0; location is { } id && depth < MaxDepth; depth++)
        {
            if (registry.GetLocation(id).IsSuccess)
            {
                return Whole(id);
            }

            location = created.GetValueOrDefault(id);
        }

        return _site;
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
