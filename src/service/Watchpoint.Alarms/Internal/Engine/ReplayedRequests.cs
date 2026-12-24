using Watchpoint.Kernel.Ids;

namespace Watchpoint.Alarms.Internal.Engine;

/// <summary>
/// The requests of records replayed at recovery whose transition was not seen in the log yet (spec ALM §9). The log is the truth: a request
/// followed by the <c>alarm.*</c> record it caused was applied before the node stopped and is dropped. What is left when the replay ends was
/// lost with the node (killed between the append of a record and of its alarm records) and is applied then, once.
/// </summary>
internal sealed class ReplayedRequests
{
    private readonly List<AlarmRequest> _waiting = [];

    /// <summary>Keeps the requests of a replayed record.</summary>
    /// <param name="requests">The requests, in order.</param>
    public void Add(IReadOnlyList<AlarmRequest> requests) => _waiting.AddRange(requests);

    /// <summary>
    /// A transition is in the log: drops the request that caused it and the ones before it that were handled with it. The cause is the request of the
    /// same rule, source and time; a request that depends on the device state may have another time, because the state seen while replaying
    /// is the one after the replayed batch, so the rule may be found true (or false) at another record than the first time.
    /// </summary>
    /// <param name="kind">The record kind.</param>
    /// <param name="rule">The rule of the alarm.</param>
    /// <param name="source">The source of the alarm.</param>
    /// <param name="at">The time of the transition.</param>
    public void Recorded(string kind, AlarmRuleId rule, DeviceId? source, DateTimeOffset at)
    {
        if (_waiting.Count == 0 || kind is not ("alarm.raised" or "alarm.occurred" or "alarm.resolved"))
        {
            return;
        }

        var raise = kind != "alarm.resolved";
        bool Same(AlarmRequest r) => r.Rule == rule && r.Source == source;
        bool Causes(AlarmRequest r) => Same(r) && (r is AlarmRequest.Raise) == raise;

        var cause = _waiting.FindIndex(r => Causes(r) && r.At == at);
        if (cause >= 0)
        {
            // Requests are handled in order, so the exact ones before the cause were handled too.
            RemoveUpTo(cause, r => Same(r) || (r is AlarmRequest.Raise && !DependsOnState(r)));
            return;
        }

        cause = _waiting.FindIndex(r => Causes(r) && DependsOnState(r));
        if (cause >= 0)
        {
            RemoveUpTo(cause, Same);
        }
    }

    /// <summary>Takes the requests no transition was found for.</summary>
    /// <returns>The requests, in order.</returns>
    public IReadOnlyList<AlarmRequest> Take()
    {
        if (_waiting.Count == 0)
        {
            return [];
        }

        AlarmRequest[] left = [.. _waiting];
        _waiting.Clear();
        return left;
    }

    // A resolve may come from an end condition on the state; its request does not say.
    private static bool DependsOnState(AlarmRequest request) => request is AlarmRequest.Resolve or AlarmRequest.Raise { Cause: "state" or "health" };

    private void RemoveUpTo(int last, Predicate<AlarmRequest> match)
    {
        for (var i = last; i >= 0; i--)
        {
            if (match(_waiting[i]))
            {
                _waiting.RemoveAt(i);
            }
        }
    }
}
