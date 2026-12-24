using System.Text.Json;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.Alarms.Internal.Service;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Alarms.Live;

/// <summary>
/// The <c>alarms</c> topic (spec ALM §8): the filter is an <see cref="AlarmFilter"/>; the snapshot is the open alarms matching it within the
/// subscriber's visible scope; a delta follows every transition (never coalesced), and an alarm that stops matching (closed, or out of the
/// filter) is announced with a <see cref="AlarmDto.Removed"/> item. A <c>raised</c> alarm whose rule asks for a popup is also sent as an
/// <c>alarm.popup</c> notice to the sessions subscribed to it.
/// </summary>
public sealed class AlarmsTopic : ILiveTopic
{
    /// <summary>The permission required to subscribe.</summary>
    public const string ViewPermission = "alarms.view";

    private readonly AlarmRuntime _runtime;
    private readonly AlarmQuery _query;
    private readonly PriorityBands _bands;
    private readonly IAlarmNoticeSender _notices;
    private readonly Lock _lock = new();
    private readonly List<Subscription> _subscriptions = [];
    private long _sequence;

    private readonly IAlarmViewerDirectory? _viewers;

    internal AlarmsTopic(AlarmRuntime runtime, AlarmQuery query, PriorityBands bands, IAlarmNoticeSender notices,
        Internal.Actions.AlarmPopupChannel? popups = null, IAlarmViewerDirectory? viewers = null)
    {
        _runtime = runtime;
        _query = query;
        _bands = bands;
        _notices = notices;
        _viewers = viewers;
        runtime.Transitioned += OnTransition;
        if (popups is not null)
        {
            popups.Requested += OnPopup;
        }
    }

    /// <summary>
    /// A <c>Popup</c> action (ALM §14): the <c>alarm.popup</c> notice to the sessions that see the alarm, limited to members of the user groups when the
    /// action names some. Sessions carry no workstation yet, so the workstations of the action are not applied (WKS, later).
    /// </summary>
    private int OnPopup(Internal.Actions.AlarmPopup popup)
    {
        Subscription[] targets;
        lock (_lock)
        {
            targets = [.. _subscriptions];
        }

        var groups = popup.Audience.UserGroups;
        var sent = 0;
        foreach (var subscription in targets.Where(s => s.Matches(popup.Alarm)))
        {
            if (groups.Count > 0 && (_viewers is null || !_viewers.Viewer(subscription.User).Groups.Overlaps(groups)))
            {
                continue;
            }

            _notices.Send(subscription.Session, Notice(popup.Alarm));
            sent++;
        }

        return sent;
    }

    private static NoticeMessage Notice(Alarm alarm) => new("alarm.popup",
        new Dictionary<string, string> { ["alarmId"] = alarm.Id.Value.ToString("N"), ["priority"] = alarm.Priority.ToString(System.Globalization.CultureInfo.InvariantCulture) }, "warning");

    /// <inheritdoc />
    public string Name => "alarms";

    /// <inheritdoc />
    public PermissionCode? Permission => PermissionCode.FromTrusted(ViewPermission);

    /// <inheritdoc />
    public bool OperationRead => true;

    /// <inheritdoc />
    public bool Coalescable => false;

    /// <inheritdoc />
    public int? MaxPerConnection => 4;

    /// <inheritdoc />
    public async ValueTask<Result<ILiveSubscription>> CreateAsync(ICurrentUser user, JsonElement filter, long? resumeFrom, ILiveSink sink, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(sink);
        var scope = await user.GetVisibleScopeAsync(PermissionCode.FromTrusted(ViewPermission), ct).ConfigureAwait(false);
        var parsed = Parse(filter, user);
        if (!parsed.TryGetValue(out var f, out var error))
        {
            return error!;
        }

        return new Subscription(this, user, scope, f, sink);
    }

    internal AlarmDto Dto(Alarm a, bool removed = false) => new(
        a.Id.Value, a.RuleId.Value, a.RuleKey, a.Source.Device?.Value, Camel(a.State), a.Priority, _bands.BandOf(a.Priority), a.Title.Key,
        a.Title.Args.ToDictionary(p => p.Key, p => p.Value?.ToString() ?? string.Empty), a.RaisedAt, a.LastOccurrenceAt, a.Count, a.ConditionActive,
        a.AcknowledgedAt, a.AcknowledgedBy?.Value, a.Owner?.User?.Value, a.Owner?.Group?.Value, a.ShelvedUntil, a.Procedure?.Value, a.EscalationLevel, removed, a.LouderSound);

    private static string Camel(AlarmState state) => char.ToLowerInvariant(state.ToString()[0]) + state.ToString()[1..];

    private static Result<AlarmFilter> Parse(JsonElement filter, ICurrentUser user)
    {
        try
        {
            var parsed = filter.ValueKind is JsonValueKind.Object ? filter.Deserialize(AlarmJson.Info<AlarmFilter>()) : AlarmFilter.All;
            return (parsed ?? AlarmFilter.All) with { ForUser = user.UserId };
        }
        catch (JsonException)
        {
            return Error.Validation("api.live.filter_invalid", [new FieldError("/", ErrorCode.FromTrusted("common.value.invalid_format"), new Dictionary<string, object?>())]);
        }
    }

    private void OnTransition(AlarmTransition t)
    {
        Subscription[] targets;
        long sequence;
        lock (_lock)
        {
            targets = [.. _subscriptions];
            sequence = ++_sequence;
        }

        foreach (var subscription in targets)
        {
            subscription.Deliver(t, sequence);
        }

        if (t.Kind == "alarm.raised" && _runtime.Rule(t.Alarm.RuleId)?.Display.Popup == true)
        {
            foreach (var subscription in targets.Where(s => s.Matches(t.Alarm)))
            {
                _notices.Send(subscription.Session, Notice(t.Alarm));
            }
        }
    }

    private sealed class Subscription(AlarmsTopic topic, ICurrentUser user, IVisibleScope scope, AlarmFilter filter, ILiveSink sink) : ILiveSubscription
    {
        private readonly Lock _lock = new();
        private readonly HashSet<AlarmId> _sent = [];
        private AlarmFilter _filter = filter;

        public SessionId Session => user.SessionId;

        public UserId User => user.UserId;

        public bool Matches(Alarm a)
        {
            lock (_lock)
            {
                return topic._query.Matches(a, _filter, scope);
            }
        }

        public void Deliver(AlarmTransition t, long sequence)
        {
            var alarm = t.Alarm;
            lock (_lock)
            {
                var matches = alarm.IsOpen && topic._query.Matches(alarm, _filter, scope);
                if (matches)
                {
                    _sent.Add(alarm.Id);
                    sink.Delta(sequence, topic.Dto(alarm), null);
                }
                else if (_sent.Remove(alarm.Id))
                {
                    sink.Delta(sequence, topic.Dto(alarm, removed: true), null);
                }
            }
        }

        public ValueTask<SubscribeOutcome> StartAsync(CancellationToken ct)
        {
            lock (topic._lock)
            {
                topic._subscriptions.Add(this);
            }

            return ValueTask.FromResult(new SubscribeOutcome(false, SendSnapshot()));
        }

        public ValueTask<Result> UpdateFilterAsync(JsonElement newFilter, CancellationToken ct)
        {
            var parsed = Parse(newFilter, user);
            if (!parsed.TryGetValue(out var f, out var error))
            {
                return ValueTask.FromResult(Result.Failure(error!));
            }

            List<Alarm> before;
            lock (_lock)
            {
                _filter = f;
                before = [.. topic._query.GetActive(AlarmFilter.All, EverythingScope.Instance).Where(a => _sent.Contains(a.Id))];
                foreach (var a in before.Where(a => !topic._query.Matches(a, f, scope)))
                {
                    _sent.Remove(a.Id);
                    sink.Delta(topic._sequence, topic.Dto(a, removed: true), null);
                }
            }

            var added = topic._query.GetActive(f, scope).Where(a => { lock (_lock) { return _sent.Add(a.Id); } }).Select(a => (object)topic.Dto(a)).ToList();
            if (added.Count > 0)
            {
                sink.SendSnapshot(topic._sequence, added);
            }

            return ValueTask.FromResult(Result.Success());
        }

        public ValueTask ResyncAsync(string reason, CancellationToken ct)
        {
            sink.Resync(reason);
            SendSnapshot();
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            lock (topic._lock)
            {
                topic._subscriptions.Remove(this);
            }

            return ValueTask.CompletedTask;
        }

        private long SendSnapshot()
        {
            var sequence = Interlocked.Read(ref topic._sequence);
            List<object> items;
            lock (_lock)
            {
                var alarms = topic._query.GetActive(_filter, scope);
                _sent.Clear();
                foreach (var a in alarms)
                {
                    _sent.Add(a.Id);
                }

                items = [.. alarms.Select(a => (object)topic.Dto(a))];
            }

            sink.SendSnapshot(sequence, items);
            return sequence;
        }
    }
}
