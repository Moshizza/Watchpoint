namespace Watchpoint.Api.Contracts.Live;

/// <summary>Settings of the live hub (spec API §9, §8.7): section <c>Live</c>.</summary>
public sealed class LiveOptions
{
    /// <summary>Gets or sets the queued messages per connection above which overflow handling starts (<c>Live:OutboundQueueMax</c>).</summary>
    public int OutboundQueueMax { get; set; } = 10_000;

    /// <summary>Gets or sets the messages sent per second and connection (<c>Live:MessagesPerSecond</c>).</summary>
    public int MessagesPerSecond { get; set; } = 500;

    /// <summary>Gets or sets how long an expired token is tolerated (<c>Live:TokenExpiryGrace</c>, ISO 8601 duration in configuration).</summary>
    public TimeSpan TokenExpiryGrace { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Gets or sets a value indicating whether the JSON hub protocol is accepted besides MessagePack (<c>Live:AllowJsonProtocol</c>).</summary>
    public bool AllowJsonProtocol { get; set; }

    /// <summary>Gets or sets the live connections one session may hold.</summary>
    public int MaxConnectionsPerSession { get; set; } = 4;

    /// <summary>Gets or sets the subscriptions one connection may hold.</summary>
    public int MaxSubscriptionsPerConnection { get; set; } = 50;

    /// <summary>Gets or sets the items of one snapshot chunk.</summary>
    public int SnapshotChunkSize { get; set; } = 500;
}
