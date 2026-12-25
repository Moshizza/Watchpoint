using Watchpoint.Kernel.Time;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Automations.Internal.Engine;

/// <summary>The time zone of the site, read when it is needed: the registry is loaded after the services are made, and the zone can change.</summary>
/// <param name="registry">The registry.</param>
internal sealed class SiteZone(IRegistryReader registry)
{
    private static readonly SiteTimeZone _utc = SiteTimeZone.FromIana("UTC").Value;
    private volatile Known? _known;

    /// <summary>Gets the time zone in force; UTC when the site has none that is known.</summary>
    public SiteTimeZone Now
    {
        get
        {
            var id = registry.Site.DefaultTimezone;
            if (_known is { } known && known.Id == id)
            {
                return known.Zone;
            }

            var zone = SiteTimeZone.FromIana(id).TryGetValue(out var found, out _) ? found : _utc;
            _known = new Known(id, zone);
            return zone;
        }
    }

    private sealed record Known(string Id, SiteTimeZone Zone);
}
