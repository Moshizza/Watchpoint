using Shouldly;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Sdk.Polling;
using Watchpoint.Kernel.Values;
using Xunit;

namespace Watchpoint.Integration.Sdk.Tests;

public sealed class ReadOrderTests
{
    private static readonly DeviceKey _door = new("s", "door");

    [Fact]
    public void INT_U_045_A_value_of_an_earlier_read_is_left_out_once_a_later_read_has_reported_the_property()
    {
        var sink = new RecordingSink();
        var order = new ReadOrder();
        var poll = order.Begin();
        var readBack = order.Begin();

        order.Report(sink, readBack, _door, "lock", WpValue.String("unlocked")).ShouldBeTrue();
        order.Report(sink, poll, _door, "lock", WpValue.String("locked")).ShouldBeFalse();

        // Only that property of that device; and the next read counts again.
        order.Report(sink, poll, _door, "position", WpValue.String("closed")).ShouldBeTrue();
        order.Report(sink, poll, new DeviceKey("s", "gate"), "lock", WpValue.String("locked")).ShouldBeTrue();
        order.Report(sink, order.Begin(), _door, "lock", WpValue.String("locked")).ShouldBeTrue();

        sink.Properties.Where(p => p.Device == _door && p.PropertyPath == "lock").Select(p => p.Value.AsString()).ShouldBe(["unlocked", "locked"]);
    }

    private sealed class RecordingSink : IObservationSink
    {
        public List<(DeviceKey Device, string PropertyPath, WpValue Value)> Properties { get; } = [];

        public void ReportProperty(DeviceKey device, string propertyPath, WpValue value, Quality quality = Quality.Good, DateTimeOffset? sourceTime = null, string? unit = null, Guid? causedByCommand = null) =>
            Properties.Add((device, propertyPath, value));

        public void ReportDeviceHealth(DeviceKey device, Connectivity connectivity, IReadOnlyList<string>? faults = null, string? reason = null) { }

        public void ReportEvent(DeviceKey device, string eventPath, IReadOnlyDictionary<string, WpValue>? payload = null, DateTimeOffset? sourceTime = null) { }

        public void ReportInventoryChanged(InventorySnapshot partialOrComplete) { }

        public void ReportServerHealth(string serverNativeId, Connectivity connectivity, IReadOnlyList<string>? faults = null, string? reason = null) { }

        public void ReportServerProperty(string serverNativeId, string propertyPath, WpValue value, Quality quality = Quality.Good, DateTimeOffset? sourceTime = null) { }

        public ValueTask<SinkFlushResult> FlushAsync(CancellationToken ct) => ValueTask.FromResult(new SinkFlushResult(0, 0, 0));
    }
}
