using Watchpoint.Alarms.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Alarms.Internal.Lifecycle;

/// <summary>
/// Finds the alarms this node first sees when it takes a partition over (spec ALM §9.1). It follows every partition from its start, so it announced each alarm it holds, or that
/// alarm is older than the node; one that comes with a stored snapshot or a replay and was not held before was never announced here. No time is compared: the clocks of the
/// nodes differ. System alarms are kept apart from those of devices: they are in the same partitions, and complete at another moment. Any thread.
/// </summary>
internal sealed class UnseenAlarms
{
    private readonly Lock _gate = new();

    // What was held before the first change since the partition was complete.
    private readonly Dictionary<(int Partition, bool System), HashSet<AlarmId>> _held = [];
    private readonly HashSet<(int Partition, bool System)> _begun = [];
    private bool _systemBegun;

    /// <summary>A snapshot or a replayed record is about to change the alarms of a partition.</summary>
    /// <param name="partition">The partition.</param>
    /// <param name="system">Whether system alarms change, or those of devices.</param>
    /// <param name="lifecycle">The alarms it has now; only read the first time.</param>
    public void Changing(int partition, bool system, AlarmLifecycle lifecycle)
    {
        lock (_gate)
        {
            if (!_held.ContainsKey((partition, system)))
            {
                _held[(partition, system)] = [.. lifecycle.All.Select(a => a.Id)];
            }
        }
    }

    /// <summary>An alarm is announced in the usual way.</summary>
    /// <param name="alarm">The alarm.</param>
    public void Announced(Alarm alarm)
    {
        lock (_gate)
        {
            _held.GetValueOrDefault((alarm.Partition, alarm.Source.Device is null))?.Add(alarm.Id);
        }
    }

    /// <summary>The alarms of devices of a partition are complete.</summary>
    /// <param name="partition">The partition.</param>
    /// <param name="alarms">The alarms of the partition.</param>
    /// <returns>The active ones this node has to announce; none the first time, at the start of the node.</returns>
    public IReadOnlyList<Alarm> Complete(int partition, IReadOnlyList<Alarm> alarms)
    {
        lock (_gate)
        {
            _held.Remove((partition, false), out var held);
            return _begun.Add((partition, false)) || held is null ? [] : Unseen(alarms, held, system: false);
        }
    }

    /// <summary>The system alarms of partitions are complete.</summary>
    /// <param name="partitions">The partitions this node gained.</param>
    /// <param name="alarms">The alarms of a partition.</param>
    /// <returns>The active ones this node has to announce; none the first time, at the start of the node.</returns>
    public IReadOnlyList<Alarm> CompleteSystem(IReadOnlyCollection<int> partitions, Func<int, IReadOnlyList<Alarm>> alarms)
    {
        lock (_gate)
        {
            if (!_systemBegun)
            {
                // The start shows the system alarms of every partition, also of those of other nodes.
                _systemBegun = true;
                foreach (var key in _held.Keys.Where(k => k.System).ToList())
                {
                    _held.Remove(key);
                }

                return [];
            }

            return [.. partitions.SelectMany(p => _held.Remove((p, true), out var held) ? Unseen(alarms(p), held, system: true) : [])];
        }
    }

    // Acknowledged, shelved or ended meanwhile: nobody has to be told any more.
    private static List<Alarm> Unseen(IReadOnlyList<Alarm> alarms, HashSet<AlarmId> held, bool system) =>
        [.. alarms.Where(a => a.State == AlarmState.Active && a.Source.Device is null == system && !held.Contains(a.Id))];
}
