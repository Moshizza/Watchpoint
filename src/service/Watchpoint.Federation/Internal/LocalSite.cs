using Watchpoint.Kernel.Ids;

namespace Watchpoint.Federation.Internal;

/// <summary>What this site tells another one about itself.</summary>
/// <param name="read">Reads the id and the name as they are now.</param>
internal sealed class LocalSite(Func<(SiteId Id, string Name)> read)
{
    public SiteId Id => read().Id;

    public string Name => read().Name;
}
