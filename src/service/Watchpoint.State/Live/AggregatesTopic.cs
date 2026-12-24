using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Registry.Contracts;
using Watchpoint.State.Contracts;

namespace Watchpoint.State.Live;

/// <summary>
/// The <c>aggregates</c> topic (spec API §8.5): filter <c>{ "scopes": [{ "kind", "id" }] }</c> (at most 500); snapshot of the
/// counts of every scope, then a delta for each scope whose counts changed after a batch of state changes that moved
/// an overall state or a membership. Sequence: the STA change sequence. The counts are those of the devices the user may see
/// (<see cref="VisibleAggregates"/>); while a scope is only partly visible, deltas come at most once a second.
/// </summary>
/// <param name="aggregates">The counts the user may see.</param>
/// <param name="states">The state reader (current sequence).</param>
/// <param name="feed">The change feed.</param>
/// <param name="logger">The logger.</param>
public sealed class AggregatesTopic(VisibleAggregates aggregates, IStateReader states, IStateChangeFeed feed, ILogger<AggregatesTopic>? logger = null) : ILiveTopic
{
    private readonly VisibleAggregates _aggregates = aggregates;
    private readonly IStateReader _states = states;
    private readonly IStateChangeFeed _feed = feed;
    private readonly ILogger _logger = logger ?? (ILogger)NullLogger.Instance;

    // How long a subscription whose counts could not be read waits for a change before it tries again.
    private static readonly TimeSpan _retryDelay = TimeSpan.FromSeconds(1);

    /// <summary>The scopes one subscription may watch.</summary>
    public const int MaxScopes = 500;

    private const int ListenerCapacity = 10_000;

    /// <inheritdoc />
    public bool FiltersByRights => true;

    /// <inheritdoc />
    public string Name => "aggregates";

    /// <inheritdoc />
    public PermissionCode? Permission => PermissionCode.FromTrusted(RegistryEndpoints.ViewPermission);

    /// <inheritdoc />
    public bool OperationRead => true;

    /// <inheritdoc />
    public bool Coalescable => true;

    /// <inheritdoc />
    public int? MaxPerConnection => null;

    public IReadOnlyList<Type> ItemTypes => [typeof(AggregateItem)];

    /// <inheritdoc />
    public ValueTask<Result<ILiveSubscription>> CreateAsync(ICurrentUser user, JsonElement filter, long? resumeFrom, ILiveSink sink, CancellationToken ct)
    {
        var scopes = ParseScopes(filter, out var error);
        return ValueTask.FromResult(error is null
            ? Result.Success<ILiveSubscription>(new Subscription(this, user, scopes!, sink))
            : (Result<ILiveSubscription>)error);
    }

    private static string Camel(string name) => JsonNamingPolicy.CamelCase.ConvertName(name);

    private static AggregateScope[]? ParseScopes(JsonElement filter, out Error? error)
    {
        error = null;
        if (!filter.TryGetProperty("scopes", out var array) || array.ValueKind != JsonValueKind.Array)
        {
            error = ApiErrors.LiveFilterInvalid([FieldError.Create("/scopes", CommonErrorCodes.ValueRequired)]);
            return null;
        }

        if (array.GetArrayLength() > MaxScopes)
        {
            error = ApiErrors.LiveFilterInvalid([FieldError.Create("/scopes", CommonErrorCodes.ValueOutOfRange, ("min", 0L), ("max", (long)MaxScopes))]);
            return null;
        }

        var scopes = new List<AggregateScope>(array.GetArrayLength());
        var errors = new List<FieldError>();
        var index = 0;
        foreach (var element in array.EnumerateArray())
        {
            var kind = element.ValueKind == JsonValueKind.Object && element.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
            var hasId = element.ValueKind == JsonValueKind.Object && element.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.String && Guid.TryParse(i.GetString(), out _);
            if (kind is null || !Enum.TryParse<AggregateScopeKind>(kind, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed) || int.TryParse(kind, out _))
            {
                errors.Add(FieldError.Create($"/scopes/{index}/kind", CommonErrorCodes.ValueNotAllowed));
            }
            else if (!hasId)
            {
                errors.Add(FieldError.Create($"/scopes/{index}/id", CommonErrorCodes.ValueInvalidFormat, ("expected", "uuid")));
            }
            else
            {
                scopes.Add(new AggregateScope(parsed, Guid.Parse(element.GetProperty("id").GetString()!)));
            }

            index++;
        }

        if (errors.Count > 0)
        {
            error = ApiErrors.LiveFilterInvalid(errors);
            return null;
        }

        return [.. scopes.Distinct()];
    }

    private sealed class Subscription(AggregatesTopic topic, ICurrentUser user, AggregateScope[] initial, ILiveSink sink) : ILiveSubscription
    {
        private readonly Lock _lock = new();

        /// <summary>Held while counts are read and queued, so older counts never replace newer ones at the client.</summary>
        private readonly SemaphoreSlim _send = new(1, 1);

        // Guarded by _send, with the two flags below.
        private VisibleAggregates.View? _view;
        private long _stamp;
        private bool _disposed;
        private volatile bool _partial;

        // The last count failed: a snapshot of every scope is owed.
        private volatile bool _stale;

        /// <summary>The last change the subscription has gone past: every delta still to come has a greater sequence.</summary>
        private long _delivered;
        private readonly CancellationTokenSource _stop = new();
        private readonly Dictionary<AggregateScope, AggregateItem> _sent = [];
        private AggregateScope[] _scopes = initial;
        private IStateChangeListener? _listener;
        private Task? _pump;

        public async ValueTask<SubscribeOutcome> StartAsync(CancellationToken ct)
        {
            _listener = topic._feed.Subscribe("live:aggregates", ListenerCapacity);
            long sequence;
            await _send.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                sequence = await SendSnapshotAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                _send.Release();
            }

            _pump = Task.Run(() => PumpAsync(_listener, _stop.Token), CancellationToken.None);
            return new SubscribeOutcome(false, sequence);
        }

        public async ValueTask<Result> UpdateFilterAsync(JsonElement filter, CancellationToken ct)
        {
            var scopes = ParseScopes(filter, out var error);
            if (error is not null)
            {
                return error;
            }

            AggregateScope[] added;
            await _send.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                lock (_lock)
                {
                    added = [.. scopes!.Where(s => !_sent.ContainsKey(s))];
                    foreach (var removed in _sent.Keys.Where(s => !scopes!.Contains(s)).ToList())
                    {
                        _sent.Remove(removed);
                    }

                    _scopes = scopes!;
                }

                if (added.Length > 0 && !_disposed)
                {
                    // Stamped with the last delivered change: the client takes the stamp as the position of the whole
                    // subscription, and changes of the other scopes may be numbered but not delivered yet (API §8.4).
                    var (items, _) = await CountAsync(added, ct).ConfigureAwait(false);
                    sink.SendSnapshot(_delivered, [.. items.Select(i => (object)Remember(i.Scope, i.Item))]);
                }
            }
            finally
            {
                _send.Release();
            }

            return Result.Success();
        }

        public async ValueTask ResyncAsync(string reason, CancellationToken ct)
        {
            await _send.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_disposed)
                {
                    return;
                }

                sink.Resync(reason);
                lock (_lock)
                {
                    _sent.Clear();
                }

                // Read with the rights of now: after a loss of rights nothing counted before is sent again.
                try
                {
                    await SendSnapshotAsync(ct).ConfigureAwait(false);
                }
#pragma warning disable CA1031 // The pump counts again.
                catch (Exception ex) when (!ct.IsCancellationRequested)
#pragma warning restore CA1031
                {
                    Failed(ex);
                }
            }
            finally
            {
                _send.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            _listener?.Dispose();
            if (_pump is not null)
            {
                try
                {
                    await _pump.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Stopped.
                }
            }

            await _send.WaitAsync().ConfigureAwait(false);
            _disposed = true;
            _view?.Dispose();
            _view = null;
            _send.Release();
            _stop.Dispose();
        }

        // The callers of the three methods below hold _send.
        private async Task<long> SendSnapshotAsync(CancellationToken ct)
        {
            // The change-feed sequence before the counts are read (STA §6.5): a later change arrives as a greater delta.
            var sequence = topic._feed.LastSequence;
            AggregateScope[] scopes;
            lock (_lock)
            {
                scopes = _scopes;
            }

            var (items, stamp) = await CountAsync(scopes, ct).ConfigureAwait(false);
            _stamp = stamp;
            _stale = false;
            sink.SendSnapshot(sequence, [.. items.Select(i => (object)Remember(i.Scope, i.Item))]);
            _delivered = Math.Max(_delivered, sequence);
            return sequence;
        }

        private void Failed(Exception exception)
        {
            if (!_stale)
            {
                StateLog.LiveCountFailed(topic._logger, exception);
            }

            _stale = true;
        }

        private async Task RecoverAsync(CancellationToken ct)
        {
            await _send.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_stale && !_disposed)
                {
                    await SendSnapshotAsync(ct).ConfigureAwait(false);
                }
            }
            finally
            {
                _send.Release();
            }
        }

        // False when the feed has ended. Comes back without a change after a while: a count may have failed elsewhere.
        private static async Task<bool> WaitAsync(IStateChangeListener listener, CancellationToken ct)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(_retryDelay);
            try
            {
                return await listener.Changes.WaitToReadAsync(wait.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return true;
            }
        }

        private AggregateItem Remember(AggregateScope scope, AggregateItem item)
        {
            lock (_lock)
            {
                _sent[scope] = item;
            }

            return item;
        }

        /// <summary>The counts of the scopes within the user's rights as they are now, and the membership stamp read before them.</summary>
        private async Task<(List<(AggregateScope Scope, AggregateItem Item)> Items, long Stamp)> CountAsync(AggregateScope[] scopes, CancellationToken ct)
        {
            var visible = await user.GetVisibleScopeAsync(PermissionCode.FromTrusted(RegistryEndpoints.ViewPermission), ct).ConfigureAwait(false);
            var stamp = topic._aggregates.MembershipStamp;
            IReadOnlyDictionary<AggregateScope, AggregateCounts> counts;
            if (visible.IsEverything)
            {
                _view?.Dispose();
                _view = null;
                _partial = false;
                counts = topic._aggregates.GetMany(visible, scopes);
            }
            else
            {
                if (_view?.IsFor(visible.Devices) != true)
                {
                    var next = topic._aggregates.Open(visible.Devices);
                    _view?.Dispose();
                    _view = next;
                    _partial = false;
                }

                counts = _view.Count(scopes, out var partial);
                _partial = ReferenceEquals(scopes, _scopes) ? partial : _partial || partial;
            }

            return ([.. scopes.Select(s => (s, ToItem(s, counts.TryGetValue(s, out var c) ? c : null)))], stamp);
        }

        private static AggregateItem ToItem(AggregateScope scope, AggregateCounts? counts) =>
            new(Camel(scope.Kind.ToString()), scope.Id, counts?.Total ?? 0,
                counts?.ByState.Where(s => s.Value > 0).ToDictionary(s => Camel(s.Key.ToString()), s => s.Value, StringComparer.Ordinal) ?? []);

        private async Task PumpAsync(IStateChangeListener listener, CancellationToken ct)
        {
            try
            {
                while (await WaitAsync(listener, ct).ConfigureAwait(false))
                {
                    try
                    {
                        await StepAsync(listener, ct).ConfigureAwait(false);
                    }
#pragma warning disable CA1031 // A count that fails (the rights cannot be read) must not end the list: counted again later.
                    catch (Exception ex) when (!ct.IsCancellationRequested)
#pragma warning restore CA1031
                    {
                        Failed(ex);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Stopped.
            }
        }

        private async Task StepAsync(IStateChangeListener listener, CancellationToken ct)
        {
            // One recount per batch of changes, and only when an overall state or a membership moved.
            var moved = false;
            long sequence = 0;
            Drain(listener, ref moved, ref sequence);

            // A partly visible scope is counted device by device: at most once a second, on the same ticks for every
            // subscription, so that those of one visible set share the count.
            if (_partial && !_stale && (moved || _stamp != topic._aggregates.MembershipStamp))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(1000 - (Environment.TickCount64 % 1000)), ct).ConfigureAwait(false);
                Drain(listener, ref moved, ref sequence);
            }

            // Read in every case: reading it also resets it.
            var overflowed = listener.Overflowed;
            if (_stale)
            {
                await RecoverAsync(ct).ConfigureAwait(false);
            }
            else if (overflowed)
            {
                await ResyncAsync("sequenceGap", ct).ConfigureAwait(false);
            }
            else if (moved || (sequence > 0 && _stamp != topic._aggregates.MembershipStamp))
            {
                await PublishAsync(sequence, ct).ConfigureAwait(false);
            }
        }

        private static void Drain(IStateChangeListener listener, ref bool moved, ref long sequence)
        {
            while (listener.Changes.TryRead(out var change))
            {
                moved |= change.NewOverallState is not null;
                sequence = Math.Max(sequence, change.Sequence);
            }
        }

        private async Task PublishAsync(long sequence, CancellationToken ct)
        {
            await _send.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (sequence <= _delivered)
                {
                    // Already in the snapshot, and the client ignores a delta at its sequence: newer counts read here would be
                    // lost. They are sent with the change that produced them, which is still to come.
                    return;
                }

                _delivered = sequence;
                AggregateScope[] scopes;
                lock (_lock)
                {
                    scopes = _scopes;
                }

                var (items, stamp) = await CountAsync(scopes, ct).ConfigureAwait(false);
                _stamp = stamp;
                var changed = new Dictionary<AggregateScope, AggregateItem>();
                lock (_lock)
                {
                    foreach (var (scope, item) in items)
                    {
                        if (!_sent.TryGetValue(scope, out var previous) || previous.Total != item.Total || !previous.ByState.OrderBy(k => k.Key).SequenceEqual(item.ByState.OrderBy(k => k.Key)))
                        {
                            _sent[scope] = item;
                            changed[scope] = item;
                        }
                    }
                }

                if (changed.Count > 0)
                {
                    // One delta for all of them: they share the sequence, and the client applies one delta per sequence.
                    sink.Delta(sequence, new AggregateDelta(changed), "scopes");
                }
            }
            finally
            {
                _send.Release();
            }
        }
    }
}
