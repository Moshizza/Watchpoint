using System.Runtime.CompilerServices;
using Watchpoint.Kernel.Ids;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Registry.Internal.Api;

/// <summary>
/// The locations, servers and tags that go with a set of visible devices (spec REG §11, RGT §6): computed once per
/// visible set and registry revision, then only looked up.
/// </summary>
internal sealed class RegistryVisibility
{
    private static readonly ConditionalWeakTable<IReadOnlySet<DeviceId>, RegistryVisibility> _cache = [];

    private RegistryVisibility(long revision, HashSet<LocationId> locations, HashSet<ServerId> servers, HashSet<TagId> tags,
        HashSet<TagFamilyId> families)
    {
        Revision = revision;
        Locations = locations;
        Servers = servers;
        Tags = tags;
        Families = families;
    }

    private long Revision { get; }

    public HashSet<LocationId> Locations { get; }

    public HashSet<ServerId> Servers { get; }

    public HashSet<TagId> Tags { get; }

    public HashSet<TagFamilyId> Families { get; }

    /// <param name="registry">The registry.</param>
    /// <param name="devices">The visible devices; the same instance for as long as the rights do not change.</param>
    /// <param name="locations">The locations the rights cover or that hold a visible device.</param>
    public static RegistryVisibility Of(IRegistryReader registry, IReadOnlySet<DeviceId> devices, IReadOnlySet<LocationId> locations)
    {
        var revision = registry.Revision;
        if (_cache.TryGetValue(devices, out var cached) && cached.Revision == revision)
        {
            return cached;
        }

        var computed = Compute(registry, revision, devices, locations);
        _cache.AddOrUpdate(devices, computed);
        return computed;
    }

    private static RegistryVisibility Compute(IRegistryReader registry, long revision, IReadOnlySet<DeviceId> devices,
        IReadOnlySet<LocationId> locations)
    {
        var servers = new HashSet<ServerId>();
        var tags = new HashSet<TagId>();
        var withAncestors = new HashSet<LocationId>();
        foreach (var id in devices)
        {
            if (!registry.GetDevice(id).TryGetValue(out var device, out _))
            {
                continue;
            }

            tags.UnionWith(device.Tags);
            for (ServerId? server = device.ServerId; server is { } s && servers.Add(s);)
            {
                server = registry.GetServer(s).TryGetValue(out var found, out _) ? found.ParentId : null;
            }
        }

        // The way to a visible place is visible too, so that the tree can be walked down to it.
        foreach (var start in locations)
        {
            for (LocationId? next = start; next is { } l && withAncestors.Add(l);)
            {
                next = registry.GetLocation(l).TryGetValue(out var found, out _) ? found.ParentId : null;
            }
        }

        var families = registry.GetTags().Where(t => tags.Contains(t.Id)).Select(t => t.FamilyId).ToHashSet();
        return new RegistryVisibility(revision, withAncestors, servers, tags, families);
    }
}
