using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Events.Contracts;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Model.Contracts;
using JournalEvent = Watchpoint.Events.Contracts.JournalEvent;

namespace Watchpoint.Events.Internal.Live;

/// <summary>
/// The <c>events</c> live topic (spec EVT §8, API §8): the hub adapter over <see cref="EventsTopic"/>. Filter: the fields
/// of <c>GET /api/v1/events</c> that the live matcher supports (<c>category</c>, <c>kind</c>, <c>minSeverity</c>,
/// <c>location</c>, <c>server</c>, <c>entity</c>, <c>alarms</c>, <c>commands</c>) plus <c>includeHealth</c>; the
/// snapshot is the last 200 matching events, then one delta per event. Visibility and personal-data masking follow the
/// subscriber's rights like the REST journal. Not resumable through the hub: device records (WP_LOG) and global records
/// (WP_SYS) have separate sequences while a hub subscription needs one, so a reconnect gets a fresh snapshot.
/// </summary>
internal sealed partial class EventsLiveTopic(EventsTopic topic, ILogger<EventsLiveTopic> logger) : ILiveTopic
{
    private readonly EventsTopic _topic = topic;
    private readonly ILogger _logger = logger;

    private const int MaxListItems = 500;

    public string Name => "events";

    public PermissionCode? Permission => PermissionCode.FromTrusted(EventPermissions.View);

    public bool OperationRead => true;

    public bool FiltersByRights => true;

    public bool Coalescable => false;

    public int? MaxPerConnection => null;

    public IReadOnlyList<Type> ItemTypes => [typeof(EventLiveItem)];

    public async ValueTask<Result<ILiveSubscription>> CreateAsync(ICurrentUser user, JsonElement filter, long? resumeFrom, ILiveSink sink, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(sink);
        var parsed = Parse(filter);
        if (!parsed.TryGetValue(out var eventFilter, out var error))
        {
            return error;
        }

        var rights = await RightsOf(user, ct).ConfigureAwait(false);
        return new Subscription(this, user, eventFilter, rights, sink);
    }

    internal static Result<EventFilter> Parse(JsonElement filter)
    {
        if (filter.ValueKind is not (JsonValueKind.Object or JsonValueKind.Undefined or JsonValueKind.Null))
        {
            return ApiErrors.LiveFilterInvalid([FieldError.Create("/", CommonErrorCodes.ValueInvalidFormat)]);
        }

        List<FieldError> errors = [];
        List<T>? Many<T>(string name, Func<string, T?> parse)
            where T : struct
        {
            if (filter.ValueKind != JsonValueKind.Object || !filter.TryGetProperty(name, out var array) || array.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > MaxListItems)
            {
                errors.Add(FieldError.Create("/" + name, array.ValueKind == JsonValueKind.Array ? CommonErrorCodes.ValueOutOfRange : CommonErrorCodes.ValueInvalidFormat));
                return null;
            }

            List<T> list = [];
            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && parse(item.GetString()!) is { } value)
                {
                    list.Add(value);
                }
                else
                {
                    errors.Add(FieldError.Create("/" + name, CommonErrorCodes.ValueInvalidFormat));
                    return null;
                }
            }

            return list.Count == 0 ? null : list;
        }

        bool Flag(string name, bool fallback) =>
            filter.ValueKind == JsonValueKind.Object && filter.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? v.GetBoolean()
                : fallback;

        var categories = Many("category", t => Enum.TryParse<EventCategory>(t, ignoreCase: true, out var c) && Enum.IsDefined(c) ? c : (EventCategory?)null);
        var kinds = filter.ValueKind == JsonValueKind.Object && filter.TryGetProperty("kind", out var kindArray) && kindArray.ValueKind == JsonValueKind.Array
            ? [.. kindArray.EnumerateArray().Where(k => k.ValueKind == JsonValueKind.String).Select(k => k.GetString()!).Take(MaxListItems)]
            : (List<string>?)null;
        Severity? min = null;
        if (filter.ValueKind == JsonValueKind.Object && filter.TryGetProperty("minSeverity", out var ms) && ms.ValueKind != JsonValueKind.Null)
        {
            if (ms.ValueKind == JsonValueKind.String && Enum.TryParse<Severity>(ms.GetString(), ignoreCase: true, out var sev) && Enum.IsDefined(sev))
            {
                min = sev;
            }
            else
            {
                errors.Add(FieldError.Create("/minSeverity", CommonErrorCodes.ValueInvalidFormat));
            }
        }

        var locations = Many("location", t => Guid.TryParse(t, out var g) ? LocationId.From(g) : (LocationId?)null);
        var servers = Many("server", t => Guid.TryParse(t, out var g) ? ServerId.From(g) : (ServerId?)null);
        var entities = Many("entity", t => Guid.TryParse(t, out var g) ? g : (Guid?)null);
        if (errors.Count > 0)
        {
            return ApiErrors.LiveFilterInvalid(errors);
        }

        return new EventFilter(
            categories, kinds is { Count: > 0 } ? kinds : null, min, locations, servers, entities,
            IncludeHealth: Flag("includeHealth", true), IncludeAlarmActivity: Flag("alarms", false), IncludeCommandActivity: Flag("commands", false));
    }

    private static async ValueTask<Rights> RightsOf(ICurrentUser user, CancellationToken ct)
    {
        var scope = await user.GetVisibleScopeAsync(PermissionCode.FromTrusted(EventPermissions.View), ct).ConfigureAwait(false);
        var system = await user.HasPermissionAsync(PermissionCode.FromTrusted(EventPermissions.SystemEventsView), ct).ConfigureAwait(false);
        var personal = await user.GetVisibleScopeAsync(PermissionCode.FromTrusted(EventPermissions.PersonalDataView), ct).ConfigureAwait(false);
        return new Rights(scope, system, personal);
    }

    /// <summary>What the subscriber may see at one moment.</summary>
    private sealed record Rights(IVisibleScope Scope, bool SystemEvents, IVisibleScope PersonalData)
    {
        public bool Visible(JournalEvent e) =>
            e.Source is not { } source
                ? SystemEvents
                : Scope.IsEverything || Scope.Devices?.Contains(DeviceId.From(source.EntityId)) == true;
    }

    internal static EventLiveItem ItemOf(JournalEvent e, IVisibleScope personalData)
    {
        var dto = EventsEndpoints.ToDto(PersonalDataMasker.Apply(e, personalData));
        return new EventLiveItem(dto.Id, dto.ReceivedTime, JsonSerializer.Serialize(dto, ApiJson.Options));
    }

    private sealed class Subscription(EventsLiveTopic owner, ICurrentUser user, EventFilter filter, Rights initial, ILiveSink sink) : ILiveSubscription
    {
        /// <summary>Read again for every snapshot and event: a right taken away also stops the events already queued.</summary>
        private volatile Rights _rights = initial;
        private readonly CancellationTokenSource _stop = new();
        private readonly Lock _gate = new();

        /// <summary>One opening at a time: a slower one must not send its older snapshot after the events of a newer one.</summary>
        private readonly SemaphoreSlim _opening = new(1, 1);
        private EventFilter _filter = filter;
        private EventsSubscription? _inner;
        private Task _pump = Task.CompletedTask;
        private long _sequence;

        public async ValueTask<SubscribeOutcome> StartAsync(CancellationToken ct) => new(false, await OpenAsync(null, ct).ConfigureAwait(false));

        public async ValueTask<Result> UpdateFilterAsync(JsonElement filter, CancellationToken ct)
        {
            var parsed = Parse(filter);
            if (!parsed.TryGetValue(out var next, out var error))
            {
                return error;
            }

            _filter = next;
            await OpenAsync("filterInvalidated", ct).ConfigureAwait(false);
            return Result.Success();
        }

        public async ValueTask ResyncAsync(string reason, CancellationToken ct)
        {
            await OpenAsync(reason, ct).ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            Close();
            try
            {
                await _pump.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

            _stop.Dispose();
        }

        /// <summary>Subscribes before the snapshot so nothing falls between; the overlap is de-duplicated by id client side.</summary>
        private async Task<long> OpenAsync(string? resync, CancellationToken ct)
        {
            await _opening.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (resync is not null)
                {
                    sink.Resync(resync);
                }

                return await ReopenAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                _opening.Release();
            }
        }

        private async Task<long> ReopenAsync(CancellationToken ct)
        {
            Close();
            await _pump.ConfigureAwait(false);
            var rights = _rights = await RightsOf(user, ct).ConfigureAwait(false);
            var inner = owner._topic.Subscribe(_filter, e => _rights.Visible(e));
            lock (_gate)
            {
                _inner = inner;
            }

            var query = new Contracts.EventQuery(default, default, Scope: rights.Scope)
            {
                CanViewSystemEvents = rights.SystemEvents,
                PersonalDataOf = rights.PersonalData,
            };
            var snapshot = await owner._topic.SnapshotAsync(inner, query, ct).ConfigureAwait(false);
            IReadOnlyList<object> items = snapshot.TryGetValue(out var events, out var error)
                ? [.. events.Where(rights.Visible).Select(e => (object)ItemOf(e, rights.PersonalData))]
                : [];
            if (error is not null)
            {
                LogSnapshotFailed(owner._logger, error.Code.Value);
            }

            // Published after the subscription and in the snapshot already.
            var sent = items.Cast<EventLiveItem>().Select(i => i.Id).ToHashSet();
            long sequence;
            lock (_gate)
            {
                sequence = _sequence;
                sink.SendSnapshot(sequence, items);
            }

            _pump = PumpAsync(inner, sent, _stop.Token);
            return sequence;
        }

        private async Task PumpAsync(EventsSubscription inner, HashSet<Guid> sent, CancellationToken ct)
        {
            try
            {
                await foreach (var e in inner.Channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    if (sent.Contains(e.Id))
                    {
                        continue;
                    }

                    Rights rights;
                    try
                    {
                        rights = _rights = await RightsOf(user, ct).ConfigureAwait(false);
                    }
#pragma warning disable CA1031 // Without its rights the event is not sent; the next one asks again.
                    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
#pragma warning restore CA1031
                    {
                        LogRightsFailed(owner._logger, ex);
                        continue;
                    }

                    if (!rights.Visible(e))
                    {
                        continue;
                    }

                    var item = ItemOf(e, rights.PersonalData);
                    lock (_gate)
                    {
                        sink.Delta(++_sequence, item, null);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        private void Close()
        {
            EventsSubscription? inner;
            lock (_gate)
            {
                inner = _inner;
                _inner = null;
            }

            inner?.Dispose();
        }
    }

    [LoggerMessage(EventId = 2533, Level = LogLevel.Warning, Message = "Live events: the subscriber's rights could not be read; event not sent")]
    private static partial void LogRightsFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 2532, Level = LogLevel.Warning, Message = "Live events snapshot failed ({Code}); sending an empty snapshot")]
    private static partial void LogSnapshotFailed(ILogger logger, string code);
}
