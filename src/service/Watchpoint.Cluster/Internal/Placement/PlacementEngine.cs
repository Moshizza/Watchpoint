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
        List<NodeInfo> nodes = [.. context.Nodes.Where(n => n.Roles.Contains(constraint.RequiredRole))];

        // Each one narrows what the ones before left, unless nothing would be left.
        Narrow(n => n.Id != constraint.Avoid);
        Narrow(n => constraint.Platforms is null || n.Runtime.Length == 0 || constraint.Platforms.Contains(n.Runtime, StringComparer.Ordinal));
        Narrow(n => constraint.RemoteHost is not { } host || n.Hosts.Contains(host));
        Narrow(n => constraint.PinnedTo is null || constraint.PinnedTo.Contains(n.Id));
        return nodes.Count == 0 ? null : nodes.MinBy(n => (Math.Round(context.LoadOf(n.Id), 9), n.Id.Value))!.Id;

        void Narrow(Predicate<NodeInfo> meets)
        {
            var left = nodes.FindAll(meets);
            if (left.Count > 0)
            {
                nodes = left;
            }
        }
    }
}
