using System.Globalization;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Actions;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.Alarms.Internal.Service;
using Watchpoint.Api.Contracts;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Alarms.Live;

/// <summary>
/// The popups of alarms (spec ALM §8, §14): those the display of a rule asks for and those of <c>Popup</c> actions. Every node keeps them for its own sessions, also those another
/// node asked for (spec ALM §9.1), and finds them again in its alarms and rules after a restart. A popup goes when somebody acknowledges the alarm or it is closed.
/// </summary>
internal sealed class AlarmPopups : ILivePopupSource
{
    /// <summary>How long a popup about a closed alarm is offered: nothing else ends it.</summary>
    public static readonly TimeSpan ClosedFor = TimeSpan.FromMinutes(10);

    private static readonly PopupActionParameters _everyone = new([], []);

    private readonly AlarmRuntime _runtime;
    private readonly Func<AlarmActionRights> _rights;
    private readonly ISessionRegistry? _sessions;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private readonly Dictionary<AlarmId, List<Asked>> _asked = [];
    private DateTimeOffset _cleaned;

    /// <summary>Follows the alarms from now on; the rights are asked for only when somebody is to see one, so a host without them can start.</summary>
    public AlarmPopups(AlarmRuntime runtime, Func<AlarmActionRights> rights, AlarmPopupChannel actions, TimeProvider time, ISessionRegistry? sessions = null)
    {
        (_runtime, _rights, _sessions, _time) = (runtime, rights, sessions, time);
        runtime.Raised += OnRaised;
        runtime.PopupFollowed += Show;
        runtime.Transitioned += OnTransition;
        runtime.Recovered += OnRecovered;
        actions.Requested += Request;
    }

    /// <inheritdoc />
    public event Action<Guid?>? Changed;

    /// <inheritdoc />
    public string Kind => "alarm";

    /// <inheritdoc />
    public IReadOnlyList<LivePopup> OpenFor(ICurrentUser user, Guid? id = null)
    {
        ArgumentNullException.ThrowIfNull(user);
        List<Asked> asked;
        lock (_gate)
        {
            asked = id is not { } one ? [.. _asked.Values.SelectMany(a => a)] : [.. _asked.GetValueOrDefault(AlarmId.From(one)) ?? []];
        }

        var workstation = AlarmActionRights.WorkstationOf(user.WorkstationId);

        // The one asked for last: an escalation shows an alarm again to those it is for.
        return [.. asked.Where(a => !IsOver(a) && Sees(user.UserId, workstation, a.Popup)).GroupBy(a => a.Popup.Alarm.Id).Select(g => new LivePopup(g.Key.Value, g.Last().Occasion, g.Last().Restored))];
    }

    /// <summary>A popup an action asks for.</summary>
    /// <param name="popup">The popup.</param>
    /// <returns>For how many sessions of all nodes it is: who is signed in, not who looks.</returns>
    private int Request(AlarmPopup popup)
    {
        var sessions = _sessions?.ListActive(new SessionQuery())
            .Count(s => s.Side == SessionSide.Operation && Sees(s.UserId, s.WorkstationVerified ? AlarmActionRights.WorkstationOf(s.WorkstationId) : null, popup)) ?? 0;
        Show(popup);
        return sessions;
    }

    /// <summary>Those who see the alarm, of them the ones the action names, when it names any.</summary>
    private bool Sees(UserId user, WorkstationId? workstation, AlarmPopup popup) =>
        _rights().Admits(user, workstation, new AlarmAudience(popup.Audience.UserGroups, popup.Audience.Workstations)) && _rights().Sees(user, workstation, Now(popup.Alarm) ?? popup.Alarm);

    private void OnRaised(Alarm alarm)
    {
        if (_runtime.Rule(alarm.RuleId)?.Display.Popup == true)
        {
            Show(new AlarmPopup(alarm, _everyone, AlarmActionOn.Raised));
        }
    }

    private void Show(AlarmPopup popup)
    {
        var asked = new Asked(popup, Occasion(popup), _time.GetUtcNow());
        if (IsOver(asked))
        {
            return;
        }

        lock (_gate)
        {
            // Those about closed alarms: no transition ends them.
            if (asked.At - _cleaned >= ClosedFor)
            {
                _cleaned = asked.At;
                foreach (var old in _asked.Where(a => a.Value.TrueForAll(IsOver)).Select(a => a.Key).ToList())
                {
                    _asked.Remove(old);
                }
            }

            Add(asked);
        }

        Changed?.Invoke(popup.Alarm.Id.Value);
    }

    /// <summary>Under the lock.</summary>
    private void Add(Asked asked)
    {
        if (!_asked.TryGetValue(asked.Popup.Alarm.Id, out var known))
        {
            _asked[asked.Popup.Alarm.Id] = known = [];
        }

        known.Add(asked);
    }

    private static string Occasion(AlarmPopup popup) =>
        popup.On.ToString().ToLowerInvariant() + (popup.On == AlarmActionOn.Escalated ? popup.Alarm.EscalationLevel.ToString(CultureInfo.InvariantCulture) : string.Empty);

    /// <summary>On the partition worker: nothing is read or sent here.</summary>
    private void OnTransition(AlarmTransition transition)
    {
        lock (_gate)
        {
            if (!_asked.TryGetValue(transition.Alarm.Id, out var asked) || asked.RemoveAll(a => IsOver(a, transition.Alarm)) == 0)
            {
                return;
            }

            if (asked.Count == 0)
            {
                _asked.Remove(transition.Alarm.Id);
            }
        }

        Changed?.Invoke(transition.Alarm.Id.Value);
    }

    /// <summary>
    /// The alarms of a stored snapshot or a replay: those this node knows nothing of have the popups that their rule asks for in the state they are in. What it knew of an alarm that
    /// is gone goes when it is read.
    /// </summary>
    private void OnRecovered()
    {
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            foreach (var alarm in _runtime.Partitions.SelectMany(p => p.All).Where(a => a.IsOpen && !_asked.ContainsKey(a.Id)).ToList())
            {
                foreach (var popup in Due(alarm))
                {
                    Add(new Asked(popup, Occasion(popup), now, Restored: true));
                }
            }
        }

        Changed?.Invoke(null);
    }

    private IEnumerable<AlarmPopup> Due(Alarm alarm)
    {
        if (_runtime.Rule(alarm.RuleId) is not { } rule)
        {
            yield break;
        }

        var waits = alarm.State is AlarmState.Active or AlarmState.ActiveResolved;
        if (waits && rule.Display.Popup == true)
        {
            yield return new AlarmPopup(alarm, _everyone, AlarmActionOn.Raised);
        }

        foreach (var action in rule.Actions.Where(a => a.Kind == AlarmActionKind.Popup).OrderBy(a => a.On == AlarmActionOn.Escalated))
        {
            var due = action.On switch
            {
                AlarmActionOn.Raised => waits,
                AlarmActionOn.Resolved => alarm.State is AlarmState.ActiveResolved or AlarmState.Resolved,
                AlarmActionOn.Escalated => alarm.EscalationLevel > 0,
                AlarmActionOn.Acknowledged => !waits,
                _ => false,
            };
            if (due && AlarmActionParameters.ParsePopup(action.Parameters, out var audience) is null && audience is not null)
            {
                yield return new AlarmPopup(alarm, audience, action.On);
            }
        }
    }

    /// <summary>The alarm as it is now; <see langword="null"/>: forgotten, or it never was (spec ALM §9.1).</summary>
    private Alarm? Now(Alarm alarm) => _runtime.Partition(alarm.Partition).Find(alarm.Id);

    private bool IsOver(Asked asked) => IsOver(asked, Now(asked.Popup.Alarm));

    /// <summary>Somebody acknowledged it since, or it is closed. One about an alarm that was closed already goes after a while.</summary>
    private bool IsOver(Asked asked, Alarm? now) => asked.Popup.Alarm switch
    {
        { IsOpen: false } => _time.GetUtcNow() - asked.At >= ClosedFor,
        { State: AlarmState.Active or AlarmState.ActiveResolved } => now?.State is not (AlarmState.Active or AlarmState.ActiveResolved),
        _ => now?.IsOpen != true,
    };

    private sealed record Asked(AlarmPopup Popup, string Occasion, DateTimeOffset At, bool Restored = false);
}
