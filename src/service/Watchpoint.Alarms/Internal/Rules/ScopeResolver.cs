using Watchpoint.Alarms.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Model.Documents;

namespace Watchpoint.Alarms.Internal.Rules;

/// <summary>What a rule scope is matched against: the facts of one device (from the registry and the type catalogue).</summary>
/// <param name="Id">The device.</param>
/// <param name="Types">The device's type and its ancestors (IsA), most specific first.</param>
/// <param name="Category">The category.</param>
/// <param name="Locations">The device's location and its ancestors, deepest first.</param>
/// <param name="Server">The server.</param>
/// <param name="Tags">The tags.</param>
/// <param name="Enabled">Whether the device is enabled.</param>
/// <param name="Maintenance">Whether the device is in maintenance (REG flag).</param>
/// <param name="Name">The device's name (display name, else vendor name), for the scope preview.</param>
internal sealed record DeviceFacts(DeviceId Id, IReadOnlyList<TypeId> Types, Category Category, IReadOnlyList<LocationId> Locations, ServerId Server,
    IReadOnlySet<TagId> Tags, bool Enabled = true, bool Maintenance = false, string? Name = null);

/// <summary>The registry as the alarm rules see it.</summary>
internal interface IDeviceFactsSource
{
    /// <summary>Gets the revision of the registry; results cached for another revision are dropped.</summary>
    long Revision { get; }

    /// <summary>Gets the facts of a device.</summary>
    /// <param name="id">The device.</param>
    /// <returns>The facts, or <see langword="null"/> when the device does not exist.</returns>
    DeviceFacts? Find(DeviceId id);

    /// <summary>Every device, for the scope preview of the configuration UI (spec ALM §8 <c>scope-preview</c>).</summary>
    /// <returns>The facts of every device the registry knows.</returns>
    IEnumerable<DeviceFacts> All();

    /// <summary>The devices of a partition of the pipeline.</summary>
    /// <param name="partition">The partition.</param>
    /// <returns>The devices, without order.</returns>
    IReadOnlyList<DeviceId> InPartition(int partition) => [.. All().Select(d => d.Id).Where(d => Watchpoint.Pipeline.Contracts.Partitioning.Of(d) == partition)];
}

/// <summary>
/// Decides whether a device is in the scope of a rule (spec ALM §4.1, §4.3): types include their descendants, locations their subtree,
/// lists are ORed and the lists ANDed. Results are cached per (scope, device) until the registry revision changes.
/// </summary>
/// <param name="facts">The registry.</param>
internal sealed class ScopeResolver(IDeviceFactsSource facts)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<(RuleScope, DeviceId), bool> _cache = [];
    private long _revision = long.MinValue;

    /// <summary>Checks a device against a scope.</summary>
    /// <param name="scope">The scope.</param>
    /// <param name="device">The device.</param>
    /// <returns>Whether the device is in scope (a system scope never matches a device).</returns>
    public bool Matches(RuleScope scope, DeviceId device)
    {
        ArgumentNullException.ThrowIfNull(scope);
        lock (_lock)
        {
            if (facts.Revision != _revision)
            {
                _cache.Clear();
                _revision = facts.Revision;
            }

            if (_cache.TryGetValue((scope, device), out var known))
            {
                return known;
            }

            var result = facts.Find(device) is { } f && Check(scope, f);
            _cache[(scope, device)] = result;
            return result;
        }
    }

    /// <summary>Checks a scope against facts, without the cache.</summary>
    /// <param name="scope">The scope.</param>
    /// <param name="f">The facts.</param>
    /// <returns>Whether the device is in scope.</returns>
    public static bool Check(RuleScope scope, DeviceFacts f)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(f);
        if (scope.IsEmpty || (scope.System && scope.Devices is null && scope.Types is null && scope.Categories is null && scope.LocationsSubtree is null
            && scope.Servers is null && scope.TagsAll is null && scope.TagsAny is null))
        {
            return false;
        }

        return (scope.Devices is null || scope.Devices.Contains(f.Id))
            && (scope.Types is null || scope.Types.Any(t => f.Types.Contains(t)))
            && (scope.Categories is null || scope.Categories.Contains(f.Category))
            && (scope.LocationsSubtree is null || scope.LocationsSubtree.Any(l => f.Locations.Contains(l)))
            && (scope.Servers is null || scope.Servers.Contains(f.Server))
            && (scope.TagsAll is null || scope.TagsAll.All(f.Tags.Contains))
            && (scope.TagsAny is null || scope.TagsAny.Any(f.Tags.Contains))
            && (scope.TagsExclude is null || !scope.TagsExclude.Any(f.Tags.Contains));
    }
}
