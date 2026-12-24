using Watchpoint.Kernel.Paging;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Rights.Internal.Adapters;

/// <summary>Reading all pages of a registry query.</summary>
internal static class RegistryScan
{
    public static IEnumerable<Device> Devices(IRegistryReader registry, DeviceQuery query)
    {
        var page = new PageRequest(1000);
        while (true)
        {
            var devices = registry.QueryDevices(query, page);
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
