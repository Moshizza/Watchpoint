using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Simulator.Engine;
using Watchpoint.Integration.Simulator.Mapping;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Integration.Simulator.Embedded;

public sealed class EmbeddedTransport : IAsyncDisposable
{
    private readonly IConnectorContext _context;
    private readonly SimulatedSite _site;
    private IDisposable? _tickSubscription;
    private volatile ServerIndex _serverOf = new(null, []);
    /// <summary>Gets or sets where the protocol trace goes.</summary>
    internal SimTrace? Trace { get; set; }

    public SimulatedSite Site => _site;

    public EmbeddedTransport(IConnectorContext context, SimulatorSettings settings, SimulatedSite? existingSite = null)
    {
        _context = context;
        _site = existingSite ?? new SimulatedSite(settings);

        _site.EventEmitted += OnEventEmitted;
        _site.ChangeEmitted += OnChangeEmitted;
        _site.HealthEmitted += OnHealthEmitted;
        _site.InventoryChanged += OnInventoryChanged;
    }

    public void Start()
    {
        var options = new PollingOptions(Jitter: 0.0, RunWhenDisconnected: true);
        _tickSubscription = _context.Scheduler.SchedulePolling(
            "sim.tick",
            TimeSpan.FromMilliseconds(250),
            ct =>
            {
                var now = _context.Time.GetUtcNow();
                _site.Tick(TimeSpan.FromMilliseconds(250), now);
                return ValueTask.CompletedTask;
            },
            options);
    }

    private void OnEventEmitted(SimEventRecord record)
    {
        Trace?.Received(record.Device, record);
        var deviceKey = FindDeviceKey(record.Device);
        var payloadDict = SimMapping.ToWpValueDict(record.Payload);
        _context.Sink.ReportEvent(deviceKey, record.Event, payloadDict, record.At);
    }

    private void OnChangeEmitted(SimChangeRecord record)
    {
        Trace?.Received(record.Device, record);
        var deviceKey = FindDeviceKey(record.Device);
        foreach (var (k, v) in record.Props)
        {
            var wpVal = SimMapping.ToWpValue(v);
            _context.Sink.ReportProperty(deviceKey, k, wpVal, Quality.Good, record.At);
        }
    }

    private void OnHealthEmitted(SimHealthRecord record)
    {
        Trace?.Received(record.NativeId, record);
        var connectivity = record.Connectivity switch
        {
            "connected" => Connectivity.Online,
            "disconnected" => Connectivity.Offline,
            _ => Connectivity.Unknown,
        };

        if (record.IsServer)
        {
            _context.Sink.ReportServerHealth(record.NativeId, connectivity, record.Faults, record.Reason);
        }
        else
        {
            var deviceKey = FindDeviceKey(record.NativeId);
            _context.Sink.ReportDeviceHealth(deviceKey, connectivity, record.Faults, record.Reason);
        }
    }

    private void OnInventoryChanged(SimInventory newInventory)
    {
        Trace?.Received("site", new { inventory = newInventory.Devices.Count });
        var snapshot = SimMapping.ToInventorySnapshot(newInventory);
        _context.Sink.ReportInventoryChanged(snapshot);
    }

    /// <summary>The key of a device: its server comes from the site while the platform has not imported the device yet.</summary>
    internal DeviceKey FindDeviceKey(string nativeId)
    {
        // A regenerated or renamed site has a new inventory.
        var inventory = _site.Inventory;
        if (!ReferenceEquals(_serverOf.Inventory, inventory))
        {
            _serverOf = new ServerIndex(inventory, inventory.Devices.ToDictionary(d => d.NativeId, d => d.ServerNativeId, StringComparer.Ordinal));
        }

        var key = new DeviceKey(_serverOf.Servers.GetValueOrDefault(nativeId, "sim-root"), nativeId);
        if (_context.Devices.TryGet(key, out _))
        {
            return key;
        }

        // Imported under another server: the platform's key counts.
        return _context.Devices.All.FirstOrDefault(d => d.Key.NativeId == nativeId)?.Key ?? key;
    }

    public ValueTask DisposeAsync()
    {
        _tickSubscription?.Dispose();
        _site.EventEmitted -= OnEventEmitted;
        _site.ChangeEmitted -= OnChangeEmitted;
        _site.HealthEmitted -= OnHealthEmitted;
        _site.InventoryChanged -= OnInventoryChanged;
        return ValueTask.CompletedTask;
    }

    private sealed record ServerIndex(SimInventory? Inventory, Dictionary<string, string> Servers);
}
