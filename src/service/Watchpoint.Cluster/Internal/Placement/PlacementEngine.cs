using Watchpoint.Cluster.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Cluster.Internal.Placement;

/// <summary>Placement by constraints, then by load (spec CLU §9).</summary>
internal sealed class PlacementEngine : IPlacementEngine
{
    public static PlacementEngine Instance { get; } = new();

    public NodeId? ChooseOwner(PlacementConstraint constraint, PlacementContext context)
    {
        ArgumentNullException.ThrowIfNull(constraint);
        ArgumentNullException.ThrowIfNull(context);
        return LeastLoaded(Eligible(constraint, context.Nodes), context)?.Id;
    }

    public IReadOnlyList<PlacementMove> Rebalance(PlacementSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var context = new PlacementContext(snapshot.Nodes);
        if (context.Nodes.Any(n => n.Load.Backlog > snapshot.MaxBacklog))
        {
            return [];
        }

        var held = snapshot.Work.Where(w => context.Nodes.Any(n => n.Id == w.Owner)).OrderBy(w => w.Constraint.Key.Value, StringComparer.Ordinal).ToList();
        held.ForEach(w => context.Add(w.Owner, w.Weight));
        var eligible = held.ToDictionary(w => w.Constraint.Key, w => Eligible(w.Constraint, context.Nodes));
        var moves = new List<PlacementMove>();

        // Work that would run better elsewhere (its remote host is linked there, somebody pinned it, its package does not run here), whatever the load.
        foreach (var work in held.Where(w => w.Settled && !eligible[w.Constraint.Key].Exists(n => n.Id == w.Owner)).ToList())
        {
            if (moves.Count < snapshot.MaxMoves && LeastLoaded(eligible[work.Constraint.Key], context) is { } better)
            {
                Move(work, better.Id);
            }
        }

        while (moves.Count < snapshot.MaxMoves && Next() is { } next)
        {
            Move(next.Work, next.To);
        }

        return moves;

        // The heaviest work that a node far above the mean can give away and that leaves it at least as loaded as the node that gets it: one that would turn the
        // two around would come back at the next look.
        (PlacedWork Work, NodeId To)? Next()
        {
            var mean = context.Nodes.Count == 0 ? 0 : context.Nodes.Average(n => context.LoadOf(n.Id));
            foreach (var from in context.Nodes.Where(n => context.LoadOf(n.Id) > mean * (1 + snapshot.Threshold)).OrderByDescending(n => context.LoadOf(n.Id)).ThenBy(n => n.Id.Value))
            {
                foreach (var work in held.Where(w => w.Settled && w.Owner == from.Id).OrderByDescending(w => w.Weight))
                {
                    if (LeastLoaded(eligible[work.Constraint.Key], context) is { } to && to.Id != from.Id
                        && context.LoadOf(from.Id) - work.Weight >= context.LoadOf(to.Id) + work.Weight)
                    {
                        return (work, to.Id);
                    }
                }
            }

            return null;
        }

        void Move(PlacedWork work, NodeId to)
        {
            moves.Add(new PlacementMove(work.Constraint.Key, work.Owner, to));
            context.Add(work.Owner, -work.Weight);
            context.Add(to, work.Weight);
            held.Remove(work);
        }
    }

    /// <summary>The nodes that can take the work: with its role, narrowed by each wish that leaves at least one.</summary>
    private static List<NodeInfo> Eligible(PlacementConstraint constraint, IEnumerable<NodeInfo> all)
    {
        List<NodeInfo> nodes = [.. all.Where(n => n.Roles.Contains(constraint.RequiredRole))];

        // Each one narrows what the ones before left, unless nothing would be left.
        Narrow(n => n.Id != constraint.Avoid);
        Narrow(n => constraint.Platforms is null || n.Runtime.Length == 0 || constraint.Platforms.Contains(n.Runtime, StringComparer.Ordinal));
        Narrow(n => constraint.RemoteHost is not { } host || n.Hosts.Contains(host));
        Narrow(n => constraint.PinnedTo is null || constraint.PinnedTo.Contains(n.Id));
        return nodes;

        void Narrow(Predicate<NodeInfo> meets)
        {
            var left = nodes.FindAll(meets);
            if (left.Count > 0)
            {
                nodes = left;
            }
        }
    }

    private static NodeInfo? LeastLoaded(List<NodeInfo> nodes, PlacementContext context) =>
        nodes.Count == 0 ? null : nodes.MinBy(n => (Math.Round(context.LoadOf(n.Id), 9), n.Id.Value));
}
