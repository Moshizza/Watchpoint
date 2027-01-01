using System.Text.Json;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Api.Contracts.Live;

/// <summary>A subscribable topic of the live hub (spec API §8.5); modules register theirs with <see cref="LiveServiceCollectionExtensions.AddLiveTopic{T}"/>.</summary>
public interface ILiveTopic
{
    /// <summary>Gets the topic name (<c>devices</c>, <c>aggregates</c>…).</summary>
    string Name { get; }

    /// <summary>Gets the permission a subscriber needs, <see langword="null"/> when authentication is enough.</summary>
    PermissionCode? Permission { get; }

    /// <summary>
    /// Gets a value indicating whether the topic itself narrows what it sends to the subscriber's rights, and empties it when
    /// they are gone. Otherwise the hub ends a subscription whose user no longer holds <see cref="Permission"/>, with
    /// <c>Resync("common.forbidden")</c> and nothing after it (spec API §8.6).
    /// </summary>
    bool FiltersByRights => false;

    /// <summary>Gets a value indicating whether deltas keyed by item id can replace pending ones (<see cref="ILiveDeltaItem"/>).</summary>
    bool Coalescable { get; }

    /// <summary>Gets the subscriptions of this topic one connection may hold, <see langword="null"/> for the hub limit only.</summary>
    int? MaxPerConnection { get; }

    /// <summary>
    /// Gets a value indicating whether the topic shows what operators see on their screens. Any other topic is refused while the
    /// node cannot confirm the sessions (API §4, IDN §6.2), so <see langword="true"/> is never for configuration or administration.
    /// </summary>
    bool OperationRead => false;

    /// <summary>
    /// Gets the type of every item the topic sends, in snapshots and deltas (for a <see cref="ILiveDeltaBatch"/>, the
    /// types of its items). Each one has a MessagePack form (spec API §8.3); the hub refuses a type that is not listed.
    /// </summary>
    IReadOnlyList<Type> ItemTypes { get; }

    /// <summary>Creates a subscription; nothing is sent before <see cref="ILiveSubscription.StartAsync"/>.</summary>
    /// <param name="user">The subscriber.</param>
    /// <param name="filter">The filter (<c>{}</c> when none).</param>
    /// <param name="resumeFrom">The last sequence the client has seen.</param>
    /// <param name="sink">Where the subscription sends snapshots and deltas.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The subscription, or <c>api.live.filter_invalid</c> / <c>api.live.too_many_devices</c>…</returns>
    ValueTask<Result<ILiveSubscription>> CreateAsync(ICurrentUser user, JsonElement filter, long? resumeFrom, ILiveSink sink, CancellationToken ct);
}

/// <summary>One subscription of a connection (spec API §8.5).</summary>
public interface ILiveSubscription : IAsyncDisposable
{
    /// <summary>Sends the snapshot (or resumes) and starts delivering deltas.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Whether it resumed and the sequence it is at.</returns>
    ValueTask<SubscribeOutcome> StartAsync(CancellationToken ct);

    /// <summary>Applies a new filter: items removed stop, items added are sent as a snapshot.</summary>
    /// <param name="filter">The new filter.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Success or <c>api.live.filter_invalid</c>.</returns>
    ValueTask<Result> UpdateFilterAsync(JsonElement filter, CancellationToken ct);

    /// <summary>
    /// Re-resolves the filter against the user's current rights, tells the client to drop its state
    /// (<see cref="ILiveSink.Resync"/>) and sends a new snapshot.
    /// </summary>
    /// <param name="reason">The resync reason (<c>overflow</c>, <c>rightsChanged</c>…).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    ValueTask ResyncAsync(string reason, CancellationToken ct);
}

/// <summary>The outcome of <see cref="ILiveSubscription.StartAsync"/>.</summary>
/// <param name="Resumed">Whether the subscription resumed instead of sending a snapshot.</param>
/// <param name="Sequence">The sequence the snapshot is at, or the resume position.</param>
public readonly record struct SubscribeOutcome(bool Resumed, long Sequence);

/// <summary>Where a subscription delivers its messages; thread-safe (spec API §8.5).</summary>
public interface ILiveSink
{
    /// <summary>Gets the id of the subscription this sink belongs to.</summary>
    string SubscriptionId { get; }

    /// <summary>Adds one chunk of the snapshot; the snapshot is sent when <paramref name="last"/> is <see langword="true"/>.</summary>
    /// <param name="sequence">The sequence the snapshot is at.</param>
    /// <param name="items">The items of this chunk.</param>
    /// <param name="last">Whether this is the last chunk.</param>
    void Snapshot(long sequence, IReadOnlyList<object> items, bool last);

    /// <summary>Queues a delta; for coalescable topics it replaces or merges a pending delta with the same key.</summary>
    /// <param name="sequence">The sequence of the change.</param>
    /// <param name="item">The item.</param>
    /// <param name="coalesceKey">The key, e.g. the device id.</param>
    void Delta(long sequence, object item, string? coalesceKey);

    /// <summary>Drops every pending message of the subscription and tells the client to drop its state.</summary>
    /// <param name="reason">The reason.</param>
    void Resync(string reason);
}

/// <summary>A delta item that can absorb a later delta with the same key (spec API §8.6).</summary>
public interface ILiveDeltaItem
{
    /// <summary>Returns this item updated with <paramref name="later"/> (union of changes, latest values win).</summary>
    /// <param name="later">The later delta item, of the same type.</param>
    /// <returns>The merged item.</returns>
    object Merge(object later);
}

/// <summary>
/// Several delta items that belong to one change: sent as one message with every item, because a client applies only
/// the first delta of a sequence (spec API §8.4).
/// </summary>
public interface ILiveDeltaBatch
{
    /// <summary>Gets the items, each serialised by its own type.</summary>
    IReadOnlyList<object> Items { get; }
}

/// <summary>Publishes system-wide information to the hub (spec API §8.3, §8.5 <c>system</c>); the host feeds it from MNT and LIC.</summary>
public interface ILiveSystemPublisher
{
    /// <summary>Sends a notice to every connection.</summary>
    /// <param name="notice">The notice.</param>
    void PublishNotice(NoticeMessage notice);

    /// <summary>Sets the maintenance state; <c>system</c> subscriptions receive a delta.</summary>
    /// <param name="active">Whether maintenance is active.</param>
    void SetMaintenance(bool active);

    /// <summary>Sets the licence banner state; <c>system</c> subscriptions receive a delta.</summary>
    /// <param name="banner">The banner code, <see langword="null"/> for none.</param>
    /// <param name="until">The date the banner is about, if any.</param>
    /// <param name="only">The permission one must hold to be told; <see langword="null"/> tells everybody.</param>
    void SetLicenceBanner(string? banner, DateTimeOffset? until = null, PermissionCode? only = null);

    /// <summary>Sets what the screens of this node have to say about its cluster; <c>system</c> subscriptions receive a delta.</summary>
    /// <param name="alert">The code (<c>drainedAlone</c>), <see langword="null"/> for none.</param>
    void SetClusterAlert(string? alert);
}

/// <summary>Tells the hub about events that concern open connections (spec API §8.6).</summary>
public interface ILiveHubControl
{
    /// <summary>Gets how many client sessions are connected to this node now: each once, however many windows or tabs it has open.</summary>
    int ConnectedSessions { get; }

    /// <summary>The effective rights of <paramref name="user"/> changed (<c>rights.changed</c>): their subscriptions resync.</summary>
    /// <param name="user">The user.</param>
    void RightsChanged(UserId user);

    /// <summary>A session was revoked on this node (those of the other nodes are seen within seconds, IDN §6.2): its connections receive <c>Closing("sessionRevoked")</c> and close.</summary>
    /// <param name="session">The session.</param>
    void SessionRevoked(SessionId session);

    /// <summary>The connections of a session receive <c>Closing</c> with <paramref name="reason"/> and close.</summary>
    /// <param name="session">The session.</param>
    /// <param name="reason">The reason: <c>sessionRevoked</c>, <c>signedInElsewhere</c> or <c>networkNotAllowed</c> (API §8.6).</param>
    void SessionClosed(SessionId session, string reason) => SessionRevoked(session);

    /// <summary>Maintenance started: the connections of the sessions that lose access receive <c>Closing("maintenance")</c> and close.</summary>
    /// <param name="losesAccess">Whether a session is known to end: operation side, and the user is not exempt (MNT §5.1).</param>
    void MaintenanceStarted(Func<SessionId, bool> losesAccess);
}
