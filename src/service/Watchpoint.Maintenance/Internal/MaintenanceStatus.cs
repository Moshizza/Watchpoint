using Watchpoint.Kernel.Ids;
using Watchpoint.Maintenance.Contracts;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Maintenance.Internal;

/// <summary>
/// In-memory, hot-path view of the active maintenance periods. What this node writes is in force at once; what another node wrote, once the periods
/// were read again (spec MNT §5.1, STO §7.4).
/// </summary>
internal sealed class MaintenanceStatus(IRegistryReader registry) : IMaintenanceStatus
{
    private readonly IRegistryReader _registry = registry ?? throw new ArgumentNullException(nameof(registry));
    private readonly Lock _lock = new();

    // The last version of every period seen, ended ones too: what was read before a write of this node does not undo it.
    private readonly Dictionary<Guid, long> _versions = [];
    private volatile IReadOnlyList<MaintenancePeriod> _active = [];

    public IReadOnlyList<MaintenancePeriod> Active => _active;

    public bool IsSiteWide => _active.Any(p => p.Scope.WholeSite);

    public event Action<MaintenanceChange>? Changed;

    public bool IsLocationSuspended(LocationId location)
    {
        if (_active.Count == 0)
        {
            return false;
        }

        if (IsSiteWide)
        {
            return true;
        }

        foreach (var period in _active)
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
        if (_active.Count == 0)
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

    /// <summary>Applies a start, extend or end that is stored, and raises <see cref="Changed"/>.</summary>
    /// <returns><see langword="false"/> when this version of the period, or a newer one, was applied before.</returns>
    internal bool Apply(MaintenancePeriod period)
    {
        if (!Put(period))
        {
            return false;
        }

        Changed?.Invoke(new MaintenanceChange(period));
        return true;
    }

    /// <summary>Restores the active periods at start-up (spec MNT-U-015).</summary>
    internal void Restore(IEnumerable<MaintenancePeriod> periods)
    {
        foreach (var period in periods)
        {
            Put(period);
        }
    }

    private bool Put(MaintenancePeriod period)
    {
        lock (_lock)
        {
            if (_versions.TryGetValue(period.Id, out var known) && period.Version <= known)
            {
                return false;
            }

            _versions[period.Id] = period.Version;
            var others = _active.Where(p => p.Id != period.Id);
            _active = period.IsActive ? [.. others, period] : [.. others];
            return true;
        }
    }
}
