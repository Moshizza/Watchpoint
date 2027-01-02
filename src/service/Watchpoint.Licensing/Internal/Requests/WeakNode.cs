using Watchpoint.Licensing.Format;

namespace Watchpoint.Licensing.Internal.Requests;

/// <summary>A node that goes by its hardware parts and has fewer than five of them (spec LIC §5.2).</summary>
/// <param name="NodeId">The node.</param>
/// <param name="Missing">The parts it has not.</param>
internal sealed record WeakNode(string NodeId, IReadOnlyList<FootprintComponentKind> Missing)
{
    /// <summary>Those among some nodes; one with a key in its chip goes by the key.</summary>
    public static IReadOnlyList<WeakNode> Among(IEnumerable<NodeFootprint> nodes) =>
    [
        .. nodes.Where(n => n.ChipKey is null).Select(n => new WeakNode(n.NodeId, [.. FootprintComponent.All.Where(k => string.IsNullOrEmpty(n.Footprint.Get(k)))]))
            .Where(n => n.Missing.Count > 0).OrderBy(n => n.NodeId, StringComparer.Ordinal),
    ];

    /// <summary>Those in the text of a request.</summary>
    public static IReadOnlyList<WeakNode> In(string request) =>
        Among(LicenceRequestFile.Read(request).Nodes);
}
