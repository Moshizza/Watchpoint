using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integrations.HostProtocol;
using Watchpoint.Kernel.Protobuf;
using Watchpoint.Kernel.Values;
using Model = Watchpoint.Integration.Abstractions.Model;

namespace Watchpoint.IntegrationHost.Context;

/// <summary>The sink of one instance: reports go to the session's <see cref="ObservationBatcher"/>; the node's sink applies the S rules on ingest.</summary>
internal sealed class HostSink(string instance, ObservationBatcher batcher) : IObservationSink
{
    public void ReportProperty(Model.DeviceKey device, string propertyPath, WpValue value, Kernel.Values.Quality quality = Kernel.Values.Quality.Good,
        DateTimeOffset? sourceTime = null, string? unit = null, Guid? causedByCommand = null)
    {
        var report = new PropertyReport { Device = device.ToProto(), Path = propertyPath, Value = value.ToProto(), Quality = quality.ToProto() };
        if (sourceTime is { } at)
        {
            report.SourceTimeUs = WpValueProto.ToMicroseconds(at);
        }

        if (unit is not null)
        {
            report.Unit = unit;
        }

        if (causedByCommand is { } command)
        {
            report.CausedByCommand = command.ToString("D");
        }

        batcher.Enqueue(new Observation { InstanceId = instance, Property = report });
    }

    public void ReportEvent(Model.DeviceKey device, string eventPath, IReadOnlyDictionary<string, WpValue>? payload = null, DateTimeOffset? sourceTime = null) =>
        Event(device, eventPath, payload, sourceTime, null);

    public void ReportKeyedEvent(Model.DeviceKey device, string eventPath, string key, DateTimeOffset sourceTime, IReadOnlyDictionary<string, WpValue>? payload = null) =>
        Event(device, eventPath, payload, sourceTime, key);

    private void Event(Model.DeviceKey device, string eventPath, IReadOnlyDictionary<string, WpValue>? payload, DateTimeOffset? sourceTime, string? key)
    {
        var report = new EventReport { Device = device.ToProto(), Path = eventPath, Payload = WpValueProto.ToProto(payload) };
        if (sourceTime is { } at)
        {
            report.SourceTimeUs = WpValueProto.ToMicroseconds(at);
        }

        if (!string.IsNullOrEmpty(key))
        {
            report.Key = key;
        }

        batcher.Enqueue(new Observation { InstanceId = instance, Event = report });
    }

    public void ReportDeviceHealth(Model.DeviceKey device, Kernel.Values.Connectivity connectivity, IReadOnlyList<string>? faults = null, string? reason = null)
    {
        var report = new DeviceHealthReport { Device = device.ToProto(), Connectivity = connectivity.ToProto(), Faults = { faults ?? [] } };
        if (reason is not null)
        {
            report.Reason = reason;
        }

        batcher.Enqueue(new Observation { InstanceId = instance, DeviceHealth = report });
    }

    public void ReportServerHealth(string serverNativeId, Kernel.Values.Connectivity connectivity, IReadOnlyList<string>? faults = null, string? reason = null)
    {
        var report = new ServerHealthReport { ServerNativeId = serverNativeId, Connectivity = connectivity.ToProto(), Faults = { faults ?? [] } };
        if (reason is not null)
        {
            report.Reason = reason;
        }

        batcher.Enqueue(new Observation { InstanceId = instance, ServerHealth = report });
    }

    public void ReportServerProperty(string serverNativeId, string propertyPath, WpValue value, Kernel.Values.Quality quality = Kernel.Values.Quality.Good,
        DateTimeOffset? sourceTime = null)
    {
        var report = new ServerPropertyReport { ServerNativeId = serverNativeId, Path = propertyPath, Value = value.ToProto(), Quality = quality.ToProto() };
        if (sourceTime is { } at)
        {
            report.SourceTimeUs = WpValueProto.ToMicroseconds(at);
        }

        batcher.Enqueue(new Observation { InstanceId = instance, ServerProperty = report });
    }

    public void ReportInventoryChanged(Model.InventorySnapshot partialOrComplete) =>
        batcher.Enqueue(new Observation { InstanceId = instance, InventoryChanged = partialOrComplete.ToProto() });

    public ValueTask<SinkFlushResult> FlushAsync(CancellationToken ct) => batcher.FlushAsync(instance, ct);

    public ValueTask<SinkFlushResult> FlushAsync(IReadOnlyCollection<Model.DeviceKey> devices, CancellationToken ct) => batcher.FlushAsync(instance, devices, ct);
}
