using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Integration.Abstractions.Context;

/// <summary>
/// Receives what a connector observes (INT §7.1). <c>Report*</c> methods are non-blocking and thread-safe and buffer
/// (rules S1–S6): call <see cref="FlushAsync(CancellationToken)"/> at least once per loop iteration and before persisting an event cursor.
/// A report for a device or server that is not imported is held for a short time (IRT §7.4): it is delivered if an
/// inventory reconciliation imports its target meanwhile, else dropped and counted as unknown.
/// </summary>
public interface IObservationSink
{
    /// <summary>Reports a property value.</summary>
    /// <param name="device">The device.</param>
    /// <param name="propertyPath">The property path, e.g. <c>doorPosition.position</c>.</param>
    /// <param name="value">The value, matching the property type.</param>
    /// <param name="quality">The quality.</param>
    /// <param name="sourceTime">The time in the integrated system, if known.</param>
    /// <param name="unit">The unit of a numeric value, if different from the property's (converted by MOD).</param>
    /// <param name="causedByCommand">The command that caused the change, if known.</param>
    void ReportProperty(DeviceKey device, string propertyPath, WpValue value, Quality quality = Quality.Good,
        DateTimeOffset? sourceTime = null, string? unit = null, Guid? causedByCommand = null);

    /// <summary>Reports an event.</summary>
    /// <param name="device">The device.</param>
    /// <param name="eventPath">The event path, e.g. <c>doorPosition.forced</c>.</param>
    /// <param name="payload">The payload fields.</param>
    /// <param name="sourceTime">The time in the integrated system, if known.</param>
    void ReportEvent(DeviceKey device, string eventPath, IReadOnlyDictionary<string, WpValue>? payload = null,
        DateTimeOffset? sourceTime = null);

    /// <summary>
    /// Reports an event the integrated system names with a key of its own (INT S7), so that one read again is recorded once: a
    /// connector stores its cursor after the flush, and a process that ends between the two reads the last events again.
    /// </summary>
    /// <remarks>
    /// The same event is the same device, path, key, source time and payload. Each of them must therefore be what the system says,
    /// not what this process adds (a time of receipt, a counter). A sink that knows no keys takes it as
    /// <see cref="ReportEvent"/> does.
    /// </remarks>
    /// <param name="device">The device.</param>
    /// <param name="eventPath">The event path, e.g. <c>doorPosition.forced</c>.</param>
    /// <param name="key">What the system calls the event, e.g. its number; empty: none.</param>
    /// <param name="sourceTime">The time in the integrated system.</param>
    /// <param name="payload">The payload fields.</param>
    void ReportKeyedEvent(DeviceKey device, string eventPath, string key, DateTimeOffset sourceTime,
        IReadOnlyDictionary<string, WpValue>? payload = null) => ReportEvent(device, eventPath, payload, sourceTime);

    /// <summary>Reports the full health state of a device.</summary>
    /// <param name="device">The device.</param>
    /// <param name="connectivity">The connectivity.</param>
    /// <param name="faults">Active faults, e.g. <c>batteryLow</c>.</param>
    /// <param name="reason">A short technical reason.</param>
    void ReportDeviceHealth(DeviceKey device, Connectivity connectivity, IReadOnlyList<string>? faults = null, string? reason = null);

    /// <summary>Reports the full health state of a server.</summary>
    /// <param name="serverNativeId">The server's native id.</param>
    /// <param name="connectivity">The connectivity.</param>
    /// <param name="faults">Active faults.</param>
    /// <param name="reason">A short technical reason.</param>
    void ReportServerHealth(string serverNativeId, Connectivity connectivity, IReadOnlyList<string>? faults = null, string? reason = null);

    /// <summary>Reports a server property value.</summary>
    /// <param name="serverNativeId">The server's native id.</param>
    /// <param name="propertyPath">The property path.</param>
    /// <param name="value">The value.</param>
    /// <param name="quality">The quality.</param>
    /// <param name="sourceTime">The time in the integrated system, if known.</param>
    void ReportServerProperty(string serverNativeId, string propertyPath, WpValue value, Quality quality = Quality.Good,
        DateTimeOffset? sourceTime = null);

    /// <summary>Reports that the inventory changed; the runtime reconciles it with the registry (REG §8).</summary>
    /// <param name="partialOrComplete">The changed part, or the complete inventory.</param>
    void ReportInventoryChanged(InventorySnapshot partialOrComplete);

    /// <summary>
    /// Completes when everything reported before the call is durable (in the event log) or rejected, except the reports still
    /// held because their device or server is not imported yet, and the first states of devices since the connection was made
    /// (IRT §8.3): the flush does not wait for them.
    /// </summary>
    /// <remarks>
    /// Such a report is counted in a later flush, as accepted or as unknown. A connector that acknowledges its source or
    /// stores a cursor uses <see cref="FlushAsync(IReadOnlyCollection{DeviceKey}, CancellationToken)"/> instead: it also
    /// waits for the held reports and the first states of these devices.
    /// </remarks>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Counts of what was flushed.</returns>
    ValueTask<SinkFlushResult> FlushAsync(CancellationToken ct);

    /// <summary>
    /// Like <see cref="FlushAsync(CancellationToken)"/>, and also waits until no report of <paramref name="devices"/> made
    /// before the call is held or waits as a first state any more: each one is durable, rejected, or dropped as unknown. Only then may a connector
    /// acknowledge those reports to its source.
    /// </summary>
    /// <remarks>
    /// The wait can take as long as a report is held (IRT §7.4), so a connector awaits it apart from its receive loop:
    /// one device that is not imported must not delay the others. A sink that never holds reports needs no implementation
    /// of its own.
    /// </remarks>
    /// <param name="devices">The devices whose reports are to be acknowledged.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Counts of what was flushed.</returns>
    /// <exception cref="OperationCanceledException">
    /// Cancelled, or the connection stopped first: the reports may be lost, so the source must not be acknowledged.
    /// </exception>
    ValueTask<SinkFlushResult> FlushAsync(IReadOnlyCollection<DeviceKey> devices, CancellationToken ct) => FlushAsync(ct);
}

/// <summary>What a flush processed.</summary>
/// <param name="Accepted">Reports written to the event log.</param>
/// <param name="Rejected">Reports rejected (invalid values; logged by the runtime).</param>
/// <param name="UnknownDevices">Reports dropped because their device was not imported in time (those still held are not counted).</param>
public sealed record SinkFlushResult(int Accepted, int Rejected, int UnknownDevices);
