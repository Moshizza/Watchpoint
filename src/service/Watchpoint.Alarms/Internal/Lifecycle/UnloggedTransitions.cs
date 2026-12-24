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
    public void Add(LogEnvelope record, Alarm? before, Alarm after)
    {
        if (!_records.TryAdd(record.Id, after.Id))
        {
            return;
        }

        if (!_alarms.TryGetValue(after.Id, out var entry))
        {
            _alarms[after.Id] = entry = new Entry { Logged = before };
        }

        entry.Waiting.Enqueue((record.Id, after));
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

        foreach (var (record, _) in entry.Waiting)
        {
            _records.Remove(record);
        }

        logged = entry.Logged;
        return true;
    }

    /// <summary>The alarms with transitions that are not in the log.</summary>
    /// <returns>The alarms.</returns>
    public IReadOnlyList<AlarmId> Alarms() => [.. _alarms.Keys];

    private sealed class Entry
    {
        public Alarm? Logged { get; set; }

        public Queue<(Guid Record, Alarm After)> Waiting { get; } = new();
    }
}
