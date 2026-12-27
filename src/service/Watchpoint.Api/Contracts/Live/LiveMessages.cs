namespace Watchpoint.Api.Contracts.Live;

/// <summary>A subscription request (spec API §8.2). The filter travels as JSON text: <c>JsonElement</c> has no MessagePack form.</summary>
/// <param name="Topic">The topic name.</param>
/// <param name="Filter">The topic filter as JSON text; <see langword="null"/> or empty is <c>{}</c>.</param>
/// <param name="ResumeFrom">The last sequence the client has seen, to resume instead of receiving a snapshot.</param>
/// <param name="ClientSubscriptionId">An id chosen by the client (so messages can be routed before the result arrives); the server generates one when absent.</param>
/// <param name="FeedEpoch">
/// The <see cref="SubscribeResult.FeedEpoch"/> the client got with the sequences it resumes from. <see cref="ResumeFrom"/> is honoured
/// only when it equals the serving process's epoch; absent or different (another node, a restart) → snapshot (spec API §8.4).
/// </param>
public sealed record SubscriptionRequest(string Topic, string? Filter, long? ResumeFrom, string? ClientSubscriptionId, string? FeedEpoch = null);

/// <summary>An error on the wire (an <c>Error</c> without developer detail).</summary>
/// <param name="Code">The error code.</param>
/// <param name="Args">The error arguments, as text.</param>
/// <param name="Fields">The field errors.</param>
public sealed record LiveError(string Code, IReadOnlyDictionary<string, string> Args, IReadOnlyList<LiveFieldError> Fields);

/// <summary>A field error on the wire.</summary>
/// <param name="Path">The JSON pointer of the field in the filter.</param>
/// <param name="Code">The error code.</param>
/// <param name="Args">The error arguments, as text.</param>
public sealed record LiveFieldError(string Path, string Code, IReadOnlyDictionary<string, string> Args);

/// <summary>The result of <c>Subscribe</c> / <c>UpdateSubscription</c> (spec API §8.2).</summary>
/// <param name="SubscriptionId">The subscription id (the client's, when it gave one).</param>
/// <param name="Resumed">Whether the subscription resumed (deltas follow, no snapshot).</param>
/// <param name="Sequence">The sequence the snapshot or the resume is at.</param>
/// <param name="Error">The error when the request was refused.</param>
/// <param name="FeedEpoch">
/// The sequence domain of the serving process (spec API §8.4): sequences are only comparable within one epoch. The client sends it back
/// with <see cref="SubscriptionRequest.ResumeFrom"/>; empty on a refused request.
/// </param>
public sealed record SubscribeResult(string SubscriptionId, bool Resumed, long Sequence, LiveError? Error, string FeedEpoch = "");

/// <summary>A chunk of the initial state of a subscription (spec API §8.3).</summary>
/// <param name="SubscriptionId">The subscription.</param>
/// <param name="Sequence">The sequence the snapshot is at.</param>
/// <param name="Chunk">The zero-based chunk index.</param>
/// <param name="ChunkCount">The number of chunks of the snapshot.</param>
/// <param name="ItemsMsgPack">A MessagePack array of topic-specific items.</param>
public sealed record SnapshotMessage(string SubscriptionId, long Sequence, int Chunk, int ChunkCount, ReadOnlyMemory<byte> ItemsMsgPack);

/// <summary>A change of a subscription (spec API §8.3).</summary>
/// <param name="SubscriptionId">The subscription.</param>
/// <param name="Sequence">The sequence of the change; deltas of one subscription arrive in sequence order.</param>
/// <param name="ItemsMsgPack">A MessagePack array of topic-specific items.</param>
public sealed record DeltaMessage(string SubscriptionId, long Sequence, ReadOnlyMemory<byte> ItemsMsgPack);

/// <summary>The client must drop the local state of the subscription; a new snapshot follows (spec API §8.3).</summary>
/// <param name="SubscriptionId">The subscription.</param>
/// <param name="Reason"><c>overflow</c>, <c>rightsChanged</c>, <c>filterInvalidated</c> or <c>sequenceGap</c>.</param>
public sealed record ResyncMessage(string SubscriptionId, string Reason);

/// <summary>A system notice (maintenance, licence banner, session warning).</summary>
/// <param name="Code">The notice code.</param>
/// <param name="Args">The notice arguments.</param>
/// <param name="Severity">The severity (<c>info</c>, <c>warning</c>, <c>error</c>).</param>
public sealed record NoticeMessage(string Code, IReadOnlyDictionary<string, string> Args, string Severity);

/// <summary>The server is about to close the connection (spec API §8.3).</summary>
/// <param name="Reason"><c>sessionRevoked</c>, <c>signedInElsewhere</c>, <c>networkNotAllowed</c>, <c>tokenExpired</c>, <c>maintenance</c>, <c>overloaded</c> or <c>shutdown</c>.</param>
public sealed record ClosingMessage(string Reason);

/// <summary>Methods a client calls on the hub (spec API §8.2).</summary>
public interface ILiveHubServer
{
    /// <summary>Starts a subscription.</summary>
    /// <param name="request">The request.</param>
    /// <returns>The result; <see cref="SubscribeResult.Error"/> when refused.</returns>
    Task<SubscribeResult> Subscribe(SubscriptionRequest request);

    /// <summary>Changes the filter of a subscription (e.g. a viewport change).</summary>
    /// <param name="subscriptionId">The subscription.</param>
    /// <param name="request">The new filter (the topic must be the same).</param>
    /// <returns>The result.</returns>
    Task<SubscribeResult> UpdateSubscription(string subscriptionId, SubscriptionRequest request);

    /// <summary>Ends a subscription.</summary>
    /// <param name="subscriptionId">The subscription.</param>
    /// <returns>A task.</returns>
    Task Unsubscribe(string subscriptionId);

    /// <summary>Gives the connection a fresh access token of the same session.</summary>
    /// <param name="accessToken">The new access token.</param>
    /// <returns>A task.</returns>
    Task RenewToken(string accessToken);

    /// <summary>Returns the server time.</summary>
    /// <param name="clientTime">The client time (ms), ignored.</param>
    /// <returns>The server time in Unix milliseconds.</returns>
    Task<long> Ping(long clientTime);
}

/// <summary>Messages the server sends to a client (spec API §8.3).</summary>
public interface ILiveHubClient
{
    /// <summary>Sends a snapshot chunk.</summary>
    /// <param name="message">The message.</param>
    /// <returns>A task.</returns>
    Task Snapshot(SnapshotMessage message);

    /// <summary>Sends a delta.</summary>
    /// <param name="message">The message.</param>
    /// <returns>A task.</returns>
    Task Delta(DeltaMessage message);

    /// <summary>Tells the client to drop the state of a subscription.</summary>
    /// <param name="message">The message.</param>
    /// <returns>A task.</returns>
    Task Resync(ResyncMessage message);

    /// <summary>Sends a system notice.</summary>
    /// <param name="message">The message.</param>
    /// <returns>A task.</returns>
    Task Notice(NoticeMessage message);

    /// <summary>Announces that the server closes the connection.</summary>
    /// <param name="message">The message.</param>
    /// <returns>A task.</returns>
    Task Closing(ClosingMessage message);
}
