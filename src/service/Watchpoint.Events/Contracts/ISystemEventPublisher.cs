using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Events.Contracts;

/// <summary>Publishes registered system events (spec EVT §6).</summary>
public interface ISystemEventPublisher
{
    /// <summary>Publishes an event: device-bound events go to the partition of the device, the others to the system stream.</summary>
    /// <param name="kind">The registered kind.</param>
    /// <param name="payload">The payload, validated against the definition.</param>
    /// <param name="relatedEntity">The device or server, required for device-bound events.</param>
    /// <param name="origin">Who produced the event.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task that completes when the log acknowledged the record.</returns>
    /// <exception cref="ArgumentException">The kind is unknown, the payload does not match the definition, or the entity is missing.</exception>
    ValueTask PublishAsync(string kind, IReadOnlyDictionary<string, WpValue> payload, Guid? relatedEntity, RecordOrigin origin, CancellationToken ct);

    /// <summary>
    /// Publishes an event under a record id chosen by the caller: the log stores an id once (within its duplicate window), so
    /// an event that may already be stored can be published again, also by another node.
    /// </summary>
    /// <param name="eventId">The record id.</param>
    /// <param name="kind">The registered kind.</param>
    /// <param name="payload">The payload, validated against the definition.</param>
    /// <param name="relatedEntity">The device or server, required for device-bound events.</param>
    /// <param name="origin">Who produced the event.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task that completes when the log acknowledged the record.</returns>
    /// <exception cref="ArgumentException">The kind is unknown, the payload does not match the definition, or the entity is missing.</exception>
    ValueTask PublishAsync(Guid eventId, string kind, IReadOnlyDictionary<string, WpValue> payload, Guid? relatedEntity, RecordOrigin origin, CancellationToken ct);
}
