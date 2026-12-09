using MessagePack;

namespace Watchpoint.Events.Contracts;

/// <summary>
/// One event on the <c>events</c> topic: the journal DTO of <c>GET /api/v1/events</c> (masked for the subscriber) as
/// JSON, so the client reads one shape for live and history (spec EVT §8).
/// </summary>
/// <param name="Id">Event id (the client de-duplicates the snapshot/delta overlap with it).</param>
/// <param name="ReceivedTime">Received time, the order of the journal.</param>
/// <param name="EventJson">The event DTO serialised with the API options.</param>
[MessagePackObject]
public sealed record EventLiveItem(
    [property: Key(0)] Guid Id,
    [property: Key(1)] DateTimeOffset ReceivedTime,
    [property: Key(2)] string EventJson);
