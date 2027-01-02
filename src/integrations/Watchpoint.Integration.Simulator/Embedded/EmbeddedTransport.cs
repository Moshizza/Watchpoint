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
    /// <summary>
    /// The events reported before the catch-up, which reads them again from the log of the site; null once it has. Used where the
    /// site emits nothing meanwhile.
    /// </summary>
    private HashSet<ulong>? _beforeCatchUp = [];

    /// <summary>Gets or sets where the protocol trace goes.</summary>
    internal SimTrace? Trace { get; set; }

    /// <summary>Gets or sets what is told after each tick of the site: it runs, though nothing may happen in it.</summary>
    internal Action? Alive { get; set; }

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
                Alive?.Invoke();
                return ValueTask.CompletedTask;
            },
            options);
    }

    private void OnEventEmitted(SimEventRecord record)
    {
        Trace?.Received(record.Device, record);
        var deviceKey = FindDeviceKey(record.Device);
        var payloadDict = SimMapping.ToWpValueDict(record.Payload);
        NumberedEvents.Report(_context.Sink, deviceKey, record.Event, record.Seq, record.At, payloadDict);
        _beforeCatchUp?.Add(record.Seq);
    }

    /// <summary>
    /// Reports the events of the site that <paramref name="isNew"/> names, each once: those that came since the connector listens are
    /// reported already, and none can come in between.
    /// </summary>
    /// <param name="afterSeq">The events after this one.</param>
    /// <param name="isNew">Whether an event was not applied by an earlier instance.</param>
    /// <returns>The events this instance has reported.</returns>
    public List<(ulong Seq, DeviceKey Device)> CatchUp(ulong afterSeq, Func<ulong, bool> isNew)
    {
        List<(ulong, DeviceKey)> reported = [];
        _site.ReadEventsAfter(afterSeq, events =>
        {
            foreach (var ev in events.Where(e => isNew(e.Seq)))
            {
                var key = FindDeviceKey(ev.Device);
                if (_beforeCatchUp?.Contains(ev.Seq) != true)
                {
                    NumberedEvents.Report(_context.Sink, key, ev.Event, ev.Seq, ev.At, SimMapping.ToWpValueDict(ev.Payload));
                }

                reported.Add((ev.Seq, key));
            }

            _beforeCatchUp = null;
        });
        return reported;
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
