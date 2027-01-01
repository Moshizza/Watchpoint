using MessagePack;
using Watchpoint.Api.Contracts.Live;

namespace Watchpoint.State.Contracts;

/// <summary>A property value on the live wire (spec API §8.5): the value is its compact JSON form (<c>null</c> when never received).</summary>
/// <param name="ValueJson">The value as JSON text.</param>
/// <param name="Quality">The effective quality (<c>stale</c> when the server is unavailable).</param>
/// <param name="SourceTime">The time of the value in the integrated system.</param>
/// <param name="ReceivedTime">When this node received the value.</param>
/// <param name="LastSeen">The last time the value was observed.</param>
/// <param name="Sequence">The event log sequence of the record that produced the value.</param>
[MessagePackObject]
public sealed record LivePropertyItem(
    [property: Key(0)] string? ValueJson,
    [property: Key(1)] string Quality,
    [property: Key(2)] DateTimeOffset? SourceTime,
    [property: Key(3)] DateTimeOffset? ReceivedTime,
    [property: Key(4)] DateTimeOffset? LastSeen,
    [property: Key(5)] long Sequence);

/// <summary>The health of a device on the live wire (STA §7.1).</summary>
/// <param name="Connectivity">The connectivity.</param>
/// <param name="Faults">The active faults.</param>
/// <param name="Reason">The reason of the state.</param>
/// <param name="LastContact">The last contact.</param>
/// <param name="Since">Since when the state holds.</param>
[MessagePackObject]
public sealed record LiveHealthItem(
    [property: Key(0)] string Connectivity,
    [property: Key(1)] IReadOnlyList<string> Faults,
    [property: Key(2)] string? Reason,
    [property: Key(3)] DateTimeOffset? LastContact,
    [property: Key(4)] DateTimeOffset? Since);

/// <summary>Snapshot item of the <c>devices</c> topic: the STA §7.1 state plus the display name.</summary>
/// <param name="Id">The device or server id.</param>
/// <param name="DisplayName">The display name in the default culture.</param>
/// <param name="Kind"><c>device</c> or <c>server</c>.</param>
/// <param name="TypeId">The type id.</param>
/// <param name="TypeVersion">The type version.</param>
/// <param name="Overall">The overall state.</param>
/// <param name="Underlying">The state before overrides.</param>
/// <param name="Cause">The property that decides the overall state.</param>
/// <param name="ServerUnavailable">Whether the hosting server is unavailable.</param>
/// <param name="Health">The health.</param>
/// <param name="Properties">The properties by path.</param>
/// <param name="Sequence">The last sequence applied to the entity.</param>
/// <param name="UpdatedAt">When the state last changed (STA §7.1).</param>
[MessagePackObject]
public sealed record DeviceStateItem(
    [property: Key(0)] Guid Id,
    [property: Key(1)] string? DisplayName,
    [property: Key(2)] string Kind,
    [property: Key(3)] string TypeId,
    [property: Key(4)] string TypeVersion,
    [property: Key(5)] string Overall,
    [property: Key(6)] string Underlying,
    [property: Key(7)] string? Cause,
    [property: Key(8)] bool ServerUnavailable,
    [property: Key(9)] LiveHealthItem Health,
    [property: Key(10)] IReadOnlyDictionary<string, LivePropertyItem> Properties,
    [property: Key(11)] long Sequence,
    [property: Key(12)] DateTimeOffset UpdatedAt);

/// <summary>Delta item of the <c>devices</c> topic; later deltas of the same device merge into it (union of paths, latest wins).</summary>
/// <param name="Id">The device id.</param>
/// <param name="Seq">The sequence of the change.</param>
/// <param name="Changed">The changed properties by path.</param>
/// <param name="Health">The new health, when it changed.</param>
/// <param name="Overall">The new overall state, when it changed.</param>
/// <param name="ServerUnavailable">Whether the hosting server is unavailable, sent with every change of the health, the availability or the overall state.</param>
/// <param name="UpdatedAt">When the state last changed (STA §7.1); <see langword="null"/> from a node of an older version.</param>
[MessagePackObject]
public sealed record DeviceStateDeltaItem(
    [property: Key(0)] Guid Id,
    [property: Key(1)] long Seq,
    [property: Key(2)] IReadOnlyDictionary<string, LivePropertyItem> Changed,
    [property: Key(3)] LiveHealthItem? Health,
    [property: Key(4)] string? Overall,
    [property: Key(5)] bool? ServerUnavailable,
    [property: Key(6)] DateTimeOffset? UpdatedAt = null) : ILiveDeltaItem
{
    /// <inheritdoc />
    public object Merge(object later)
    {
        ArgumentNullException.ThrowIfNull(later);
        var next = (DeviceStateDeltaItem)later;
        var changed = new Dictionary<string, LivePropertyItem>(Changed);
        foreach (var (path, value) in next.Changed)
        {
            changed[path] = value;
        }

        return new DeviceStateDeltaItem(Id, next.Seq, changed, next.Health ?? Health, next.Overall ?? Overall, next.ServerUnavailable ?? ServerUnavailable, next.UpdatedAt ?? UpdatedAt);
    }
}

/// <summary>Item of the <c>aggregates</c> topic: the counts of one scope (snapshot and delta).</summary>
/// <param name="Kind">The scope kind (<c>location</c>, <c>server</c>, <c>tag</c>, <c>site</c>).</param>
/// <param name="ScopeId">The scope id.</param>
/// <param name="Total">The total number of entities.</param>
/// <param name="ByState">The count per overall state; zero counts omitted.</param>
[MessagePackObject]
public sealed record AggregateItem(
    [property: Key(0)] string Kind,
    [property: Key(1)] Guid ScopeId,
    [property: Key(2)] int Total,
    [property: Key(3)] IReadOnlyDictionary<string, int> ByState) : ILiveDeltaItem
{
    /// <inheritdoc />
    public object Merge(object later) => later;
}

/// <summary>
/// The changed scopes of one change of the <c>aggregates</c> topic: a location and its parents change under one sequence,
/// so they are sent as one delta with an <see cref="AggregateItem"/> per scope.
/// </summary>
/// <param name="Scopes">The counts by scope.</param>
public sealed record AggregateDelta(IReadOnlyDictionary<AggregateScope, AggregateItem> Scopes) : ILiveDeltaBatch, ILiveDeltaItem
{
    /// <inheritdoc />
    public IReadOnlyList<object> Items => [.. Scopes.Values];

    /// <inheritdoc />
    public object Merge(object later)
    {
        ArgumentNullException.ThrowIfNull(later);
        var merged = new Dictionary<AggregateScope, AggregateItem>(Scopes);
        foreach (var (scope, item) in ((AggregateDelta)later).Scopes)
        {
            merged[scope] = item;
        }

        return new AggregateDelta(merged);
    }
}
