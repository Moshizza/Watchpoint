using Watchpoint.Api.Contracts.Live;
using Watchpoint.Health.Contracts;
using Watchpoint.Kernel.Text;

namespace Watchpoint.Health.Internal.Api;

/// <summary>
/// A change of the cluster snapshot (live topic <c>health</c>, spec HLT §9): the banner, nodes and recommendations as
/// they are now, the items whose status, metrics or message changed and the items that went away.
/// </summary>
/// <param name="At">When.</param>
/// <param name="Overall">The overall status.</param>
/// <param name="Nodes">The nodes.</param>
/// <param name="Changed">The new or changed items.</param>
/// <param name="Removed">The ids of the items that went away.</param>
/// <param name="Recommendations">The recommendations.</param>
internal sealed record HealthDelta(
    DateTimeOffset At,
    HealthStatus Overall,
    IReadOnlyList<NodeHealth> Nodes,
    IReadOnlyList<HealthItem> Changed,
    IReadOnlyList<string> Removed,
    IReadOnlyList<Recommendation> Recommendations) : ILiveDeltaItem
{
    /// <summary>Folds a later delta into this one, for a client that has not read this one yet.</summary>
    /// <param name="later">The later delta.</param>
    /// <returns>The combined delta.</returns>
    public object Merge(object later)
    {
        if (later is not HealthDelta next)
        {
            return later;
        }

        var changed = Changed.Where(i => !next.Removed.Contains(i.Id) && !next.Changed.Any(n => n.Id == i.Id)).Concat(next.Changed).ToList();
        var removed = Removed.Where(id => !next.Changed.Any(n => n.Id == id)).Union(next.Removed).ToList();
        return next with { Changed = changed, Removed = removed };
    }
}

/// <summary>Publishes the cluster snapshot every <see cref="Interval"/> as deltas to the <c>health</c> subscribers.</summary>
internal sealed class HealthLiveState
{
    /// <summary>How often the snapshot is published.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    private readonly Lock _lock = new();
    private readonly List<Action<long, HealthDelta>> _observers = [];
    private HealthSnapshot? _snapshot;
    private long _sequence;

    /// <summary>The latest snapshot and its sequence.</summary>
    /// <returns>The snapshot, or null before the first publication.</returns>
    public (long Sequence, HealthSnapshot? Snapshot) Current()
    {
        lock (_lock)
        {
            return (_sequence, _snapshot);
        }
    }

    /// <summary>Publishes a new snapshot; nothing is sent when nothing changed.</summary>
    /// <param name="snapshot">The snapshot.</param>
    /// <returns>The delta sent, or null.</returns>
    public HealthDelta? Publish(HealthSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        HealthDelta delta;
        long sequence;
        Action<long, HealthDelta>[] observers;
        lock (_lock)
        {
            var previous = _snapshot;
            _snapshot = snapshot;
            delta = Diff(previous, snapshot);
            if (previous is not null && delta.Changed.Count == 0 && delta.Removed.Count == 0 && previous.Overall == snapshot.Overall
                && previous.Nodes.SequenceEqual(snapshot.Nodes, NodeComparer.Instance) && SameRecommendations(previous.Recommendations, snapshot.Recommendations))
            {
                return null;
            }

            sequence = ++_sequence;
            observers = [.. _observers];
        }

        foreach (var observer in observers)
        {
            observer(sequence, delta);
        }

        return delta;
    }

    /// <summary>Adds an observer of the deltas.</summary>
    /// <param name="observer">The observer.</param>
    /// <returns>Disposing it stops the observation.</returns>
    public IDisposable Observe(Action<long, HealthDelta> observer)
    {
        lock (_lock)
        {
            _observers.Add(observer);
        }

        return new Observation(() =>
        {
            lock (_lock)
            {
                _observers.Remove(observer);
            }
        });
    }

    internal static HealthDelta Diff(HealthSnapshot? previous, HealthSnapshot current)
    {
        var before = previous?.Items.ToDictionary(i => i.Id, StringComparer.Ordinal) ?? [];
        var changed = current.Items.Where(i => !before.TryGetValue(i.Id, out var old) || !Same(old, i)).ToList();
        var ids = current.Items.Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        var removed = before.Keys.Where(id => !ids.Contains(id)).ToList();
        return new HealthDelta(current.At, current.Overall, current.Nodes, changed, removed, current.Recommendations);
    }

    // Collectors build new records every cycle: compare the content, not the references.
    private static bool Same(HealthItem a, HealthItem b) =>
        a.Status == b.Status && a.Category == b.Category && a.HelpKey == b.HelpKey && Same(a.Label, b.Label) && Same(a.Message, b.Message)
        && a.Metrics.SequenceEqual(b.Metrics);

    private static bool Same(Message? a, Message? b) =>
        a is null || b is null ? a is null && b is null : a.Key == b.Key && a.Args.Count == b.Args.Count
            && a.Args.All(p => b.Args.TryGetValue(p.Key, out var v) && Equals(p.Value, v));

    private static bool SameRecommendations(IReadOnlyList<Recommendation> a, IReadOnlyList<Recommendation> b) =>
        a.Count == b.Count && a.Zip(b).All(p => p.First.Rule == p.Second.Rule && p.First.Severity == p.Second.Severity && Same(p.First.Action, p.Second.Action));

    private sealed class NodeComparer : IEqualityComparer<NodeHealth>
    {
        public static NodeComparer Instance { get; } = new();

        public bool Equals(NodeHealth? x, NodeHealth? y) =>
            x is not null && y is not null && x.NodeId == y.NodeId && x.Name == y.Name && x.Status == y.Status && x.Roles.SequenceEqual(y.Roles);

        public int GetHashCode(NodeHealth obj) => obj.NodeId.GetHashCode();
    }

    private sealed class Observation(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }
}
