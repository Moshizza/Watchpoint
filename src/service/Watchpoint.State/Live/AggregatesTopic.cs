using System.Text.Json;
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
/// an overall state. Sequence: the STA change sequence.
/// </summary>
/// <param name="aggregates">The aggregate counters.</param>
/// <param name="states">The state reader (current sequence).</param>
/// <param name="feed">The change feed.</param>
public sealed class AggregatesTopic(IAggregateReader aggregates, IStateReader states, IStateChangeFeed feed) : ILiveTopic
{
    private readonly IAggregateReader _aggregates = aggregates;
    private readonly IStateReader _states = states;
    private readonly IStateChangeFeed _feed = feed;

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
    public bool Coalescable => true;

    /// <inheritdoc />
    public int? MaxPerConnection => null;

    public IReadOnlyList<Type> ItemTypes => [typeof(AggregateItem)];

    /// <inheritdoc />
    public ValueTask<Result<ILiveSubscription>> CreateAsync(ICurrentUser user, JsonElement filter, long? resumeFrom, ILiveSink sink, CancellationToken ct)
    {
        var scopes = ParseScopes(filter, out var error);
        return ValueTask.FromResult(error is null
            ? Result.Success<ILiveSubscription>(new Subscription(this, scopes!, sink))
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

    private sealed class Subscription(AggregatesTopic topic, AggregateScope[] initial, ILiveSink sink) : ILiveSubscription
    {
        private readonly Lock _lock = new();

        /// <summary>Held while counts are read and queued, so older counts never replace newer ones at the client.</summary>
        private readonly Lock _send = new();

        /// <summary>The last change the subscription has gone past: every delta still to come has a greater sequence.</summary>
        private long _delivered;
        private readonly CancellationTokenSource _stop = new();
        private readonly Dictionary<AggregateScope, AggregateItem> _sent = [];
        private AggregateScope[] _scopes = initial;
        private IStateChangeListener? _listener;
        private Task? _pump;

        public ValueTask<SubscribeOutcome> StartAsync(CancellationToken ct)
        {
            _listener = topic._feed.Subscribe("live:aggregates", ListenerCapacity);
            var sequence = SendSnapshot();
            _pump = Task.Run(() => PumpAsync(_listener, _stop.Token), CancellationToken.None);
            return ValueTask.FromResult(new SubscribeOutcome(false, sequence));
        }

        public ValueTask<Result> UpdateFilterAsync(JsonElement filter, CancellationToken ct)
        {
            var scopes = ParseScopes(filter, out var error);
            if (error is not null)
            {
                return ValueTask.FromResult<Result>(error);
            }

            AggregateScope[] added;
            lock (_lock)
            {
                added = [.. scopes!.Where(s => !_sent.ContainsKey(s))];
                foreach (var removed in _sent.Keys.Where(s => !scopes!.Contains(s)).ToList())
                {
                    _sent.Remove(removed);
                }

                _scopes = scopes!;
            }

            if (added.Length > 0)
            {
                // Stamped with the last delivered change: the client takes the stamp as the position of the whole
                // subscription, and changes of the other scopes may be numbered but not delivered yet (API §8.4).
                lock (_send)
                {
                    sink.SendSnapshot(_delivered, Count(added));
                }
            }

            return ValueTask.FromResult(Result.Success());
        }

        public ValueTask ResyncAsync(string reason, CancellationToken ct)
        {
            lock (_send)
            {
                sink.Resync(reason);
                lock (_lock)
                {
                    _sent.Clear();
                }

                SendSnapshot();
            }

            return ValueTask.CompletedTask;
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

            _stop.Dispose();
        }

        private long SendSnapshot()
        {
            lock (_send)
            {
                // The change-feed sequence before the counts are read (STA §6.5): a later change arrives as a greater delta.
                var sequence = topic._feed.LastSequence;
                sink.SendSnapshot(sequence, Count(_scopes));
                _delivered = Math.Max(_delivered, sequence);
                return sequence;
            }
        }

        private List<object> Count(AggregateScope[] scopes)
        {
            var counts = topic._aggregates.GetMany(scopes);
            var items = new List<object>(scopes.Length);
            lock (_lock)
            {
                foreach (var scope in scopes)
                {
                    var item = ToItem(scope, counts.TryGetValue(scope, out var c) ? c : null);
                    _sent[scope] = item;
                    items.Add(item);
                }
            }

            return items;
        }

        private static AggregateItem ToItem(AggregateScope scope, AggregateCounts? counts) =>
            new(Camel(scope.Kind.ToString()), scope.Id, counts?.Total ?? 0,
                counts?.ByState.Where(s => s.Value > 0).ToDictionary(s => Camel(s.Key.ToString()), s => s.Value, StringComparer.Ordinal) ?? []);

        private async Task PumpAsync(IStateChangeListener listener, CancellationToken ct)
        {
            try
            {
                while (await listener.Changes.WaitToReadAsync(ct).ConfigureAwait(false))
                {
                    // One recount per batch of changes, and only when an overall state moved.
                    var moved = false;
                    long sequence = 0;
                    while (listener.Changes.TryRead(out var change))
                    {
                        moved |= change.NewOverallState is not null;
                        sequence = Math.Max(sequence, change.Sequence);
                    }

                    if (listener.Overflowed)
                    {
                        await ResyncAsync("sequenceGap", ct).ConfigureAwait(false);
                    }
                    else if (moved)
                    {
                        Publish(sequence);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Stopped.
            }
        }

        private void Publish(long sequence)
        {
            lock (_send)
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

                var counts = topic._aggregates.GetMany(scopes);
                var changed = new Dictionary<AggregateScope, AggregateItem>();
                lock (_lock)
                {
                    foreach (var scope in scopes)
                    {
                        var item = ToItem(scope, counts.TryGetValue(scope, out var c) ? c : null);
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
        }
    }
}
