using System.Diagnostics.CodeAnalysis;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Alarms.Internal.Lifecycle;

/// <summary>
/// The transitions of one partition that are applied but whose records are not in the log yet (spec ALM §9.1). When another node runs the
/// partition before they are written, they never will be, and the alarms go back to what the log says. Belongs to the partition's worker.
/// </summary>
internal sealed class UnloggedTransitions
{
    private readonly Dictionary<AlarmId, Entry> _alarms = [];
    private readonly Dictionary<Guid, AlarmId> _records = [];

    /// <summary>A transition was applied and its record handed to the writer.</summary>
    /// <param name="record">The record.</param>
    /// <param name="before">The alarm before it; <see langword="null"/> when it raised the alarm.</param>
    /// <param name="after">The alarm after it.</param>
    /// <param name="asked">Whether somebody asked for it, such as an acknowledgement.</param>
    public void Add(LogEnvelope record, Alarm? before, Alarm after, bool asked = false)
    {
        if (!_records.TryAdd(record.Id, after.Id))
        {
            return;
        }

        if (!_alarms.TryGetValue(after.Id, out var entry))
        {
            _alarms[after.Id] = entry = new Entry { Logged = before };
        }

        entry.Waiting.Enqueue((record.Id, after, asked));
    }

    /// <summary>
    /// The alarm before the first thing somebody asked for that is not in the log: when the node stops now, nobody may find it acknowledged, closed or commented
    /// later. What the alarm itself did stays, the raising most of all.
    /// </summary>
    /// <param name="id">The alarm.</param>
    /// <param name="before">The alarm; <see langword="null"/>: it was raised by what was asked for.</param>
    /// <returns>Whether something of that kind waits.</returns>
    public bool TryBeforeAsked(AlarmId id, out Alarm? before)
    {
        before = null;
        if (_alarms.TryGetValue(id, out var entry))
        {
            before = entry.Logged;
            foreach (var (_, after, asked) in entry.Waiting)
            {
                if (asked)
                {
                    return true;
                }

                before = after;
            }
        }

        return false;
    }

    /// <summary>A record is in the log.</summary>
    /// <param name="record">Its id.</param>
    /// <param name="after">The alarm after it.</param>
    /// <returns>Whether it is one of a transition applied here and not known to be in the log before.</returns>
    public bool TryTake(Guid record, [NotNullWhen(true)] out Alarm? after)
    {
        after = null;
        if (!_records.TryGetValue(record, out var id))
        {
            return false;
        }

        var entry = _alarms[id];
        while (after is null && entry.Waiting.TryDequeue(out var next))
        {
            _records.Remove(next.Record);
            entry.Logged = next.After;
            after = next.Record == record ? next.After : null;
        }

        if (entry.Waiting.Count == 0)
        {
            _alarms.Remove(id);
        }

        return after is not null;
    }

    /// <summary>The alarm of a record that is not written.</summary>
    /// <param name="record">Its id.</param>
    /// <returns>The alarm, or <see langword="null"/> when the record is not waited for.</returns>
    public AlarmId? AlarmOf(Guid record) => _records.TryGetValue(record, out var id) ? id : null;

    /// <summary>The transitions of an alarm will not be written.</summary>
    /// <param name="id">The alarm.</param>
    /// <param name="logged">The alarm as the log has it; <see langword="null"/>: not at all.</param>
    /// <returns>Whether some were waiting.</returns>
    public bool TryDrop(AlarmId id, out Alarm? logged)
    {
        logged = null;
        if (!_alarms.Remove(id, out var entry))
        {
            return false;
        }

        foreach (var (record, _, _) in entry.Waiting)
        {
            _records.Remove(record);
        }

        logged = entry.Logged;
        return true;
    }

    /// <summary>The log refused one record for good. Something somebody asked for is not waited for any more.</summary>
    /// <param name="record">Its id.</param>
    /// <param name="before">The alarm as it is without it.</param>
    /// <returns>Whether to show the alarm so: not when a later transition waits, because that one is built on it and its record says the whole alarm.</returns>
    public bool TryRefuse(Guid record, [NotNullWhen(true)] out Alarm? before)
    {
        before = null;
        if (!_records.TryGetValue(record, out var id) || _alarms[id] is not { } entry || !entry.Waiting.Single(w => w.Record == record).Asked)
        {
            return false;
        }

        var waiting = entry.Waiting.ToList();
        var at = waiting.FindIndex(w => w.Record == record);
        var last = at == waiting.Count - 1;
        before = last ? (at > 0 ? waiting[at - 1].After : entry.Logged) : null;
        waiting.RemoveAt(at);
        _records.Remove(record);
        entry.Waiting.Clear();
        waiting.ForEach(entry.Waiting.Enqueue);
        if (waiting.Count == 0)
        {
            _alarms.Remove(id);
        }

        return before is not null;
    }

    /// <summary>The alarms with transitions that are not in the log.</summary>
    /// <returns>The alarms.</returns>
    public IReadOnlyList<AlarmId> Alarms() => [.. _alarms.Keys];

    private sealed class Entry
    {
        public Alarm? Logged { get; set; }

        public Queue<(Guid Record, Alarm After, bool Asked)> Waiting { get; } = new();
    }
}
