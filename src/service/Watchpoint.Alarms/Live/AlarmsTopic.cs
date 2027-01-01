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
using Watchpoint.Kernel.Text;

namespace Watchpoint.Alarms.Live;

/// <summary>
/// The <c>alarms</c> topic (spec ALM §8): the filter is an <see cref="AlarmFilter"/>; the snapshot is the open alarms matching it within the
/// subscriber's visible scope; a delta follows every transition (never coalesced), and an alarm that stops matching (closed, or out of the
/// filter) is announced with a <see cref="AlarmDto.Removed"/> item.
/// </summary>
public sealed class AlarmsTopic : ILiveTopic
{
    /// <summary>The permission required to subscribe.</summary>
    public const string ViewPermission = "alarms.view";

    private readonly AlarmRuntime _runtime;
    private readonly AlarmQuery _query;
    private readonly PriorityBands _bands;
    private readonly LiveFeed<Change> _changes;

    private readonly IAlarmAuthorizer? _authorizer;
    private readonly IUserNames? _names;
    private readonly AlarmActionRights? _rights;

    internal AlarmsTopic(AlarmRuntime runtime, AlarmQuery query, PriorityBands bands, IAlarmAuthorizer? authorizer = null, ILogger<AlarmsTopic>? logger = null,
        IUserNames? names = null, AlarmActionRights? rights = null)
    {
        _runtime = runtime;
        _query = query;
        _bands = bands;
        _authorizer = authorizer;
        _names = names;
        _rights = rights;
        _changes = new LiveFeed<Change>(Name, logger);
        runtime.Transitioned += t => _changes.Publish(new Change(t.Alarm, null)); // On the partition worker: matching and sending happen elsewhere.
        runtime.Recovered += () => _changes.Publish(new Change(null, null));
    }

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
        a.Title.Args.ToDictionary(p => p.Key, p => ArgumentText.Of(p.Value) ?? string.Empty), a.RaisedAt, a.LastOccurrenceAt, a.Count, a.ConditionActive,
        a.AcknowledgedAt, a.AcknowledgedBy?.Value, a.Owner?.User?.Value, a.Owner?.Group?.Value, a.ShelvedUntil, a.Procedure?.Value, a.EscalationLevel, removed, a.LouderSound,
        _names?.NameOf(a.AcknowledgedBy), _names?.NameOf(a.Owner?.User),
        a.Owner?.Group is { } group ? _authorizer?.GroupName(group, language) : null);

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

        private bool Matches(Alarm a) => topic._query.Matches(a, _filter, _scope);

        private async ValueTask ReadScopeAsync(CancellationToken ct) => _scope = await topic.ScopeAsync(user, ct).ConfigureAwait(false);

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
