using System.Collections.Concurrent;
using Watchpoint.Model.Contracts;
using Watchpoint.State.Contracts;

namespace Watchpoint.State.Internal;

/// <summary>
/// The overall-state counters per scope (spec STA §6.4): one <c>int[]</c> indexed by <see cref="OverallState"/> per
/// scope, mutated with <see cref="Interlocked"/> so no lock is needed even though many partitions update different
/// scopes concurrently. An array is never replaced once published: the consistency check corrects drift by adding
/// differences, so it never loses a concurrent update (STA-U-022, 023, 058…060).
/// </summary>
internal sealed class AggregateCounters : IAggregateReader
{
    private static readonly int _stateCount = Enum.GetValues<OverallState>().Length;
    private static readonly int[] _emptyCounts = new int[_stateCount];

    private readonly ConcurrentDictionary<AggregateScope, int[]> _counts = new();

    /// <summary>Creates the record of one partition's contribution to these counters.</summary>
    public PartitionAggregates CreatePartition() => new(this);

    /// <summary>Increments the counter of a scope and state by one.</summary>
    public void Increment(AggregateScope scope, OverallState state) => Mutate(scope, state, 1);

    /// <summary>Decrements the counter of a scope and state by one.</summary>
    public void Decrement(AggregateScope scope, OverallState state) => Mutate(scope, state, -1);

    /// <inheritdoc />
    public AggregateCounts Get(AggregateScope scope) => Build(_counts, scope);

    /// <inheritdoc />
    public IReadOnlyDictionary<AggregateScope, AggregateCounts> GetMany(IReadOnlyCollection<AggregateScope> scopes)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        var result = new Dictionary<AggregateScope, AggregateCounts>(scopes.Count);
        foreach (var scope in scopes)
        {
            result[scope] = Build(_counts, scope);
        }

        return result;
    }

    /// <summary>Gets the live array of a scope, creating it when the scope is new.</summary>
    public int[] CountsOf(AggregateScope scope) => _counts.GetOrAdd(scope, static _ => new int[_stateCount]);

    /// <summary>
    /// What must be added to the live counters to make them equal <paramref name="expected"/> (a missing scope counts
    /// as all-zero). Only meaningful while no partition changes the counters: the caller verifies that afterwards.
    /// </summary>
    public IReadOnlyList<(AggregateScope Scope, OverallState State, int Delta)> DifferenceTo(IReadOnlyDictionary<AggregateScope, int[]> expected)
    {
        var difference = new List<(AggregateScope, OverallState, int)>();
        foreach (var (scope, counts) in _counts)
        {
            var wanted = expected.GetValueOrDefault(scope, _emptyCounts);
            for (var i = 0; i < counts.Length; i++)
            {
                var delta = wanted[i] - Volatile.Read(ref counts[i]);
                if (delta != 0)
                {
                    difference.Add((scope, (OverallState)i, delta));
                }
            }
        }

        // A scope with contributions always has a live array: PartitionAggregates takes it from CountsOf.
        return difference;
    }

    /// <summary>Adds a correction computed by <see cref="DifferenceTo"/>.</summary>
    public void Add(IReadOnlyList<(AggregateScope Scope, OverallState State, int Delta)> difference)
    {
        foreach (var (scope, state, delta) in difference)
        {
            Mutate(scope, state, delta);
        }
    }

    private void Mutate(AggregateScope scope, OverallState state, int delta)
    {
        var counts = CountsOf(scope);
        Interlocked.Add(ref counts[(int)state], delta);
    }

    private static AggregateCounts Build(ConcurrentDictionary<AggregateScope, int[]> source, AggregateScope scope)
    {
        if (!source.TryGetValue(scope, out var counts))
        {
            return new AggregateCounts(0, _emptyByState);
        }

        var snapshot = (int[])counts.Clone();
        var byState = new Dictionary<OverallState, int>();
        var total = 0;
        for (var i = 0; i < snapshot.Length; i++)
        {
            total += snapshot[i];
            if (snapshot[i] != 0)
            {
                byState[(OverallState)i] = snapshot[i];
            }
        }

        return new AggregateCounts(total, byState);
    }

    private static readonly IReadOnlyDictionary<OverallState, int> _emptyByState = new Dictionary<OverallState, int>();
}
