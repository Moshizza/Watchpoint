using System.Collections.Concurrent;
using Watchpoint.Kernel.Ids;
using Watchpoint.Maintenance.Contracts;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Maintenance.Internal;

/// <summary>In-memory, hot-path view of active maintenance periods, kept current by the maintenance service on every node.</summary>
internal sealed class MaintenanceStatus(IRegistryReader registry) : IMaintenanceStatus
{
    private readonly IRegistryReader _registry = registry ?? throw new ArgumentNullException(nameof(registry));
    private readonly ConcurrentDictionary<Guid, MaintenancePeriod> _active = new();

    public IReadOnlyList<MaintenancePeriod> Active => [.. _active.Values];

    public bool IsSiteWide => _active.Values.Any(p => p.Scope.WholeSite);

    public event Action<MaintenanceChange>? Changed;

    public bool IsLocationSuspended(LocationId location)
    {
        if (_active.IsEmpty)
        {
            return false;
        }

        if (IsSiteWide)
        {
            return true;
        }

        foreach (var period in _active.Values)
        {
            if (period.Scope.Locations is not { } locations)
            {
                continue;
            }

            if (locations.Contains(location))
            {
                return true;
            }

            foreach (var ancestor in _registry.GetAncestors(location))
            {
                if (locations.Contains(ancestor.Id))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public bool IsDeviceSuspended(DeviceId device)
    {
        if (_active.IsEmpty)
        {
            return false;
        }

        if (IsSiteWide)
        {
            return true;
        }

        if (!_registry.GetDevice(device).TryGetValue(out var found, out _))
        {
            return false;
        }

        return IsLocationSuspended(found.LocationId);
    }

    /// <summary>Applies a start, extend or end, and raises <see cref="Changed"/>.</summary>
    internal void Apply(MaintenancePeriod period)
    {
        if (period.IsActive)
        {
            _active[period.Id] = period;
        }
        else
        {
            _active.TryRemove(period.Id, out _);
        }

        Changed?.Invoke(new MaintenanceChange(period));
    }

    /// <summary>Restores the active periods at start-up (spec MNT-U-015).</summary>
    internal void Restore(IEnumerable<MaintenancePeriod> periods)
    {
        foreach (var period in periods.Where(p => p.IsActive))
        {
            _active[period.Id] = period;
        }
    }
}
