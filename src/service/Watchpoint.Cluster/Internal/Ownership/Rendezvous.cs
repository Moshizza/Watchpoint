using System.Text;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Cluster.Internal.Ownership;

/// <summary>
/// Rendezvous (highest random weight) hashing: the preferred owner of a lease among the eligible nodes, the same on
/// every node, and a node joining or leaving moves only the leases it wins or held. Placement by load and pins is
/// T9.03 (spec CLU §9); this only decides who acquires a free lease first.
/// </summary>
internal static class Rendezvous
{
    /// <summary>Returns the preferred node for a key.</summary>
    /// <param name="key">The lease key.</param>
    /// <param name="candidates">The eligible nodes.</param>
    /// <returns>The preferred node, or <see langword="null"/> without candidates.</returns>
    public static NodeId? Preferred(string key, IEnumerable<NodeId> candidates)
    {
        NodeId? best = null;
        var bestScore = 0UL;
        foreach (var node in candidates)
        {
            var score = Score(key, node);
            if (best is null || score > bestScore || (score == bestScore && node.Value.CompareTo(best.Value.Value) > 0))
            {
                best = node;
                bestScore = score;
            }
        }

        return best;
    }

    /// <summary>The FNV-1a 64-bit hash of the key and the node id, finished with a 64-bit mix.</summary>
    internal static ulong Score(string key, NodeId node)
    {
        var hash = 14695981039346656037UL;
        foreach (var b in Encoding.UTF8.GetBytes(key))
        {
            hash = (hash ^ b) * 1099511628211UL;
        }

        Span<byte> id = stackalloc byte[16];
        node.Value.TryWriteBytes(id);
        foreach (var b in id)
        {
            hash = (hash ^ b) * 1099511628211UL;
        }

        hash ^= hash >> 33;
        hash *= 0xff51afd7ed558ccdUL;
        hash ^= hash >> 33;
        hash *= 0xc4ceb9fe1a85ec53UL;
        hash ^= hash >> 33;
        return hash;
    }
}
