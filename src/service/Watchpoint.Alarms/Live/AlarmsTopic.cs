using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.Alarms.Internal.Service;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Identity.Contracts;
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
    private readonly System.Collections.Concurrent.ConcurrentQueue<(long Number, Alarm Alarm)> _popups = new();
    private readonly ILogger? _logger;
    private long _popupsRaised;
    private int _sendingPopups;

    private readonly IAlarmViewerDirectory? _viewers;
    private readonly IUserNames? _names;
    private readonly AlarmActionRights? _rights;

    internal AlarmsTopic(AlarmRuntime runtime, AlarmQuery query, PriorityBands bands, IAlarmNoticeSender notices,
        Internal.Actions.AlarmPopupChannel? popups = null, IAlarmViewerDirectory? viewers = null, ILogger<AlarmsTopic>? logger = null,
        IUserNames? names = null, AlarmActionRights? rights = null)
    {
        _runtime = runtime;
        _query = query;
        _bands = bands;
        _notices = notices;
        _viewers = viewers;
        _names = names;
        _rights = rights;
        _logger = logger;
        _changes = new LiveFeed<Change>(Name, logger);
        runtime.Transitioned += t => _changes.Publish(new Change(t.Alarm, null)); // On the partition worker: matching and sending happen elsewhere.
        runtime.Raised += OnRaised;
        runtime.Recovered += () => _changes.Publish(new Change(null, null));
        runtime.PopupFollowed += popup => ThreadPool.UnsafeQueueUserWorkItem(static p => _ = p.Topic.OnPopup(p.Popup), (Topic: this, Popup: popup), preferLocal: false);
        if (popups is not null)
        {
            popups.Requested += OnPopup;
        }
    }

    /// <summary>
    /// A <c>Popup</c> action (ALM §14): the <c>alarm.popup</c> notice to the sessions that see the alarm, limited to members of the user groups when the
    /// action names some. Sessions carry no workstation yet, so the workstations of the action are not applied (WKS, later).
    /// </summary>
    private async Task<int> OnPopup(Internal.Actions.AlarmPopup popup)
    {
        await ReadScopesAsync().ConfigureAwait(false);
        var groups = popup.Audience.UserGroups;
        return Notify(popup.Alarm, s => groups.Count == 0 || (_viewers is not null && _viewers.Viewer(s.User).Groups.Overlaps(groups)));
    }

    /// <summary>One notice per session that sees the alarm, whatever the number of its subscriptions.</summary>
    private int Notify(Alarm alarm, Func<Subscription, bool>? audience = null)
    {
        var sent = new HashSet<SessionId>();
        foreach (var subscription in Subscriptions())
        {
            try
            {
                if (!sent.Contains(subscription.Session) && subscription.Matches(alarm) && audience?.Invoke(subscription) != false)
                {
                    _notices.Send(subscription.Session, Notice(alarm));
                    sent.Add(subscription.Session);
                }
            }
#pragma warning disable CA1031 // One session that fails must not keep the popup from the others.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                if (_logger is not null)
                {
                    AlarmsLog.PopupFailed(_logger, alarm.Id.Value, ex);
                }
            }
        }

        return sent.Count;
    }

    private Subscription[] Subscriptions()
    {
        lock (_lock)
        {
            return [.. _subscriptions];
        }
    }

    /// <summary>Gets a value indicating whether every popup was sent (tests).</summary>
    internal bool PopupsSent => _popups.IsEmpty && Volatile.Read(ref _sendingPopups) == 0;

    /// <summary>
    /// Sends the waiting popups, in order, on a pool thread. They do not go through the subscriptions: one that falls behind or
    /// gets a fresh snapshot skips deltas, and a popup must neither be lost nor shown twice.
    /// </summary>
    private async Task SendPopupsAsync()
    {
        do
        {
            while (_popups.TryDequeue(out var popup))
            {
                var (number, alarm) = popup;
                await ReadScopesAsync().ConfigureAwait(false);
                Notify(alarm, s => s.PopupsBefore < number); // Not to one that came after the alarm: its snapshot holds it.
            }

            Volatile.Write(ref _sendingPopups, 0);
        }
        while (!_popups.IsEmpty && Interlocked.Exchange(ref _sendingPopups, 1) == 0);
    }

    /// <summary>The scopes as they are now: a right that ended without a change since must not let a popup through.</summary>
    private async Task ReadScopesAsync()
    {
        foreach (var subscription in Subscriptions())
        {
            try
            {
                await subscription.ReadScopeAsync(CancellationToken.None).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // The rights of one session must not keep the popup from the others.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                if (_logger is not null)
                {
                    AlarmsLog.PopupRightsFailed(_logger, subscription.Session.Value, ex);
                }
            }
        }
    }

    private static NoticeMessage Notice(Alarm alarm) => new("alarm.popup",
        new Dictionary<string, string> { ["alarmId"] = alarm.Id.Value.ToString("N"), ["priority"] = alarm.Priority.ToString(System.Globalization.CultureInfo.InvariantCulture) }, "warning");

    /// <inheritdoc />
    public string Name => "alarms";

    /// <inheritdoc />
    public PermissionCode? Permission => PermissionCode.FromTrusted(ViewPermission);

    /// <inheritdoc />
    public bool OperationRead => true;

    public bool FiltersByRights => true;

    /// <inheritdoc />
    public bool Coalescable => false;

    /// <inheritdoc />
    public int? MaxPerConnection => 4;

    public IReadOnlyList<Type> ItemTypes => [typeof(AlarmDto)];

    /// <inheritdoc />
    public async ValueTask<Result<ILiveSubscription>> CreateAsync(ICurrentUser user, JsonElement filter, long? resumeFrom, ILiveSink sink, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(sink);
        var scope = await ScopeAsync(user, ct).ConfigureAwait(false);
        var parsed = Parse(filter, user);
        if (!parsed.TryGetValue(out var f, out var error))
        {
            return error!;
        }

        return new Subscription(this, user, scope, f, sink);
    }

    private ValueTask<IVisibleScope> ScopeAsync(ICurrentUser user, CancellationToken ct) => user.GetVisibleScopeAsync(Permission!.Value, ct);

    /// <summary>The alarm as a reader sees it, with what they may do.</summary>
    internal AlarmDto Dto(Alarm a, ICurrentUser reader, bool removed = false) =>
        Dto(a, reader.Language, removed) with { MayAcknowledge = !removed && _rights?.Holds(AlarmEndpoints.Actor(reader), AlarmPermissions.Acknowledge, a).Allowed == true };

    internal AlarmDto Dto(Alarm a, string language, bool removed = false) => new(
        a.Id.Value, a.RuleId.Value, a.RuleKey, a.Source.Device?.Value, Camel(a.State), a.Priority, _bands.BandOf(a.Priority), a.Title.Key,
        a.Title.Args.ToDictionary(p => p.Key, p => p.Value?.ToString() ?? string.Empty), a.RaisedAt, a.LastOccurrenceAt, a.Count, a.ConditionActive,
        a.AcknowledgedAt, a.AcknowledgedBy?.Value, a.Owner?.User?.Value, a.Owner?.Group?.Value, a.ShelvedUntil, a.Procedure?.Value, a.EscalationLevel, removed, a.LouderSound,
        _names?.NameOf(a.AcknowledgedBy), _names?.NameOf(a.Owner?.User),
        a.Owner?.Group is { } group ? _viewers?.GroupName(group, language) : null);

    private static string Camel(AlarmState state) => char.ToLowerInvariant(state.ToString()[0]) + state.ToString()[1..];

    internal static Result<AlarmFilter> Parse(JsonElement filter, ICurrentUser user)
    {
        try
        {
            var parsed = filter.ValueKind is JsonValueKind.Object ? filter.Deserialize(AlarmJson.Info<AlarmFilter>()) : AlarmFilter.All;
            return (parsed ?? AlarmFilter.All) with { ForUser = user.UserId, Workstation = AlarmEndpoints.Workstation(user) };
        }
        catch (JsonException)
        {
            return Error.Validation("api.live.filter_invalid", [new FieldError("/", ErrorCode.FromTrusted("common.value.invalid_format"), new Dictionary<string, object?>())]);
        }
    }

    /// <summary>On the partition worker: numbers and queues the popup, nothing else.</summary>
    private void OnRaised(Alarm alarm)
    {
        if (_runtime.Rule(alarm.RuleId)?.Display.Popup == true)
        {
            _popups.Enqueue((Interlocked.Increment(ref _popupsRaised), alarm));
            if (Interlocked.Exchange(ref _sendingPopups, 1) == 0)
            {
                ThreadPool.UnsafeQueueUserWorkItem(static topic => _ = topic.SendPopupsAsync(), this, preferLocal: false);
            }
        }
    }

    /// <summary>
    /// An alarm after a transition, or a new filter of one subscription: the alarms that leave it are announced under a sequence of their own,
    /// after the changes before it. Neither: a recovery restored alarms without a transition, every subscription gets a fresh snapshot.
    /// </summary>
    private sealed record Change(Alarm? Alarm, Subscription? Filtered);

    private sealed class Subscription(AlarmsTopic topic, ICurrentUser user, IVisibleScope scope, AlarmFilter filter, ILiveSink sink) : LiveSubscription<Change>(topic._changes, sink)
    {
        private readonly HashSet<AlarmId> _sent = [];

        /// <summary>The filter the client asked for last; <see cref="_filter"/> follows when its change is reached.</summary>
        private volatile AlarmFilter _requested = filter;
        private volatile AlarmFilter _filter = filter;

        /// <summary>What the user may see, read again before every message: a right taken away also stops the changes already queued.</summary>
        private volatile IVisibleScope _scope = scope;

        public SessionId Session => user.SessionId;

        public UserId User => user.UserId;

        /// <summary>Gets the number of popups raised before the subscription started.</summary>
        public long PopupsBefore { get; } = Interlocked.Read(ref topic._popupsRaised);

        public bool Matches(Alarm a) => topic._query.Matches(a, _filter, _scope);

        public async ValueTask ReadScopeAsync(CancellationToken ct) => _scope = await topic.ScopeAsync(user, ct).ConfigureAwait(false);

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
            topic._changes.Publish(new Change(null, this));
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

        protected override async ValueTask<IReadOnlyList<object>> ReadSnapshotAsync(CancellationToken ct)
        {
            _filter = _requested;
            await ReadScopeAsync(ct).ConfigureAwait(false);
            var alarms = topic._query.GetActive(_filter, _scope);
            _sent.Clear();
            _sent.UnionWith(alarms.Select(a => a.Id));
            return [.. alarms.Select(a => (object)topic.Dto(a, user))];
        }

        protected override async ValueTask DeliverAsync(long sequence, Change change, CancellationToken ct)
        {
            await ReadScopeAsync(ct).ConfigureAwait(false);
            if (change.Alarm is { } alarm)
            {
                Deliver(sequence, alarm);
            }
            else if (change.Filtered == this)
            {
                ApplyFilter(sequence);
            }
            else if (change.Filtered is null)
            {
                await SendFreshSnapshotAsync(ct).ConfigureAwait(false);
            }
        }

        private void Deliver(long sequence, Alarm alarm)
        {
            if (alarm.IsOpen && Matches(alarm))
            {
                _sent.Add(alarm.Id);
                Sink.Delta(sequence, topic.Dto(alarm, user), null);
            }
            else if (_sent.Remove(alarm.Id))
            {
                Sink.Delta(sequence, topic.Dto(alarm, user, removed: true), null);
            }
        }

        /// <summary>The alarms that leave the filter in one delta; when it adds some, then everything it selects as a snapshot (the client replaces its list with it).</summary>
        private void ApplyFilter(long sequence)
        {
            _filter = _requested;
            var removed = topic._query.GetActive(AlarmFilter.All, EverythingScope.Instance).Where(a => _sent.Contains(a.Id) && !Matches(a)).ToList();
            if (removed.Count > 0)
            {
                _sent.ExceptWith(removed.Select(a => a.Id));
                Sink.Delta(sequence, new LiveDeltaBatch([.. removed.Select(a => (object)topic.Dto(a, user, removed: true))]), null);
            }

            var selected = topic._query.GetActive(_filter, _scope);
            if (selected.Any(a => !_sent.Contains(a.Id)))
            {
                _sent.UnionWith(selected.Select(a => a.Id));
                Sink.SendSnapshot(sequence, [.. selected.Select(a => (object)topic.Dto(a, user))]);
            }
        }
    }
}
