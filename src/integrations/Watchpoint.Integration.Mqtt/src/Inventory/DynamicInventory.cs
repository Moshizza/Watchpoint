using System.Text.Json;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Mqtt.Mapping;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Integration.Mqtt;

public sealed class DynamicInventory
{
    /// <summary>The attribute that carries the place the rule names (<c>locationHint</c>): read by the review of found devices, never an attribute of a device (REG §8).</summary>
    public const string SuggestedLocation = "suggestedLocation";

    private const string InventoryStoreKey = "inventory";
    private readonly IConnectorContext _context;
    private readonly int _maxDevices;
    private readonly object _lock = new();
    private readonly Dictionary<string, InventoryDeviceItem> _devices = new(StringComparer.Ordinal);

    /// <summary>What the attributes of a device come from: its rule and what the topic said. Only for rules that give any.</summary>
    private readonly Dictionary<string, (string Rule, IReadOnlyDictionary<string, string> Captures)> _origins = new(StringComparer.Ordinal);
    private ITimer? _debounceTimer;
    private bool _hasPendingChanges;
    private bool _serverReported;

    public DynamicInventory(IConnectorContext context, int maxDevices = 10000)
    {
        _context = context;
        _maxDevices = maxDevices;
    }

    /// <summary>The devices known from before. Their attributes are made from the rules as they are now.</summary>
    public async Task RestoreAsync(IReadOnlyList<MappingRule> rules, CancellationToken ct)
    {
        var bytes = await _context.Store.GetAsync(InventoryStoreKey, ct).ConfigureAwait(false);
        if (bytes == null || bytes.Length == 0) return;

        try
        {
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.TryGetProperty("devices", out var devArr) && devArr.ValueKind == JsonValueKind.Array)
            {
                lock (_lock)
                {
                    foreach (var item in devArr.EnumerateArray())
                    {
                        var nativeId = item.GetProperty("nativeId").GetString()!;
                        var type = item.GetProperty("type").GetString()!;
                        var name = item.TryGetProperty("name", out var nEl) ? nEl.GetString()! : nativeId;
                        var attributes = new Dictionary<string, WpValue>();
                        if (item.TryGetProperty("rule", out var ruleId) && rules.FirstOrDefault(r => r.Id == ruleId.GetString()) is { } rule
                            && item.TryGetProperty("captures", out var found) && found.Deserialize<Dictionary<string, string>>() is { } captures)
                        {
                            attributes = AttributesOf(rule, captures);
                            _origins[nativeId] = (rule.Id, captures);
                        }

                        _devices[nativeId] = new InventoryDeviceItem(nativeId, "broker", null, type, "1.0.0", name, attributes, [], []);
                    }
                }
            }
        }
        catch
        {
        }
    }

    public void ReportBrokerServer(string brokerNativeId, string host, int port)
    {
        lock (_lock)
        {
            if (_serverReported) return;
            _serverReported = true;
        }

        var serverItem = new InventoryServerItem(
            NativeId: brokerNativeId,
            ParentNativeId: null,
            TypeId: "mqtt.broker",
            TypeVersion: "1.0.0",
            VendorName: $"MQTT Broker ({host}:{port})",
            VendorAttributes: new Dictionary<string, WpValue>());

        var snapshot = new InventorySnapshot(
            Servers: [serverItem],
            Devices: [],
            IsComplete: false);

        _context.Sink.ReportInventoryChanged(snapshot);
    }

    public bool TryTrackDevice(string nativeId, MappingRule rule, Dictionary<string, string> captures, out InventoryDeviceItem? deviceItem)
    {
        lock (_lock)
        {
            if (_devices.TryGetValue(nativeId, out var existing))
            {
                deviceItem = existing;
                return false;
            }

            if (_devices.Count >= _maxDevices)
            {
                deviceItem = null;
                return false;
            }

            deviceItem = CreateDeviceItem(nativeId, rule, captures);
            _devices[nativeId] = deviceItem;
            if (deviceItem.VendorAttributes.Count > 0)
            {
                _origins[nativeId] = (rule.Id, captures);
            }

            _hasPendingChanges = true;

            ScheduleDebouncedFlush();
            return true;
        }
    }

    private static InventoryDeviceItem CreateDeviceItem(string nativeId, MappingRule rule, Dictionary<string, string> captures)
    {
        var type = !string.IsNullOrEmpty(rule.DeviceTypeTemplate)
            ? ValueMapper.Substitute(rule.DeviceTypeTemplate, captures)
            : "mqtt.device";

        var name = !string.IsNullOrEmpty(rule.DeviceNameTemplate)
            ? ValueMapper.Substitute(rule.DeviceNameTemplate, captures)
            : null;

        return new InventoryDeviceItem(
            NativeId: nativeId,
            ServerNativeId: "broker",
            ParentNativeId: null,
            TypeId: type,
            TypeVersion: "1.0.0",
            VendorName: name ?? nativeId,
            VendorAttributes: AttributesOf(rule, captures),
            UnsupportedOptionalCapabilities: [],
            Links: []);
    }

    private static Dictionary<string, WpValue> AttributesOf(MappingRule rule, IReadOnlyDictionary<string, string> captures)
    {
        var attributes = rule.DeviceAttributes.ToDictionary(
            a => a.Key,
            a => a.Value.Kind == WpValueKind.String ? WpValue.String(ValueMapper.Substitute(a.Value.AsString(), captures)) : a.Value,
            StringComparer.Ordinal);
        if (rule.DeviceLocationHintTemplate is { Length: > 0 } hint && ValueMapper.Substitute(hint, captures).Trim() is { Length: > 0 } place)
        {
            attributes[SuggestedLocation] = WpValue.String(place);
        }

        return attributes;
    }

    private void ScheduleDebouncedFlush()
    {
        _debounceTimer?.Dispose();
        _debounceTimer = _context.Time.CreateTimer(
            _ => FlushChanges(),
            null,
            TimeSpan.FromSeconds(2),
            Timeout.InfiniteTimeSpan);
    }

    public void FlushPending()
    {
        lock (_lock)
        {
            if (!_hasPendingChanges) return;
            FlushChanges();
        }
    }

    private void FlushChanges()
    {
        List<InventoryDeviceItem> currentSnapshot;
        Dictionary<string, (string Rule, IReadOnlyDictionary<string, string> Captures)> origins;
        lock (_lock)
        {
            if (!_hasPendingChanges) return;
            _hasPendingChanges = false;
            currentSnapshot = _devices.Values.ToList();
            origins = new(_origins, StringComparer.Ordinal);
        }

        var snapshot = new InventorySnapshot(
            Servers: [],
            Devices: currentSnapshot,
            IsComplete: false);

        _context.Sink.ReportInventoryChanged(snapshot);

        var serializable = new
        {
            devices = currentSnapshot.Select(d => origins.TryGetValue(d.NativeId, out var origin)
                ? (object)new { nativeId = d.NativeId, type = d.TypeId, name = d.VendorName, rule = origin.Rule, captures = origin.Captures }
                : new { nativeId = d.NativeId, type = d.TypeId, name = d.VendorName })
        };

        var bytes = System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(serializable));
        var vt = _context.Store.SetAsync(InventoryStoreKey, bytes, CancellationToken.None);
        if (!vt.IsCompletedSuccessfully)
        {
            _ = vt.AsTask();
        }
    }

    public IReadOnlyList<InventoryDeviceItem> GetAllDevices()
    {
        lock (_lock)
        {
            return _devices.Values.ToList();
        }
    }
}
