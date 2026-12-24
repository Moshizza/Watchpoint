using Watchpoint.Api.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Model.Contracts;
using Watchpoint.State.Contracts;
using Watchpoint.State.Internal;

namespace Watchpoint.State.Live;

/// <summary>
/// The counts by state a user may see (spec STA §6.4, RGT §6): the ready counters for a scope whose devices are all
/// visible, else a count of its visible devices. A scope without a visible device counts nothing, like one that does not
/// exist. What is derived from a visible set is shared by the open views of that set and dropped with the last of them.
/// </summary>
public sealed class VisibleAggregates
{
    private static readonly int _stateCount = Enum.GetValues<OverallState>().Length;

    private readonly IScopeMembers _store;
    private readonly IStateChangeFeed _feed;
    private readonly Lock _lock = new();

    // Open sets by an order-independent hash of their devices.
    private readonly Dictionary<long, List<Set>> _sets = [];

    internal VisibleAggregates(IScopeMembers store, IStateChangeFeed feed)
    {
        _store = store;
        _feed = feed;
    }

    /// <summary>Gets the number of visible sets that open views hold.</summary>
    internal int OpenSets
    {
        get
        {
            lock (_lock)
            {
                return _sets.Values.Sum(s => s.Count);
            }
        }
    }

    /// <summary>A number that moves when devices join or leave scopes, also without a change of state.</summary>
    internal long MembershipStamp => _store.MembershipStamp;

    /// <summary>Counts once, without keeping anything.</summary>
    /// <param name="visible">What the user may see.</param>
    /// <param name="scopes">The scopes.</param>
    /// <returns>The counts, keyed by scope.</returns>
    public IReadOnlyDictionary<AggregateScope, AggregateCounts> GetMany(IVisibleScope visible, IReadOnlyCollection<AggregateScope> scopes)
    {
        ArgumentNullException.ThrowIfNull(visible);
        ArgumentNullException.ThrowIfNull(scopes);
        if (visible.IsEverything)
        {
            return _store.GetMany(scopes);
        }

        using var view = Open(visible.Devices);
        return view.Count(scopes, out _);
    }

    /// <summary>Opens a view of the counts of a set of visible devices, to be disposed when no longer shown.</summary>
    internal View Open(IReadOnlySet<DeviceId>? devices)
    {
        devices ??= new HashSet<DeviceId>();
        var hash = 0L;
        foreach (var id in devices)
        {
            hash = unchecked(hash + id.Value.GetHashCode());
        }

        lock (_lock)
        {
            if (!_sets.TryGetValue(hash, out var same))
            {
                _sets[hash] = same = [];
            }

            var set = same.Find(s => ReferenceEquals(s.Devices, devices) || s.Devices.SetEquals(devices));
            if (set is null)
            {
                same.Add(set = new Set(this, hash, devices));
            }

            set.Views++;
            return new View(set, devices);
        }
    }

    private void Close(Set set)
    {
        lock (_lock)
        {
            if (--set.Views == 0 && _sets.TryGetValue(set.Hash, out var same))
            {
                same.Remove(set);
                if (same.Count == 0)
                {
                    _sets.Remove(set.Hash);
                }
            }
        }
    }

    /// <summary>One subscriber's hold on a visible set.</summary>
    internal sealed class View(Set set, IReadOnlySet<DeviceId> source) : IDisposable
    {
        private Set? _set = set;

        /// <summary>Whether the view counts exactly this set (the same instance: a changed right gives a new one).</summary>
        public bool IsFor(IReadOnlySet<DeviceId>? devices) => ReferenceEquals(source, devices);

        /// <summary>Counts the scopes; <paramref name="partial"/> when one of them holds devices the set does not.</summary>
        public IReadOnlyDictionary<AggregateScope, AggregateCounts> Count(IReadOnlyCollection<AggregateScope> scopes, out bool partial) =>
            _set!.Count(scopes, out partial);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _set, null) is { } set)
            {
                set.Close();
            }
        }
    }

    /// <summary>A visible set: which of its devices each scope holds, and the counts last made of them.</summary>
    internal sealed class Set(VisibleAggregates owner, long hash, IReadOnlySet<DeviceId> devices)
    {
        private readonly Lock _lock = new();
        private readonly Dictionary<AggregateScope, (long Sequence, AggregateCounts Counts)> _counted = [];
        // The members of a scope are positions in _ids, so that one reading of each state serves every scope it is in.
        private Dictionary<AggregateScope, List<int>>? _members;
        private Guid[] _ids = [];
        private int[] _states = [];
        private long _read;
        private long _stamp;

        public long Hash { get; } = hash;

        public IReadOnlySet<DeviceId> Devices { get; } = devices;

        // Guarded by the owner's lock.
        public int Views { get; set; }

        public void Close() => owner.Close(this);

        public IReadOnlyDictionary<AggregateScope, AggregateCounts> Count(IReadOnlyCollection<AggregateScope> scopes, out bool partial)
        {
            partial = false;
            var result = new Dictionary<AggregateScope, AggregateCounts>(scopes.Count);
            lock (_lock)
            {
                var store = owner._store;
                var stamp = store.MembershipStamp;
                if (_members is null || stamp < 0 || stamp != _stamp)
                {
                    Index(stamp);
                }

                var ready = store.GetMany(scopes);
                // Unchanged since the index was built: a scope with as many visible devices as it has devices is all visible.
                var stable = stamp >= 0 && store.MembershipStamp == stamp;
                var sequence = owner._feed.LastSequence;
                foreach (var scope in scopes)
                {
                    var members = _members!.GetValueOrDefault(scope);
                    if (stable && ready[scope].Total == (members?.Count ?? 0))
                    {
                        result[scope] = ready[scope];
                        continue;
                    }

                    partial = true;
                    if (!_counted.TryGetValue(scope, out var counted) || counted.Sequence != sequence)
                    {
                        ReadStates(sequence);
                        _counted[scope] = counted = (sequence, CountOf(members));
                    }

                    result[scope] = counted.Counts;
                }
            }

            return result;
        }

        private void Index(long stamp)
        {
            var members = new Dictionary<AggregateScope, List<int>>();
            var ids = new List<Guid>(Devices.Count);
            foreach (var device in Devices)
            {
                if (!owner._store.TryGetScopes(device.Value, out var scopes))
                {
                    continue;
                }

                foreach (var scope in scopes)
                {
                    if (!members.TryGetValue(scope, out var list))
                    {
                        members[scope] = list = [];
                    }

                    list.Add(ids.Count);
                }

                ids.Add(device.Value);
            }

            _members = members;
            _ids = [.. ids];
            _states = new int[_ids.Length];
            _read = -1;
            _stamp = stamp;
            _counted.Clear();
        }

        // Once per change-feed sequence, however many scopes are counted at it.
        private void ReadStates(long sequence)
        {
            if (_read == sequence)
            {
                return;
            }

            for (var i = 0; i < _ids.Length; i++)
            {
                _states[i] = owner._store.TryGetState(_ids[i], out var state) ? (int)state : -1;
            }

            _read = sequence;
        }

        private AggregateCounts CountOf(List<int>? members)
        {
            Span<int> counts = stackalloc int[_stateCount];
            var total = 0;
            foreach (var i in members ?? [])
            {
                if (_states[i] >= 0)
                {
                    counts[_states[i]]++;
                    total++;
                }
            }

            var byState = new Dictionary<OverallState, int>();
            for (var state = 0; state < counts.Length; state++)
            {
                if (counts[state] > 0)
                {
                    byState[(OverallState)state] = counts[state];
                }
            }

            return new AggregateCounts(total, byState);
        }
    }
}
