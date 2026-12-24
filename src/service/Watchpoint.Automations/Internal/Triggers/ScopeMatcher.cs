using Watchpoint.Automations.Internal.Document;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Automations.Internal.Triggers;

/// <summary>Whether a device is in the scope of a trigger. The registry answers, so a trigger means the same devices as a command with this selector; the
/// answer is kept until the registry changes.</summary>
/// <param name="registry">The devices.</param>
internal sealed class ScopeMatcher(IRegistryReader registry)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<(DeviceSelector, DeviceId), bool> _known = [];
    private long _revision = long.MinValue;

    /// <summary>Checks a device.</summary>
    /// <param name="scope">The scope, without placeholders; compared by reference, one per published version.</param>
    /// <param name="device">The device.</param>
    /// <returns>Whether it is in the scope.</returns>
    public bool Contains(DeviceSelector scope, DeviceId device)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var key = (scope, device);
        lock (_lock)
        {
            if (registry.Revision != _revision)
            {
                _known.Clear();
                _revision = registry.Revision;
            }

            if (_known.TryGetValue(key, out var known))
            {
                return known;
            }
        }

        var query = scope.Widest();
        var found = query.Ids?.Contains(device) != false && registry.QueryDevices(query with { Ids = [device] }, new PageRequest(1)).Items.Count > 0;
        lock (_lock)
        {
            _known[key] = found;
        }

        return found;
    }
}
