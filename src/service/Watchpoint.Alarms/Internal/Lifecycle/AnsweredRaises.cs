using Watchpoint.Kernel.Ids;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Alarms.Internal.Lifecycle;

/// <summary>Something an automation or a script asked for that is in the log and that the open alarms do not tell (spec ALM §7.4).</summary>
/// <param name="Alarm">The alarm.</param>
/// <param name="At">The time of the record.</param>
/// <param name="Record">The record that counted a raising in the alarm; <see langword="null"/>: the alarm is closed.</param>
internal sealed record AnsweredRaise(Guid Alarm, DateTimeOffset At, Guid? Record = null);

/// <summary>
/// What a partition remembers of the alarms that are no rule's of the site, so that one asked for again is not raised a second time, by whichever node runs the
/// partition then, and without a look into the log: the closed ones, which a stored state does not have, and the raisings that were counted in an open one. Only what
/// is in the log. It belongs to the worker of the partition, as its alarms do, and is stored with its evaluation state.
/// </summary>
internal sealed class AnsweredRaises
{
    /// <summary>How many a partition remembers; the oldest go first.</summary>
    public const int Limit = 1_000;

    // By time. What a stored state brings can be older than what is here.
    private readonly List<AnsweredRaise> _all = [];
    private readonly HashSet<(Guid Alarm, Guid? Record)> _known = [];
    private long _since;

    /// <summary>Gets what is remembered, for the stored state.</summary>
    public IReadOnlyList<AnsweredRaise> All => _all;

    /// <summary>
    /// Gets the time from which on nothing is missing. At first that is the beginning: without a stored state the whole log is read. Any thread.
    /// </summary>
    public DateTimeOffset Since => new(Volatile.Read(ref _since), TimeSpan.Zero);

    /// <summary>Remembers something that is in the log.</summary>
    /// <param name="answered">What.</param>
    public void Add(AnsweredRaise answered)
    {
        ArgumentNullException.ThrowIfNull(answered);
        if (!_known.Add((answered.Alarm, answered.Record)))
        {
            return;
        }

        var at = _all.Count;
        while (at > 0 && _all[at - 1].At > answered.At)
        {
            at--;
        }

        _all.Insert(at, answered);
        var old = _all[^1].At - AlarmRuntime.ClosedCache;
        var gone = Math.Max(_all.Count - Limit, _all.FindIndex(a => a.At >= old));
        if (gone > 0)
        {
            MissingUntil(_all[gone - 1].At);
            _all.Take(gone).ToList().ForEach(a => _known.Remove((a.Alarm, a.Record)));
            _all.RemoveRange(0, gone);
        }
    }

    /// <summary>Adds what a stored state has. What is here stays: this node read it in the log.</summary>
    /// <param name="stored">What is stored.</param>
    /// <param name="since">From when on nothing is missing in it; <see langword="null"/>: an earlier version stored it and does not say.</param>
    /// <param name="now">The time: what comes now is seen.</param>
    public void Load(IReadOnlyList<AnsweredRaise> stored, DateTimeOffset? since, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(stored);

        // Not earlier, whatever was here: nobody knows whether this node followed the partition all the time until that state was stored.
        Volatile.Write(ref _since, (since ?? now).UtcTicks);
        foreach (var answered in stored)
        {
            Add(answered);
        }
    }

    /// <summary>The alarm an operation raised or was counted in before.</summary>
    /// <param name="operation">The operation, which has the id of the alarm it asked for.</param>
    /// <returns>The alarm, or <see langword="null"/>.</returns>
    public AlarmId? Of(Guid operation) =>
        _known.Contains((operation, null)) ? AlarmId.From(operation)
        : _all.Find(a => a.Record is { } record && record == PartitionOperation.RecordId(operation, a.Alarm, 0)) is { } counted ? AlarmId.From(counted.Alarm)
        : null;

    private void MissingUntil(DateTimeOffset time)
    {
        if (time.UtcTicks > _since)
        {
            Volatile.Write(ref _since, time.UtcTicks);
        }
    }
}
