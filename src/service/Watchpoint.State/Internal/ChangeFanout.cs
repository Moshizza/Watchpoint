using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Kernel.Ids;
using Watchpoint.Model.Contracts;
using Watchpoint.State.Contracts;

namespace Watchpoint.State.Internal;

/// <summary>
/// Non-blocking fan-out of state changes to registered listeners (spec STA §6.5), in the order of their sequence
/// (<see cref="LiveFanout{T}"/>). A listener's queue is bounded; when full the change is discarded for that listener and it is
/// marked <see cref="IStateChangeListener.Overflowed"/> instead of slowing down or dropping older changes for everyone else —
/// the writer (a partition worker) never waits on a listener.
/// </summary>
internal sealed class ChangeFanout(RecentChangesRing ring, ILogger<ChangeFanout> logger) : IStateChangeFeed
{
    private readonly LiveFanout<StateChange> _fanout = new(name => StateLog.ListenerOverflowed(logger, name));

    /// <inheritdoc />
    /// <remarks>
    /// Every change numbered before the registration is complete in the ring, every later one reaches the listener, so a
    /// resume from the ring (<see cref="GetChangesSince"/>) misses none. A change numbered just before may reach it as well:
    /// a subscription skips what its position already covers.
    /// </remarks>
    public IStateChangeListener Subscribe(string name, int capacity) => new Listener(_fanout.Subscribe(name, capacity));

    /// <inheritdoc />
    public IReadOnlyList<StateChange>? GetChangesSince(long sequence, int max) => ring.GetSince(sequence, max);

    /// <inheritdoc />
    public long LastSequence => ring.LastSequence;

    /// <summary>
    /// Numbers a change (<see cref="RecentChangesRing.Append"/>) and delivers it to every registered listener, in
    /// sequence order whichever partition worker produced it; never blocks on a listener. A client ignores a delta at or
    /// below the last sequence it applied (API §8.4), so a change overtaken by a later one would never be shown.
    /// </summary>
    /// <param name="entityId">The entity that changed.</param>
    /// <param name="changedProperties">The properties that changed.</param>
    /// <param name="healthChanged">Whether the health or the availability of the server changed.</param>
    /// <param name="newOverallState">The new overall state when it changed.</param>
    /// <param name="at">When the change was applied.</param>
    /// <param name="floor">The event log sequence of the record that produced the change, or 0.</param>
    public void Append(Guid entityId, IReadOnlyList<PropertyPath> changedProperties, bool healthChanged, OverallState? newOverallState, DateTimeOffset at, long floor = 0) =>
        _fanout.Append(
            (ring, entityId, changedProperties, healthChanged, newOverallState, at, floor),
            static c => c.ring.Append(c.entityId, c.changedProperties, c.healthChanged, c.newOverallState, c.at, c.floor));

    private sealed class Listener(LiveListener<StateChange> inner) : IStateChangeListener
    {
        public string Name => inner.Name;

        public ChannelReader<StateChange> Changes => inner.Changes;

        public bool Overflowed => inner.Overflowed;

        public void Dispose() => inner.Dispose();
    }
}
