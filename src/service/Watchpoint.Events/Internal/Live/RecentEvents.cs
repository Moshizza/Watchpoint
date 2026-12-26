using Watchpoint.History.Contracts;
using Watchpoint.Pipeline.Contracts;
using JournalEvent = Watchpoint.Events.Contracts.JournalEvent;

namespace Watchpoint.Events.Internal.Live;

/// <summary>
/// The events of the last minutes, as this node heard them (spec EVT §8). The history writes an event a moment after the node has published it, and later when its
/// writer moves to another node: a client that subscribes in between finds it here.
/// </summary>
internal sealed class RecentEvents(TimeProvider time)
{
    /// <summary>How many are kept.</summary>
    internal const int Capacity = 5_000;

    /// <summary>How long they are kept.</summary>
    internal static readonly TimeSpan Age = TimeSpan.FromMinutes(10);

    private readonly Lock _gate = new();
    private readonly Queue<(JournalEvent Event, long At)> _events = new();
    private readonly HashSet<Guid> _ids = [];

    /// <summary>Returns whether the history has records of a kind among its events; alarms and commands have a history of their own.</summary>
    /// <param name="kind">The kind of the record.</param>
    /// <returns><see langword="true"/> for events, system events and notes.</returns>
    public static bool IsStored(string kind) => kind is RecordKinds.Event or HistoryRecordKinds.SysEvent or HistoryRecordKinds.OperatorNote;

    /// <summary>Remembers an event; one that is there already stays as it is.</summary>
    /// <param name="e">The event.</param>
    public void Add(JournalEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (e.Category is EventCategory.Alarm or EventCategory.Command)
        {
            return;
        }

        var now = time.GetTimestamp();
        lock (_gate)
        {
            while (_events.TryPeek(out var oldest) && (_events.Count >= Capacity || time.GetElapsedTime(oldest.At, now) > Age))
            {
                _ids.Remove(_events.Dequeue().Event.Id);
            }

            if (_ids.Add(e.Id))
            {
                _events.Enqueue((e, now));
            }
        }
    }

    /// <summary>Gets the events that are not older than <see cref="Age"/>.</summary>
    /// <returns>The events, oldest first as they were heard.</returns>
    public IReadOnlyList<JournalEvent> All()
    {
        var now = time.GetTimestamp();
        lock (_gate)
        {
            return [.. _events.Where(e => time.GetElapsedTime(e.At, now) <= Age).Select(e => e.Event)];
        }
    }
}
