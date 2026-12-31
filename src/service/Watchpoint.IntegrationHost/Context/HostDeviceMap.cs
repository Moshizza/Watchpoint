using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integrations.HostProtocol;
using Model = Watchpoint.Integration.Abstractions.Model;

namespace Watchpoint.IntegrationHost.Context;

/// <summary>The instance's copy of the node's device map: full at Initialize (or on a full update), then deltas (IHO §5.3).</summary>
internal sealed class HostDeviceMap : IDeviceMap
{
    private readonly ConcurrentDictionary<Model.DeviceKey, Model.DeviceHandle> _devices = new();
    private volatile FrozenSet<Model.DeviceKey> _disabled = FrozenSet<Model.DeviceKey>.Empty;

    public event EventHandler<DeviceMapChangedEventArgs>? Changed;

    public IReadOnlyCollection<Model.DeviceHandle> All => [.. _devices.Values];

    public IReadOnlySet<Model.DeviceKey> Disabled => _disabled;

    public bool TryGet(Model.DeviceKey key, [NotNullWhen(true)] out Model.DeviceHandle? handle) => _devices.TryGetValue(key, out handle);

    public void Reset(IEnumerable<Model.DeviceHandle> devices, IEnumerable<Model.DeviceKey> disabled)
    {
        _disabled = disabled.ToFrozenSet();
        _devices.Clear();
        foreach (var device in devices)
        {
            _devices[device.Key] = device;
        }
    }

    public void Apply(DeviceMapUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);
        List<Model.DeviceHandle> added = [], updated = [];
        List<Model.DeviceKey> removed = [];
        var disabled = update.Disabled.Select(k => k.ToModel()).ToFrozenSet();
        var switched = !disabled.SetEquals(_disabled);
        _disabled = disabled;
        if (update.Full)
        {
            var incoming = update.Added.Select(d => d.ToModel()).ToDictionary(d => d.Key);
            removed.AddRange(_devices.Keys.Where(k => !incoming.ContainsKey(k)));
            foreach (var key in removed)
            {
                _devices.TryRemove(key, out _);
            }

            foreach (var device in incoming.Values)
            {
                (_devices.ContainsKey(device.Key) ? updated : added).Add(device);
                _devices[device.Key] = device;
            }
        }
        else
        {
            foreach (var device in update.Added.Concat(update.Updated).Select(d => d.ToModel()))
            {
                (_devices.ContainsKey(device.Key) ? updated : added).Add(device);
                _devices[device.Key] = device;
            }

            foreach (var key in update.Removed.Select(k => k.ToModel()))
            {
                if (_devices.TryRemove(key, out _))
                {
                    removed.Add(key);
                }
            }
        }

        if (switched || added.Count + updated.Count + removed.Count > 0)
        {
            Changed?.Invoke(this, new DeviceMapChangedEventArgs(added, updated, removed));
        }
    }
}
