using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;

namespace Watchpoint.Api.Internal.Live;

/// <summary>Everything a connection needs from the host.</summary>
internal sealed record LiveDependencies(
    IReadOnlyDictionary<string, ILiveTopic> Topics,
    LiveOptions Options,
    TimeProvider Time,
    ISessionRegistry Sessions,
    ILogger Logger,
    LiveMetrics Metrics,
    string FeedEpoch,
    IReadOnlyList<IApiWriteGate>? Gates = null);

/// <summary>
/// The state of one live connection (spec API §8): its subscriptions, its outbound queue and send loop (rate limit,
/// coalescing, overflow), token expiry and session revocation. Independent of SignalR: it sends through
/// <see cref="ILiveHubClient"/> and closes through <c>abort</c>.
/// </summary>
internal sealed class LiveConnection : IAsyncDisposable
{
    /// <summary>
    /// How long a connection that is closed stays open for its <c>Closing</c> message to arrive. The cut comes then in any case: a client that
    /// does not read holds up every send, and a revoked session must not stay connected for that.
    /// </summary>
    public static readonly TimeSpan ClosingGrace = TimeSpan.FromMilliseconds(250);

    private static readonly TimeSpan _firstResyncWait = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _longestResyncWait = TimeSpan.FromSeconds(60);

    private readonly LiveDependencies _deps;
    private readonly ILiveHubClient _client;
    private readonly Action _abort;
    private readonly OutboundQueue _queue;
    private readonly Dictionary<string, Subscription> _subscriptions = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();
    private readonly CancellationTokenSource _stop = new();
    // Taken once: the source is disposed with the connection, while a hub method can still be running.
    private readonly CancellationToken _ended;
    private readonly List<Task> _background = [];
    private DateTimeOffset _tokenExpiresAt;
    private int _closing;
    private int _disposed;
    private Task? _sendLoop;
    private Task? _watchLoop;

    public LiveConnection(string id, ICurrentUser user, DateTimeOffset tokenExpiresAt, ILiveHubClient client, Action abort, LiveDependencies deps)
    {
        Id = id;
        User = user;
        _tokenExpiresAt = tokenExpiresAt;
        _client = client;
        _abort = abort;
        _deps = deps;
        _ended = _stop.Token;
        _queue = new OutboundQueue(deps.Options.OutboundQueueMax, deps.Options.MessagesPerSecond, deps.Time);
    }

    public string Id { get; }

    public ICurrentUser User { get; }

    public int SubscriptionCount
    {
        get
        {
            lock (_lock)
            {
                return _subscriptions.Count;
            }
        }
    }

    public bool IsClosing => Volatile.Read(ref _closing) != 0;

    public void Start()
    {
        _sendLoop = Task.Run(SendLoopAsync);
        _watchLoop = Task.Run(WatchLoopAsync);
    }

    public void RenewToken(DateTimeOffset expiresAt)
    {
        lock (_lock)
        {
            _tokenExpiresAt = expiresAt;
        }
    }

    public async Task<SubscribeResult> SubscribeAsync(SubscriptionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var id = string.IsNullOrWhiteSpace(request.ClientSubscriptionId) ? Guid.NewGuid().ToString("N") : request.ClientSubscriptionId;
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, _ended);
        try
        {
            return await SubscribeAsync(id, request, either.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsFromTheEnd(ex, either.Token))
        {
            return Gone(id);
        }
    }

    private async Task<SubscribeResult> SubscribeAsync(string id, SubscriptionRequest request, CancellationToken ct)
    {
        if (!_deps.Topics.TryGetValue(request.Topic ?? string.Empty, out var topic))
        {
            return Failed(id, ApiErrors.LiveTopicUnknown(request.Topic ?? string.Empty));
        }

        if (Unconfirmed(topic) is { } unconfirmed)
        {
            return Failed(id, unconfirmed);
        }

        if (topic.Permission is { } permission && !await User.HasPermissionAsync(permission, ct).ConfigureAwait(false))
        {
            return Failed(id, CommonErrors.Forbidden(permission));
        }

        if (!TryParseFilter(request.Filter, out var filter, out var filterError))
        {
            return Failed(id, filterError);
        }

        Subscription? replaced;
        Error? limitError = null;
        lock (_lock)
        {
            _subscriptions.Remove(id, out replaced);
            if (_subscriptions.Count >= _deps.Options.MaxSubscriptionsPerConnection)
            {
                limitError = ApiErrors.LiveTooManySubscriptions(_deps.Options.MaxSubscriptionsPerConnection);
            }
            else if (topic.MaxPerConnection is { } max && _subscriptions.Values.Count(s => s.Topic == topic.Name) >= max)
            {
                limitError = ApiErrors.LiveTooManySubscriptions(max);
            }
        }

        // The replaced subscription is already out of the table: release it whether or not the new one is accepted.
        if (replaced is not null)
        {
            await RemoveAsync(replaced).ConfigureAwait(false);
        }

        if (limitError is not null)
        {
            return Failed(id, limitError);
        }

        var sink = new Sink(this, id, topic);
        // Sequences are per-process (API §8.4): a sequence from another node or an earlier process could match an unrelated
        // range here and resume while silently missing changes, so resume only within the epoch the client got it from.
        var resumeFrom = string.Equals(request.FeedEpoch, _deps.FeedEpoch, StringComparison.Ordinal) ? request.ResumeFrom : null;
        var created = await topic.CreateAsync(User, filter, resumeFrom, sink, ct).ConfigureAwait(false);
        if (!created.TryGetValue(out var subscription, out var error))
        {
            return Failed(id, error);
        }

        var entry = new Subscription(id, topic, subscription, sink);
        bool ended;
        lock (_lock)
        {
            // Under the lock that DisposeAsync takes them with: what is added here is released there.
            ended = _ended.IsCancellationRequested;
            if (!ended)
            {
                _subscriptions[id] = entry;
                _deps.Metrics.Subscription(topic.Name, 1);
            }
        }

        if (ended)
        {
            await subscription.DisposeAsync().ConfigureAwait(false);
            return Gone(id);
        }

        try
        {
            var outcome = await subscription.StartAsync(ct).ConfigureAwait(false);
            return new SubscribeResult(id, outcome.Resumed, outcome.Sequence, null, _deps.FeedEpoch);
        }
#pragma warning disable CA1031 // A failing topic must not take the connection down: the subscription is dropped and the error reported.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            if (!IsFromTheEnd(ex, ct))
            {
                ApiLog.LiveFailed(_deps.Logger, Id, "subscribe", ex);
            }

            await UnsubscribeAsync(id).ConfigureAwait(false);
            return Failed(id, Error.Unavailable("common.unavailable", ("dependency", topic.Name)));
        }
    }

    public async Task<SubscribeResult> UpdateAsync(string subscriptionId, SubscriptionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        Subscription? entry;
        lock (_lock)
        {
            _subscriptions.TryGetValue(subscriptionId, out entry);
        }

        if (entry is null)
        {
            return Failed(subscriptionId, ApiErrors.LiveSubscriptionUnknown(subscriptionId));
        }

        if (Unconfirmed(entry.TopicInfo) is { } unconfirmed)
        {
            return Failed(subscriptionId, unconfirmed);
        }

        if (!TryParseFilter(request.Filter, out var filter, out var filterError))
        {
            return Failed(subscriptionId, filterError);
        }

        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, _ended);
        try
        {
            var result = await entry.Instance.UpdateFilterAsync(filter, either.Token).ConfigureAwait(false);
            return result.IsSuccess ? new SubscribeResult(subscriptionId, false, 0, null, _deps.FeedEpoch) : Failed(subscriptionId, result.Error);
        }
        catch (Exception ex) when (IsFromTheEnd(ex, either.Token))
        {
            return Gone(subscriptionId);
        }
#pragma warning disable CA1031 // The caller gets it; the subscription stays, perhaps with nothing at the client.
        catch (Exception)
#pragma warning restore CA1031
        {
            Resync(entry, "filterInvalidated", "filter");
            throw;
        }
    }

    public async Task UnsubscribeAsync(string subscriptionId)
    {
        Subscription? entry;
        lock (_lock)
        {
            _subscriptions.Remove(subscriptionId, out entry);
        }

        if (entry is not null)
        {
            await RemoveAsync(entry).ConfigureAwait(false);
        }
    }

    public void RightsChanged()
    {
        foreach (var entry in Snapshot())
        {
            Resync(entry, "rightsChanged", "rights");
        }
    }

    /// <summary>
    /// Ends the subscription when the user no longer holds the permission of a topic that does not filter by rights
    /// (API §8.6): the client is told to drop its state, and nothing follows.
    /// </summary>
    private async Task<bool> EndIfForbiddenAsync(Subscription entry)
    {
        if (entry.TopicInfo.FiltersByRights || entry.TopicInfo.Permission is not { } permission
            || await User.HasPermissionAsync(permission, _stop.Token).ConfigureAwait(false))
        {
            return false;
        }

        lock (_lock)
        {
            // Under the lock: a subscription that reuses the id queues its snapshot after this message.
            if (!_subscriptions.TryGetValue(entry.Id, out var current) || !ReferenceEquals(current, entry))
            {
                return true;
            }

            _subscriptions.Remove(entry.Id);
            entry.Sink.End(CommonErrorCodes.Forbidden.Value);
        }

        Background(() => DisposeSubscriptionAsync(entry), "unsubscribe");
        return true;
    }

    /// <summary>
    /// The rights watch announces a schedule that ends (RGT §6); asked every second all the same, so that a list that no
    /// filter narrows does not outlive its right if that is missed. Only for the subscriptions of such topics.
    /// </summary>
    private async Task CheckPermissionsAsync()
    {
        foreach (var entry in Snapshot())
        {
            try
            {
                await EndIfForbiddenAsync(entry).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // A check that fails is made again with the next tick.
            // A cancellation of anything else (a read that timed out) must not stop the watch.
            catch (Exception ex) when (ex is not OperationCanceledException || !_stop.IsCancellationRequested)
#pragma warning restore CA1031
            {
                ApiLog.LiveFailed(_deps.Logger, Id, "rights", ex);
            }
        }
    }

    public void Notice(NoticeMessage notice) => _queue.EnqueueNotice(notice);

    /// <summary>
    /// Sends <c>Closing(reason)</c> ahead of everything else and cuts the connection after <see cref="ClosingGrace"/>, whether the message
    /// left or not; a client that disconnects on the message ends it sooner.
    /// </summary>
    /// <param name="reason">The closing reason.</param>
    public void Close(string reason)
    {
        if (Interlocked.Exchange(ref _closing, 1) == 0)
        {
            ApiLog.LiveClosed(_deps.Logger, Id, reason);
            _queue.EnqueueClosing(reason);
            Background(
                async () =>
                {
                    await Task.Delay(ClosingGrace, _deps.Time, _stop.Token).ConfigureAwait(false);
                    _abort();
                }, "close");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Volatile.Write(ref _closing, 1);
        await _stop.CancelAsync().ConfigureAwait(false);
        foreach (var task in new[] { _sendLoop, _watchLoop }.Concat(Tasks()))
        {
            if (task is not null)
            {
                await task.ConfigureAwait(false);
            }
        }

        // Taken out of the table: a hub method that is still running must not release them a second time.
        Subscription[] left;
        lock (_lock)
        {
            left = [.. _subscriptions.Values];
            _subscriptions.Clear();
        }

        foreach (var entry in left)
        {
            await RemoveAsync(entry).ConfigureAwait(false);
        }

        _stop.Dispose();
    }

    // What is open goes on until the token ends; nothing new beyond the operation side (API §4, IDN §6.2).
    private Error? Unconfirmed(ILiveTopic topic) =>
        topic.OperationRead ? null : _deps.Gates?.Where(g => g.OperationReadsOnly).Select(g => g.Refusal).FirstOrDefault(e => e is not null);

    /// <summary>
    /// Whether <paramref name="ex"/> only says that the connection ended, or that the node stops, while a hub method ran:
    /// a cancellation of anything else (a read that timed out) is a failure like any other.
    /// </summary>
    private bool IsFromTheEnd(Exception ex, CancellationToken ct) =>
        ex is OperationCanceledException && (ct.IsCancellationRequested || IsClosing);

    // Nobody reads this answer: the connection is gone.
    private static SubscribeResult Gone(string id) => Failed(id, Error.Unavailable("common.unavailable", ("dependency", "connection")));

    private static SubscribeResult Failed(string id, Error error) => new(id, false, 0, ToWire(error));

    private static LiveError ToWire(Error error) => new(
        error.Code.Value,
        Text(error.Args),
        [.. error.FieldErrors.Select(f => new LiveFieldError(f.Path, f.Code.Value, Text(f.Args)))]);

    private static Dictionary<string, string> Text(IReadOnlyDictionary<string, object?> args) =>
        args.ToDictionary(a => a.Key, a => ArgumentText.Of(a.Value) ?? string.Empty, StringComparer.Ordinal);

    private static bool TryParseFilter(string? text, out JsonElement filter, [NotNullWhen(false)] out Error? error)
    {
        error = null;
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(text) ? "{}" : text, new JsonDocumentOptions { MaxDepth = 32 });
            filter = document.RootElement.Clone();
            if (filter.ValueKind == JsonValueKind.Object)
            {
                return true;
            }
        }
        catch (JsonException)
        {
            filter = default;
        }

        filter = default;
        error = ApiErrors.LiveFilterInvalid([FieldError.Create("/", CommonErrorCodes.ValueInvalidFormat, ("expected", "object"))]);
        return false;
    }

    private IEnumerable<Task> Tasks()
    {
        lock (_lock)
        {
            return [.. _background];
        }
    }

    private Subscription[] Snapshot()
    {
        lock (_lock)
        {
            return [.. _subscriptions.Values];
        }
    }

    private Task RemoveAsync(Subscription entry)
    {
        // Silent first: another subscription may take the id, and a late message or overflow of this one would be taken for its own.
        entry.Sink.End();
        _queue.Remove(entry.Id);
        return DisposeSubscriptionAsync(entry);
    }

    private async Task DisposeSubscriptionAsync(Subscription entry)
    {
        _deps.Metrics.Subscription(entry.Topic, -1);
        try
        {
            await entry.Instance.DisposeAsync().ConfigureAwait(false);
        }
#pragma warning disable CA1031 // A subscription that fails to dispose must not stop the others from being released.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            if (!IsFromTheEnd(ex, _ended))
            {
                ApiLog.LiveFailed(_deps.Logger, Id, "unsubscribe", ex);
            }
        }
    }

    private void Background(Func<Task> work, string operation)
    {
        var task = Task.Run(async () =>
        {
            try
            {
                await work().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The connection is closing.
            }
#pragma warning disable CA1031 // Background work of one subscription must not fault the connection.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                ApiLog.LiveFailed(_deps.Logger, Id, operation, ex);
            }
        });
        lock (_lock)
        {
            _background.RemoveAll(t => t.IsCompleted);
            _background.Add(task);
        }
    }

    private void Handle(EnqueueResult result)
    {
        _deps.Metrics.Queue.Record(_queue.Count);
        if (result.Overloaded)
        {
            ApiLog.LiveOverloaded(_deps.Logger, Id);
            Close("overloaded");
            return;
        }

        foreach (var id in result.Overflowed)
        {
            ApiLog.LiveOverflowed(_deps.Logger, Id, _deps.Options.OutboundQueueMax);
            Subscription? entry;
            lock (_lock)
            {
                _subscriptions.TryGetValue(id, out entry);
            }

            if (entry is not null)
            {
                Resync(entry, "overflow", "overflow");
            }
        }
    }

    /// <summary>
    /// Asks the subscription for a resync until it is done: the call returned without a failure, and the resync is queued (after an
    /// overflow the queue takes nothing else of it). Until then the client holds nothing, or not everything, so it is asked again
    /// after 1, 2, 4… 60 s; a second resync does no harm. A newer cause takes over: one of them repeats at a time.
    /// </summary>
    private void Resync(Subscription entry, string reason, string operation)
    {
        var request = entry.NextRequest();
        Background(
            async () =>
            {
                for (var wait = _firstResyncWait; ; wait = wait * 2 < _longestResyncWait ? wait * 2 : _longestResyncWait)
                {
                    var failed = false;
                    try
                    {
                        if (await EndIfForbiddenAsync(entry).ConfigureAwait(false))
                        {
                            return;
                        }

                        await entry.Instance.ResyncAsync(reason, _ended).ConfigureAwait(false);
                    }
#pragma warning disable CA1031 // Asked again below. A cancellation of anything else (a read that timed out) is a failure like any other.
                    catch (Exception ex) when (ex is not OperationCanceledException || !_ended.IsCancellationRequested)
#pragma warning restore CA1031
                    {
                        if (entry.Sink.Ended)
                        {
                            return;
                        }

                        failed = true;
                        ApiLog.LiveFailed(_deps.Logger, Id, operation, ex);
                    }

                    if (Done(failed))
                    {
                        return;
                    }

                    await Task.Delay(wait, _deps.Time, _ended).ConfigureAwait(false);
                    if (Done(failed))
                    {
                        return;
                    }

                    if (!failed)
                    {
                        ApiLog.LiveResyncMissing(_deps.Logger, entry.Id, entry.Topic);
                    }
                }
            }, operation);

        bool Done(bool failed) => entry.Sink.Ended || !entry.IsLatest(request) || (!failed && !_queue.AwaitsResync(entry.Id));
    }

    private async Task SendLoopAsync()
    {
        try
        {
            while (await _queue.DequeueAsync(_stop.Token).ConfigureAwait(false) is { } message)
            {
                await SendAsync(message).ConfigureAwait(false);
                if (message.Kind == OutKind.Closing)
                {
                    // Close cuts the connection: handed over is not yet received.
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Disposed.
        }
#pragma warning disable CA1031 // A failed send (client gone) ends the connection.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            ApiLog.LiveFailed(_deps.Logger, Id, "send", ex);
            _abort();
        }
    }

    private async Task SendAsync(OutMessage message)
    {
        var topic = message.SubscriptionId is { } id ? TopicOf(id) : "system";
        _deps.Metrics.Messages.Add(1, new KeyValuePair<string, object?>("topic", topic), new KeyValuePair<string, object?>("kind", message.Kind.ToString().ToLowerInvariant()));
        switch (message.Kind)
        {
            case OutKind.Snapshot:
                await _client.Snapshot(new SnapshotMessage(message.SubscriptionId!, message.Sequence, message.Chunk, message.ChunkCount, message.Bytes)).ConfigureAwait(false);
                break;
            case OutKind.Delta:
                var items = message.Item is ILiveDeltaBatch batch ? batch.Items : [message.Item!];
                await _client.Delta(new DeltaMessage(message.SubscriptionId!, message.Sequence, LiveSerializer.SerializeItems(items))).ConfigureAwait(false);
                break;
            case OutKind.Resync:
                await _client.Resync(new ResyncMessage(message.SubscriptionId!, message.Reason!)).ConfigureAwait(false);
                break;
            case OutKind.Notice:
                await _client.Notice(message.Notice!).ConfigureAwait(false);
                break;
            case OutKind.Closing:
                await _client.Closing(new ClosingMessage(message.Reason!)).ConfigureAwait(false);
                break;
        }
    }

    private string TopicOf(string subscriptionId)
    {
        lock (_lock)
        {
            return _subscriptions.TryGetValue(subscriptionId, out var s) ? s.Topic : "unknown";
        }
    }

    // Ended on another node. The reason is a courtesy: without it the connection closes all the same.
    private async Task<string?> EndReasonAsync()
    {
        try
        {
            return (await _deps.Sessions.GetAsync(User.SessionId, _stop.Token).ConfigureAwait(false)).TryGetValue(out var session, out _) ? session.RevokedReason : null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !_stop.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task WatchLoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), _deps.Time);
        try
        {
            while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false))
            {
                DateTimeOffset expires;
                lock (_lock)
                {
                    expires = _tokenExpiresAt;
                }

                if (_deps.Sessions.IsRevoked(User.SessionId))
                {
                    Close(LiveClosings.Of(await EndReasonAsync().ConfigureAwait(false)));
                }
                else if (_deps.Time.GetUtcNow() >= expires + _deps.Options.TokenExpiryGrace)
                {
                    Close("tokenExpired");
                }
                else
                {
                    await CheckPermissionsAsync().ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Disposed.
        }
    }

    private sealed record Subscription(string Id, ILiveTopic TopicInfo, ILiveSubscription Instance, Sink Sink)
    {
        private int _requests;

        public string Topic => TopicInfo.Name;

        /// <summary>Numbers a cause for a resync.</summary>
        public int NextRequest() => Interlocked.Increment(ref _requests);

        /// <summary>Whether no newer cause came after <paramref name="request"/>.</summary>
        public bool IsLatest(int request) => Volatile.Read(ref _requests) == request;
    }

    private sealed class Sink(LiveConnection connection, string subscriptionId, ILiveTopic topic) : ILiveSink
    {
        private readonly List<ReadOnlyMemory<byte>> _chunks = [];
        private readonly Lock _lock = new();
        private bool _ended;

        public string SubscriptionId => subscriptionId;

        /// <summary>Gets a value indicating whether the subscription is over: nothing of it is queued any more.</summary>
        public bool Ended
        {
            get
            {
                lock (_lock)
                {
                    return _ended;
                }
            }
        }

        public void Snapshot(long sequence, IReadOnlyList<object> items, bool last)
        {
            foreach (var item in items)
            {
                Declared(item);
            }

            List<ReadOnlyMemory<byte>>? ready = null;
            var result = EnqueueResult.None;
            lock (_lock)
            {
                if (_ended)
                {
                    return;
                }

                _chunks.Add(LiveSerializer.SerializeItems(items));
                if (last)
                {
                    ready = [.. _chunks];
                    _chunks.Clear();
                }

                if (ready is not null)
                {
                    result = connection._queue.EnqueueSnapshot(subscriptionId, topic.Coalescable, sequence, ready);
                }
            }

            connection.Handle(result);
        }

        public void Delta(long sequence, object item, string? coalesceKey)
        {
            if (item is ILiveDeltaBatch batch)
            {
                foreach (var one in batch.Items)
                {
                    Declared(one);
                }
            }
            else
            {
                Declared(item);
            }

            EnqueueResult result;
            lock (_lock)
            {
                if (_ended)
                {
                    return;
                }

                result = connection._queue.EnqueueDelta(subscriptionId, topic.Coalescable, sequence, item, coalesceKey);
            }

            connection.Handle(result);
        }

        // What ILiveTopic.ItemTypes lists is what a test can check for a MessagePack form.
        private void Declared(object item)
        {
            if (!topic.ItemTypes.Contains(item.GetType()))
            {
                throw new InvalidOperationException($"Topic '{topic.Name}' does not declare the item type {item.GetType().Name}.");
            }
        }

        public void Resync(string reason)
        {
            lock (_lock)
            {
                if (!_ended)
                {
                    Send(reason);
                }
            }
        }

        /// <summary>What the subscription still produces is dropped.</summary>
        public void End()
        {
            lock (_lock)
            {
                _ended = true;
            }
        }

        /// <summary>Sends <paramref name="reason"/> as the last message: what the subscription still produces is dropped.</summary>
        public void End(string reason)
        {
            lock (_lock)
            {
                _ended = true;
                Send(reason);
            }
        }

        private void Send(string reason)
        {
            _chunks.Clear();
            connection._deps.Metrics.Resyncs.Add(1, new KeyValuePair<string, object?>("reason", reason));
            connection._queue.EnqueueResync(subscriptionId, reason);
        }
    }
}
