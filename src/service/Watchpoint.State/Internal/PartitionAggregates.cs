using Watchpoint.Model.Contracts;
using Watchpoint.State.Contracts;

namespace Watchpoint.State.Internal;

/// <summary>
/// What one partition has added to the <see cref="AggregateCounters"/> (spec STA §6.4). Owned by the partition worker
/// like the entities themselves, so the consistency check can verify a partition on its worker without looking at the
/// shared counters, which other partitions keep changing. Every member except <see cref="Version"/> must run on that
/// worker (or while no worker runs).
/// </summary>
internal sealed class PartitionAggregates(AggregateCounters shared)
{
    private static readonly int _stateCount = Enum.GetValues<OverallState>().Length;

    // The live array of the scope is kept with the partition's own counts: one lookup per change.
    private readonly Dictionary<AggregateScope, (int[] Shared, int[] Own)> _scopes = [];
    private long _version;

    /// <summary>
    /// Gets the number of changes made so far, readable from any thread. It moves before the shared counters do.
    /// </summary>
    public long Version => Volatile.Read(ref _version);

    /// <summary>Adds <paramref name="delta"/> to the counter of a scope and state.</summary>
    public void Add(AggregateScope scope, OverallState state, int delta)
    {
        var counts = Changing(scope);
        counts.Own[(int)state] += delta;
        Interlocked.Add(ref counts.Shared[(int)state], delta);
    }

    /// <summary>Moves one entity of a scope from a state to another, with a single lookup.</summary>
    public void Move(AggregateScope scope, OverallState from, OverallState to)
    {
        var counts = Changing(scope);
        counts.Own[(int)from]--;
        counts.Own[(int)to]++;
        Interlocked.Decrement(ref counts.Shared[(int)from]);
        Interlocked.Increment(ref counts.Shared[(int)to]);
    }

    // The counts of a scope that is about to change: the version moves first.
    private (int[] Shared, int[] Own) Changing(AggregateScope scope)
    {
        if (!_scopes.TryGetValue(scope, out var counts))
        {
            _scopes[scope] = counts = (shared.CountsOf(scope), new int[_stateCount]);
        }

        Volatile.Write(ref _version, _version + 1);
        return counts;
    }

    /// <summary>
    /// Makes the partition's contribution equal to <paramref name="expected"/>, recomputed from its entities.
    /// </summary>
    /// <returns><see langword="true"/> when they differed.</returns>
    public bool Reconcile(IReadOnlyDictionary<AggregateScope, int[]> expected)
    {
        var difference = new List<(AggregateScope Scope, OverallState State, int Delta)>();
        foreach (var (scope, wanted) in expected)
        {
            var own = _scopes.TryGetValue(scope, out var counts) ? counts.Own : null;
            for (var i = 0; i < wanted.Length; i++)
            {
                var delta = wanted[i] - (own?[i] ?? 0);
                if (delta != 0)
                {
                    difference.Add((scope, (OverallState)i, delta));
                }
            }
        }

        foreach (var (scope, counts) in _scopes)
        {
            if (expected.ContainsKey(scope))
            {
                continue;
            }

            for (var i = 0; i < counts.Own.Length; i++)
            {
                if (counts.Own[i] != 0)
                {
                    difference.Add((scope, (OverallState)i, -counts.Own[i]));
                }
            }
        }

        foreach (var (scope, state, delta) in difference)
        {
            Add(scope, state, delta);
        }

        return difference.Count > 0;
    }

    /// <summary>Adds the partition's contribution to <paramref name="total"/>.</summary>
    public void AddTo(Dictionary<AggregateScope, int[]> total)
    {
        foreach (var (scope, counts) in _scopes)
        {
            if (!total.TryGetValue(scope, out var sum))
            {
                total[scope] = sum = new int[_stateCount];
            }

            for (var i = 0; i < sum.Length; i++)
            {
                sum[i] += counts.Own[i];
            }
        }
    }
}
