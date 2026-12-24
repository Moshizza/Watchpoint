using System.Text.Json;
using MessagePack;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Health.Internal.Api;

namespace Watchpoint.Health.Contracts;

/// <summary>
/// One item of the <c>health</c> topic (spec HLT §9): the snapshot of <c>GET /api/v1/health</c>, or a delta of it, as
/// JSON written with the API options, so the client reads one shape for live and REST.
/// </summary>
[MessagePackObject]
public sealed class HealthLiveItem : ILiveDeltaItem
{
    private readonly HealthDelta? _delta;
    private string? _json;

    /// <summary>Initialises an item from its JSON.</summary>
    /// <param name="json">The snapshot or delta.</param>
    public HealthLiveItem(string json) => _json = json;

    private HealthLiveItem(HealthDelta delta) => _delta = delta;

    /// <summary>Gets the snapshot or the delta.</summary>
    [Key(0)]
    public string Json => _json ??= JsonSerializer.Serialize(_delta, ApiJson.Options);

    /// <summary>Folds a later delta into this one, for a client that has not read this one yet.</summary>
    /// <param name="later">The later delta.</param>
    /// <returns>The combined delta.</returns>
    public object Merge(object later) =>
        _delta is not null && later is HealthLiveItem { _delta: { } next } ? Of(_delta.Merge(next)) : later;

    internal static HealthLiveItem Of(HealthSnapshot snapshot) => new(JsonSerializer.Serialize(snapshot, ApiJson.Options));

    // Written as JSON only when it is sent: a delta that is merged while it waits is never written.
    internal static HealthLiveItem Of(HealthDelta delta) => new(delta);
}
