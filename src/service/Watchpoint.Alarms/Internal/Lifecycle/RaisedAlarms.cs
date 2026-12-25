using Watchpoint.Alarms.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Alarms.Internal.Lifecycle;

/// <summary>
/// Announces each raised alarm once on this node (spec ALM §9.1): when its record is in the log, or <see cref="Patience"/> after it was raised
/// when the log is slow. An operator must not miss a popup because of the log. Any thread.
/// </summary>
/// <param name="announce">Told of each alarm.</param>
/// <param name="time">The clock.</param>
internal sealed class RaisedAlarms(Action<Alarm> announce, TimeProvider time) : IDisposable
{
    /// <summary>How long an alarm waits for its record.</summary>
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(2);

    // How long an announced alarm whose record did not come is remembered.
    private static readonly TimeSpan _remembered = TimeSpan.FromHours(1);

    private readonly Lock _gate = new();
    private readonly Dictionary<AlarmId, Alarm> _waiting = [];
    private readonly Dictionary<AlarmId, DateTimeOffset> _announced = [];
    private readonly Queue<(AlarmId Id, DateTimeOffset Due)> _due = [];
    private ITimer? _timer;
    private bool _armed;

    /// <summary>An alarm was raised here; its record is on its way.</summary>
    /// <param name="alarm">The alarm.</param>
    public void Raised(Alarm alarm)
    {
        ArgumentNullException.ThrowIfNull(alarm);
        lock (_gate)
        {
            if (_announced.ContainsKey(alarm.Id) || !_waiting.TryAdd(alarm.Id, alarm))
            {
                return;
            }

            _due.Enqueue((alarm.Id, time.GetUtcNow() + Patience));
            Arm(Patience);
        }
    }

    /// <summary>The <c>alarm.raised</c> record of an alarm is in the log, from this node or another one.</summary>
    /// <param name="alarm">The alarm.</param>
    public void Logged(Alarm alarm)
    {
        ArgumentNullException.ThrowIfNull(alarm);
        lock (_gate)
        {
            _waiting.Remove(alarm.Id);
            if (_announced.Remove(alarm.Id))
            {
                return;
            }
        }

        announce(alarm);
    }

    /// <summary>The record will not come from this node: the next owner of the partition raises the alarm. If it was announced already, that stays known.</summary>
    /// <param name="id">The alarm.</param>
    public void TakenBack(AlarmId id)
    {
        lock (_gate)
        {
            _waiting.Remove(id);
        }
    }

    /// <inheritdoc />
    public void Dispose() => _timer?.Dispose();

    private void Arm(TimeSpan after)
    {
        if (!_armed)
        {
            _armed = true;
            _timer ??= time.CreateTimer(_ => OnTimer(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _timer.Change(after, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnTimer()
    {
        List<Alarm> late = [];
        lock (_gate)
        {
            _armed = false;
            var now = time.GetUtcNow();
            foreach (var old in _announced.Where(a => a.Value < now - _remembered).Select(a => a.Key).ToList())
            {
                _announced.Remove(old);
            }

            while (_due.TryPeek(out var next))
            {
                if (next.Due > now)
                {
                    Arm(next.Due - now);
                    break;
                }

                _due.Dequeue();
                if (_waiting.Remove(next.Id, out var alarm))
                {
                    _announced[next.Id] = now;
                    late.Add(alarm);
                }
            }
        }

        late.ForEach(announce);
    }
}
