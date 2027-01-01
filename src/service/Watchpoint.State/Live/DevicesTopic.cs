using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Model.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.State.Contracts;
using Watchpoint.State.Internal;

namespace Watchpoint.State.Live;

/// <summary>
/// The <c>devices</c> topic (spec API §8.5): filter <c>{ "ids": [...] }</c> (at most 2,000) or
/// <c>{ "query": { … } }</c> with the REG device filters keyed as the REST query parameters (at most 5,000 devices),
/// both restricted to the subscriber's visible scope. Snapshot items are <see cref="DeviceStateItem"/>, deltas
/// <see cref="DeviceStateDeltaItem"/>; the sequence is the STA change sequence, so subscriptions can resume from the
/// change ring.
/// </summary>
/// <param name="registry">The registry (display names, queries).</param>
/// <param name="states">The state reader.</param>
/// <param name="feed">The change feed.</param>
/// <param name="personal">What is personal in a state (spec MOD §4.6).</param>
public sealed class DevicesTopic(IRegistryReader registry, IStateReader states, IStateChangeFeed feed, PersonalData personal) : ILiveTopic
{
    private readonly IRegistryReader _registry = registry;
    private readonly IStateReader _states = states;
    private readonly IStateChangeFeed _feed = feed;
    private readonly PersonalData _personal = personal;

    /// <summary>The permission required to subscribe.</summary>
    public const string ViewPermission = RegistryEndpoints.ViewPermission;

    /// <summary>The devices an <c>ids</c> filter may name.</summary>
    public const int MaxIds = 2_000;

    /// <summary>The devices a <c>query</c> filter may select.</summary>
    public const int MaxQueryResult = 5_000;

    /// <summary>The <c>devices</c> subscriptions one connection may hold.</summary>
    public const int MaxSubscriptions = 20;

    private const int ResumeMax = 100_000;
    private const int ListenerCapacity = 10_000;

    /// <inheritdoc />
    public bool FiltersByRights => true;

    /// <inheritdoc />
    public string Name => "devices";

    /// <inheritdoc />
    public PermissionCode? Permission => PermissionCode.FromTrusted(ViewPermission);

    /// <inheritdoc />
    public bool OperationRead => true;

    /// <inheritdoc />
    public bool Coalescable => true;

    /// <inheritdoc />
    public int? MaxPerConnection => MaxSubscriptions;

    public IReadOnlyList<Type> ItemTypes => [typeof(DeviceStateItem), typeof(DeviceStateDeltaItem)];

    /// <inheritdoc />
    public async ValueTask<Result<ILiveSubscription>> CreateAsync(ICurrentUser user, JsonElement filter, long? resumeFrom, ILiveSink sink, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(sink);
        var subscription = new Subscription(this, user, filter, resumeFrom, sink);
        var resolved = await subscription.ResolveAsync(filter, ct).ConfigureAwait(false);
        return resolved.IsSuccess ? Result.Success<ILiveSubscription>(subscription) : resolved.Error;
    }

    internal static string Id(Guid id) => id.ToString("N");

    private static (Guid[]? Ids, JsonElement? Query, Error? Error) ParseFilter(JsonElement filter)
    {
        var hasIds = filter.TryGetProperty("ids", out var ids);
        var hasQuery = filter.TryGetProperty("query", out var query);
        if (hasIds == hasQuery)
        {
            return (null, null, ApiErrors.LiveFilterInvalid([FieldError.Create("/", hasIds ? CommonErrorCodes.ValueNotAllowed : CommonErrorCodes.ValueRequired)]));
        }

        if (hasIds)
        {
            if (ids.ValueKind != JsonValueKind.Array)
            {
                return (null, null, ApiErrors.LiveFilterInvalid([FieldError.Create("/ids", CommonErrorCodes.ValueInvalidFormat, ("expected", "array"))]));
            }

            if (ids.GetArrayLength() > MaxIds)
            {
                return (null, null, ApiErrors.LiveTooManyDevices(MaxIds));
            }

            var list = new List<Guid>(ids.GetArrayLength());
            var index = 0;
            foreach (var element in ids.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.String || !Guid.TryParse(element.GetString(), out var id))
                {
                    return (null, null, ApiErrors.LiveFilterInvalid([FieldError.Create($"/ids/{index}", CommonErrorCodes.ValueInvalidFormat, ("expected", "uuid"))]));
                }

                list.Add(id);
                index++;
            }

            return ([.. list.Distinct()], null, null);
        }

        return query.ValueKind == JsonValueKind.Object
            ? (null, query, null)
            : (null, null, ApiErrors.LiveFilterInvalid([FieldError.Create("/query", CommonErrorCodes.ValueInvalidFormat, ("expected", "object"))]));
    }

    private static QueryCollection ToQuery(JsonElement query)
    {
        var values = new Dictionary<string, StringValues>(StringComparer.Ordinal);
        foreach (var property in query.EnumerateObject())
        {
            values[property.Name] = property.Value.ValueKind switch
            {
                JsonValueKind.Array => new StringValues([.. property.Value.EnumerateArray().Select(Text)]),
                _ => Text(property.Value),
            };
        }

        return new QueryCollection(values);

        static string Text(JsonElement e) => e.ValueKind switch
        {
            JsonValueKind.String => e.GetString() ?? string.Empty,
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => e.GetRawText(),
        };
    }

    private sealed class Subscription(DevicesTopic topic, ICurrentUser user, JsonElement filter, long? resumeFrom, ILiveSink sink) : ILiveSubscription
    {
        private readonly Lock _lock = new();

        /// <summary>
        /// Held while states are read and queued: a snapshot and a delta produced at the same time are queued in the
        /// order their states were read, so an older state never replaces a newer one at the client.
        /// </summary>
        private readonly Lock _send = new();

        /// <summary>The last change the subscription has gone past: every delta still to come has a greater sequence.</summary>
        private long _delivered;
        private readonly CancellationTokenSource _stop = new();
        private HashSet<Guid> _ids = [];
        private JsonElement _filter = filter.Clone();

        /// <summary>The set as last resolved; <see cref="_ids"/> is empty while it may not be used.</summary>
        private HashSet<Guid> _held = [];

        /// <summary>The devices whose personal data the reader may see; <see langword="null"/>: none. Resolved and dropped together with the set.</summary>
        private IVisibleScope? _unmasked;

        /// <summary>Counts the changes of rights: a set resolved before the last one is not put in force.</summary>
        private int _rightsGeneration;

        /// <summary>The rights changed and the set is not resolved with the new ones yet.</summary>
        private bool _unresolved;
        private bool _retrying;
        private Task _retry = Task.CompletedTask;
        private IStateChangeListener? _listener;
        private Task? _pump;

        public async ValueTask<Result> ResolveAsync(JsonElement newFilter, CancellationToken ct)
        {
            var (ids, query, error) = ParseFilter(newFilter);
            if (error is not null)
            {
                return error;
            }

        again:
            var generation = Volatile.Read(ref _rightsGeneration);
            var scope = await user.GetVisibleScopeAsync(PermissionCode.FromTrusted(ViewPermission), ct).ConfigureAwait(false);
            var unmasked = await user.GetVisibleScopeAsync(PermissionCode.FromTrusted(PersonalData.Permission), ct).ConfigureAwait(false);
            HashSet<Guid> resolved;
            if (ids is not null)
            {
                resolved = [.. ids.Where(i => scope.IsEverything || scope.Devices?.Contains(DeviceId.From(i)) == true)];
            }
            else
            {
                var bound = RegistryEndpoints.BindDeviceQuery(ToQuery(query!.Value), scope);
                if (!bound.TryGetValue(out var deviceQuery, out var bindError))
                {
                    return ApiErrors.LiveFilterInvalid([.. bindError.FieldErrors]);
                }

                resolved = [];
                string? cursor = null;
                do
                {
                    var page = topic._registry.QueryDevices(deviceQuery, new PageRequest(PageRequest.MaxLimit, cursor));
                    foreach (var device in page.Items)
                    {
                        resolved.Add(device.Id.Value);
                    }

                    if (resolved.Count > MaxQueryResult)
                    {
                        return ApiErrors.LiveTooManyDevices(MaxQueryResult);
                    }

                    cursor = page.NextCursor;
                }
                while (cursor is not null);
            }

            lock (_lock)
            {
                if (generation != _rightsGeneration)
                {
                    goto again; // The rights changed while they were read.
                }

                _ids = resolved;
                _held = resolved;
                _unmasked = unmasked;
                _filter = newFilter.Clone();
                _unresolved = false;
            }

            return Result.Success();
        }

        public ValueTask<SubscribeOutcome> StartAsync(CancellationToken ct)
        {
            // Registered before the snapshot is read, so no change between the two is lost; a change already in the snapshot arrives once more, harmlessly.
            _listener = topic._feed.Subscribe("live:devices", ListenerCapacity);
            SubscribeOutcome outcome;
            if (resumeFrom is { } from && topic._feed.GetChangesSince(from, ResumeMax) is { } missed)
            {
                var last = from;
                lock (_send)
                {
                    _delivered = from;
                }

                foreach (var change in missed)
                {
                    last = Math.Max(last, change.Sequence);
                    Deliver(change);
                }

                outcome = new SubscribeOutcome(true, last);
            }
            else
            {
                outcome = new SubscribeOutcome(false, SendSnapshot());
            }

            _pump = Task.Run(() => PumpAsync(_listener, _stop.Token), CancellationToken.None);
            return ValueTask.FromResult(outcome);
        }

        public async ValueTask<Result> UpdateFilterAsync(JsonElement newFilter, CancellationToken ct)
        {
            HashSet<Guid> before;
            lock (_lock)
            {
                before = _ids;
            }

            var result = await ResolveAsync(newFilter, ct).ConfigureAwait(false);
            if (!result.IsSuccess)
            {
                return result;
            }

            HashSet<Guid> after;
            lock (_lock)
            {
                after = _ids;
            }

            // Removed devices stop with the new set; added devices are sent as a snapshot of just those.
            var added = after.Where(id => !before.Contains(id)).ToList();
            if (added.Count > 0)
            {
                SendAdded(added);
            }

            return Result.Success();
        }

        public async ValueTask ResyncAsync(string reason, CancellationToken ct)
        {
            if (reason != "rightsChanged")
            {
                await SettleAsync(reason, ct).ConfigureAwait(false);
                return;
            }

            // Before anything is read: the client drops what it holds, and nothing of the old set is delivered any more.
            lock (_send)
            {
                lock (_lock)
                {
                    _rightsGeneration++;
                    _ids = [];
                    _unmasked = null;
                    _unresolved = true;
                }

                sink.Resync(reason);
            }

            try
            {
                await SettleAsync(null, ct).ConfigureAwait(false);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                RetryLater();
                throw;
            }
        }

        /// <summary>Resolves the filter and sends a snapshot, after a resync for <paramref name="reason"/> when there is one.</summary>
        private async Task SettleAsync(string? reason, CancellationToken ct)
        {
            JsonElement current;
            lock (_lock)
            {
                current = _filter;
            }

            var result = await ResolveAsync(current, ct).ConfigureAwait(false);
            if (!result.IsSuccess)
            {
                // The filter no longer resolves (e.g. too many devices): the old set stays, after a change of rights only
                // what of it is still visible.
                reason = "filterInvalidated";
                await KeepVisibleAsync(ct).ConfigureAwait(false);
            }

            lock (_send)
            {
                if (reason is not null)
                {
                    sink.Resync(reason);
                }

                SendSnapshot();
            }
        }

        private async Task KeepVisibleAsync(CancellationToken ct)
        {
            while (true)
            {
                var generation = Volatile.Read(ref _rightsGeneration);
                lock (_lock)
                {
                    if (!_unresolved)
                    {
                        return;
                    }
                }

                var scope = await user.GetVisibleScopeAsync(PermissionCode.FromTrusted(ViewPermission), ct).ConfigureAwait(false);
                var unmasked = await user.GetVisibleScopeAsync(PermissionCode.FromTrusted(PersonalData.Permission), ct).ConfigureAwait(false);
                lock (_lock)
                {
                    if (generation == _rightsGeneration)
                    {
                        _unmasked = unmasked;
                        _ids = [.. _held.Where(i => scope.IsEverything || scope.Devices?.Contains(DeviceId.From(i)) == true)];
                        _held = _ids;
                        _unresolved = false;
                        return;
                    }
                }
            }
        }

        private void RetryLater()
        {
            lock (_lock)
            {
                if (!_retrying && !_stop.IsCancellationRequested)
                {
                    _retrying = true;
                    _retry = Task.Run(() => RetryAsync(_stop.Token), CancellationToken.None);
                }
            }
        }

        private async Task RetryAsync(CancellationToken ct)
        {
            try
            {
                for (var wait = 1; ; wait = Math.Min(wait * 2, 60))
                {
                    await Task.Delay(TimeSpan.FromSeconds(wait), ct).ConfigureAwait(false);
                    lock (_lock)
                    {
                        if (!_unresolved)
                        {
                            _retrying = false;
                            return;
                        }
                    }

                    try
                    {
                        await SettleAsync(null, ct).ConfigureAwait(false);
                    }
#pragma warning disable CA1031 // Still unreadable: nothing is delivered meanwhile, and it is asked again.
                    catch (Exception) when (!ct.IsCancellationRequested)
#pragma warning restore CA1031
                    {
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Stopped.
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            _listener?.Dispose();
            Task retry;
            lock (_lock)
            {
                retry = _retry;
            }

            await retry.ConfigureAwait(false);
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

        private List<object> Snapshot()
        {
            Guid[] ids;
            lock (_lock)
            {
                ids = [.. _ids];
            }

            return [.. topic._states.GetMany(ids).Select(Item)];
        }

        /// <summary>
        /// Sends the states of every device, stamped with the change-feed sequence taken before they are read (STA §6.5):
        /// a change after the stamp arrives as a delta with a greater sequence.
        /// </summary>
        private long SendSnapshot()
        {
            lock (_send)
            {
                var sequence = topic._feed.LastSequence;
                sink.SendSnapshot(sequence, Snapshot());
                _delivered = Math.Max(_delivered, sequence);
                return sequence;
            }
        }

        /// <summary>
        /// Sends the states of the devices a new filter added. The client takes the stamp as the position of the whole
        /// subscription (API §8.4), and changes of the other devices may be numbered but not delivered yet: the stamp is the
        /// last delivered change, not the last one of the feed. A change the states already hold arrives once more, harmlessly.
        /// </summary>
        private void SendAdded(IReadOnlyCollection<Guid> added)
        {
            lock (_send)
            {
                sink.SendSnapshot(_delivered, [.. topic._states.GetMany(added).Select(Item)]);
            }
        }

        private PersonalData? Hidden(Guid device)
        {
            lock (_lock)
            {
                return _unmasked is { } scope && (scope.IsEverything || scope.Devices?.Contains(DeviceId.From(device)) == true) ? null : topic._personal;
            }
        }

        private DeviceStateItem Item(DeviceState state)
        {
            var dto = DeviceStateJson.ToDto(state, Hidden(state.EntityId));
            var name = topic._registry.GetDevice(DeviceId.From(state.EntityId)) is { IsSuccess: true } device
                ? device.Value.DisplayName?.Default ?? device.Value.VendorName
                : null;
            return new DeviceStateItem(
                dto.Id, name, Camel(dto.Kind.ToString()), dto.Type.Id, dto.Type.Version, Camel(dto.Overall.ToString()), Camel(dto.Underlying.ToString()), dto.Cause,
                dto.ServerUnavailable, Health(dto.Health), dto.Properties.ToDictionary(p => p.Key, p => Property(p.Value), StringComparer.Ordinal), dto.Sequence, Ms(dto.UpdatedAt));
        }

        private async Task PumpAsync(IStateChangeListener listener, CancellationToken ct)
        {
            try
            {
                while (await listener.Changes.WaitToReadAsync(ct).ConfigureAwait(false))
                {
                    while (listener.Changes.TryRead(out var change))
                    {
                        Deliver(change);
                    }

                    if (listener.Overflowed)
                    {
                        await ResyncAsync("sequenceGap", ct).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Stopped.
            }
        }

        private void Deliver(StateChange change)
        {
            lock (_send)
            {
                if (change.Sequence <= _delivered)
                {
                    // Already in the snapshot or among the resumed changes. Sent again it would look out of order to the client,
                    // which then asks for a fresh snapshot (API §8.4).
                    return;
                }

                _delivered = change.Sequence;
                SendDelta(change);
            }
        }

        private void SendDelta(StateChange change)
        {
            lock (_lock)
            {
                if (!_ids.Contains(change.EntityId))
                {
                    return;
                }
            }

            var read = topic._states.Get(change.EntityId);
            if (!read.TryGetValue(out var state, out _))
            {
                return;
            }

            var dto = DeviceStateJson.ToDto(state, Hidden(change.EntityId));
            var changed = new Dictionary<string, LivePropertyItem>(change.ChangedProperties.Count, StringComparer.Ordinal);
            foreach (var path in change.ChangedProperties)
            {
                if (dto.Properties.TryGetValue(path.Value, out var property))
                {
                    changed[path.Value] = Property(property);
                }
            }

            // Also without a new overall state: a device that is already unknown, disabled or in maintenance keeps it when
            // its server is lost, and its values must not look current (STA §4).
            var overall = change.NewOverallState is { } o ? Camel(o.ToString()) : null;
            bool? unavailable = change.HealthChanged || overall is not null ? dto.ServerUnavailable : null;
            sink.Delta(
                change.Sequence,
                new DeviceStateDeltaItem(change.EntityId, change.Sequence, changed, change.HealthChanged ? Health(dto.Health) : null, overall, unavailable, Ms(dto.UpdatedAt)),
                Id(change.EntityId));
        }

        private static LiveHealthItem Health(HealthStateDto h) =>
            new(Camel(h.Connectivity.ToString()), h.Faults, h.Reason, Ms(h.LastContact), Ms(h.Since));

        private static LivePropertyItem Property(PropertyStateDto p) =>
            new(p.Value is { } v && !v.IsNull ? JsonSerializer.Serialize(v, DeviceStateJson.Options) : null, Camel(p.Quality.ToString()), Ms(p.SourceTime), Ms(p.ReceivedTime), Ms(p.LastSeen), p.Sequence);

        // Timestamps on the wire have millisecond precision (README §5.3 "Time"), as in the REST state of the same device.
        private static DateTimeOffset Ms(DateTimeOffset t) => new(t.Ticks - (t.Ticks % TimeSpan.TicksPerMillisecond), t.Offset);

        private static DateTimeOffset? Ms(DateTimeOffset? t) => t is { } value ? Ms(value) : null;

        private static string Camel(string name) => JsonNamingPolicy.CamelCase.ConvertName(name);
    }
}
