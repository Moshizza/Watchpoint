using System.Text.Json;
using Microsoft.Extensions.Logging;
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
    private readonly LiveFeed<Change> _changes;

    private readonly IAlarmViewerDirectory? _viewers;

    internal AlarmsTopic(AlarmRuntime runtime, AlarmQuery query, PriorityBands bands, IAlarmNoticeSender notices,
        Internal.Actions.AlarmPopupChannel? popups = null, IAlarmViewerDirectory? viewers = null, ILogger<AlarmsTopic>? logger = null)
    {
        _runtime = runtime;
        _query = query;
        _bands = bands;
        _notices = notices;
        _viewers = viewers;
        _changes = new LiveFeed<Change>(Name, logger);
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

    /// <summary>On the partition worker: numbers and queues the transition, nothing else (matching and sending are the subscriptions').</summary>
    private void OnTransition(AlarmTransition t) =>
        _changes.Publish(new Change(t, t.Kind == "alarm.raised" && _runtime.Rule(t.Alarm.RuleId)?.Display.Popup == true, null));

    /// <summary>
    /// A transition, or a new filter of one subscription: the alarms that leave it are announced under a sequence of their own,
    /// after the changes before it.
    /// </summary>
    private sealed record Change(AlarmTransition? Transition, bool Popup, Subscription? Filtered);

    private sealed class Subscription(AlarmsTopic topic, ICurrentUser user, IVisibleScope scope, AlarmFilter filter, ILiveSink sink) : LiveSubscription<Change>(topic._changes, sink)
    {
        private readonly HashSet<AlarmId> _sent = [];

        /// <summary>The filter the client asked for last; <see cref="_filter"/> follows when its change is reached.</summary>
        private volatile AlarmFilter _requested = filter;
        private volatile AlarmFilter _filter = filter;

        public SessionId Session => user.SessionId;

        public UserId User => user.UserId;

        public bool Matches(Alarm a) => topic._query.Matches(a, _filter, scope);

        public override async ValueTask<SubscribeOutcome> StartAsync(CancellationToken ct)
        {
            lock (topic._lock)
            {
                topic._subscriptions.Add(this);
            }

            return await base.StartAsync(ct).ConfigureAwait(false);
        }

        public override ValueTask<Result> UpdateFilterAsync(JsonElement filter, CancellationToken ct)
        {
            if (!Parse(filter, user).TryGetValue(out var next, out var error))
            {
                return ValueTask.FromResult(Result.Failure(error));
            }

            _requested = next;
            topic._changes.Publish(new Change(null, false, this));
            return ValueTask.FromResult(Result.Success());
        }

        public override async ValueTask DisposeAsync()
        {
            lock (topic._lock)
            {
                topic._subscriptions.Remove(this);
            }

            await base.DisposeAsync().ConfigureAwait(false);
        }

        protected override ValueTask<IReadOnlyList<object>> ReadSnapshotAsync(CancellationToken ct)
        {
            _filter = _requested;
            var alarms = topic._query.GetActive(_filter, scope);
            _sent.Clear();
            _sent.UnionWith(alarms.Select(a => a.Id));
            return ValueTask.FromResult<IReadOnlyList<object>>([.. alarms.Select(a => (object)topic.Dto(a))]);
        }

        protected override ValueTask DeliverAsync(long sequence, Change change, CancellationToken ct)
        {
            if (change.Transition is { } transition)
            {
                Deliver(sequence, transition.Alarm);
            }
            else if (change.Filtered == this)
            {
                ApplyFilter(sequence);
            }

            return ValueTask.CompletedTask;
        }

        /// <summary>The popup also goes out for an alarm that was raised while the snapshot was read.</summary>
        protected override void Handled(Change change)
        {
            if (change is { Popup: true, Transition: { } raised } && Matches(raised.Alarm))
            {
                topic._notices.Send(Session, Notice(raised.Alarm));
            }
        }

        private void Deliver(long sequence, Alarm alarm)
        {
            if (alarm.IsOpen && Matches(alarm))
            {
                _sent.Add(alarm.Id);
                Sink.Delta(sequence, topic.Dto(alarm), null);
            }
            else if (_sent.Remove(alarm.Id))
            {
                Sink.Delta(sequence, topic.Dto(alarm, removed: true), null);
            }
        }

        /// <summary>The alarms that leave the filter in one delta, then the ones it adds as a snapshot at the same sequence.</summary>
        private void ApplyFilter(long sequence)
        {
            _filter = _requested;
            var removed = topic._query.GetActive(AlarmFilter.All, EverythingScope.Instance).Where(a => _sent.Contains(a.Id) && !Matches(a)).ToList();
            if (removed.Count > 0)
            {
                _sent.ExceptWith(removed.Select(a => a.Id));
                Sink.Delta(sequence, new LiveDeltaBatch([.. removed.Select(a => (object)topic.Dto(a, removed: true))]), null);
            }

            var added = topic._query.GetActive(_filter, scope).Where(a => _sent.Add(a.Id)).Select(a => (object)topic.Dto(a)).ToList();
            if (added.Count > 0)
            {
                Sink.SendSnapshot(sequence, added);
            }
        }
    }
}
