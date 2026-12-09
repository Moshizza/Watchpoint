using System.Collections.Concurrent;
using Watchpoint.Kernel.Ids;
using Watchpoint.Maintenance.Contracts;
using Watchpoint.Rights.Contracts;

namespace Watchpoint.Maintenance.Internal;

/// <summary>
/// Excludes devices under an active location-mode maintenance period from non-exempt users' visible scope (spec MNT §5.1
/// point 5, RGT §6). Registered as an <see cref="IVisibleScopePostFilter"/>; RGT's rights evaluator re-raises
/// <see cref="Changed"/> as <c>rights.changed</c>, triggering a live resync.
/// </summary>
internal sealed class MaintenanceScopeFilter(IMaintenanceStatus status) : IVisibleScopePostFilter
{
    private readonly IMaintenanceStatus _status = status ?? throw new ArgumentNullException(nameof(status));
    private readonly ConcurrentDictionary<EventHandler, Action<MaintenanceChange>> _wrappers = new();

    public event EventHandler? Changed
    {
        add
        {
            if (value is null)
            {
                return;
            }

            var wrapper = _wrappers.GetOrAdd(value, h => _ => h.Invoke(this, EventArgs.Empty));
            _status.Changed += wrapper;
        }
        remove
        {
            if (value is not null && _wrappers.TryRemove(value, out var wrapper))
            {
                _status.Changed -= wrapper;
            }
        }
    }

    public bool Excludes(DeviceId device) => _status.IsDeviceSuspended(device);
}
