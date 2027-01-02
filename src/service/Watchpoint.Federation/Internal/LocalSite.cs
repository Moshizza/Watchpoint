using Watchpoint.Kernel.Ids;

namespace Watchpoint.Federation.Internal;

/// <summary>What this site tells another one about itself.</summary>
/// <param name="read">Reads the id and the name as they are now.</param>
/// <param name="hasOtherNodes">Whether this site is a cluster of several nodes now.</param>
/// <param name="node">The name of this node.</param>
/// <param name="version">The product version of this node.</param>
internal sealed class LocalSite(Func<(SiteId Id, string Name)> read, Func<bool> hasOtherNodes, string node, string version)
{
    public SiteId Id => read().Id;

    public string Name => read().Name;

    public string Node => node;

    public string Version => version;

    public bool HasOtherNodes => hasOtherNodes();
}
