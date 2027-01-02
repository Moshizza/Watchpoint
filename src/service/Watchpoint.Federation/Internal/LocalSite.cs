using Watchpoint.Kernel.Ids;

namespace Watchpoint.Federation.Internal;

/// <summary>What this site tells another one about itself.</summary>
/// <param name="read">Reads the id and the name as they are now.</param>
/// <param name="hasOtherNodes">Whether this site is a cluster of several nodes now.</param>
internal sealed class LocalSite(Func<(SiteId Id, string Name)> read, Func<bool> hasOtherNodes)
{
    public SiteId Id => read().Id;

    public string Name => read().Name;

    public bool HasOtherNodes => hasOtherNodes();
}
