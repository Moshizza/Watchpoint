using Watchpoint.Federation.Contracts;
using Watchpoint.Federation.Internal.Links;
using Watchpoint.Federation.Protocol;

namespace Watchpoint.Federation.Internal.Session;

/// <summary>What two sites agree on before anything flows (spec FED §5).</summary>
internal static class Handshake
{
    /// <summary>The protocol version this release speaks. It is raised only for a change that an older site would get wrong; anything else is a feature.</summary>
    public const int Protocol = 1;

    /// <summary>The oldest version it still speaks: that of every release of the last three years.</summary>
    public const int OldestProtocol = 1;

    private const int MaxSites = 1_000;

    public static Hello Hello(LinkEntry entry, LocalSite site, IEnumerable<Guid> sites, IEnumerable<Position> positions, DateTimeOffset now)
    {
        var hello = new Hello
        {
            Protocol = Protocol,
            OldestProtocol = OldestProtocol,
            LinkId = entry.Link.Id.Value.ToString("D"),
            SiteId = site.Id.Value.ToString("D"),
            SiteName = site.Name,
            ProductVersion = site.Version,
            Role = RoleName(entry.Link.Role),
            Now = now.ToUnixTimeMilliseconds(),
        };
        if (entry.Link.Role == FederationRole.Child)
        {
            hello.Sites.AddRange(sites.Select(s => s.ToString("D")));
        }
        else
        {
            hello.Positions.AddRange(positions);
        }

        return hello;
    }

    /// <summary>Why a link cannot have a session now, or <see langword="null"/>.</summary>
    public static string? Refusal(FederationLink? link) => link?.Status switch
    {
        FederationLinkStatus.Paired => null,
        FederationLinkStatus.Suspended => FedErrors.LinkSuspendedCode,
        FederationLinkStatus.Unconfirmed => FedErrors.LinkUnconfirmedCode,
        _ => FedErrors.LinkRevokedCode,
    };

    /// <summary>Why this site does not go on with what the other one said, or <see langword="null"/>.</summary>
    public static string? Refusal(Hello peer, LinkEntry entry, LocalSite site)
    {
        if (!string.Equals(peer.LinkId, entry.Link.Id.Value.ToString("D"), StringComparison.Ordinal) || !string.Equals(peer.SiteId, entry.Link.Peer?.Site.Value.ToString("D"), StringComparison.Ordinal)
            || peer.Role != RoleName(entry.Link.Role == FederationRole.Child ? FederationRole.Central : FederationRole.Child))
        {
            return FedErrors.PeerMismatchCode;
        }

        // The newest version both speak; a site without any number is none this protocol was made for.
        if (peer.Protocol == 0 || Math.Min(peer.Protocol, Protocol) < Math.Max(peer.OldestProtocol, OldestProtocol))
        {
            return FedErrors.ProtocolUnsupportedCode;
        }

        return entry.Link.Role == FederationRole.Central ? SitesRefusal(peer.Sites, site, out _) : null;
    }

    /// <summary>Data of this site that came back to it over others would go round for ever (spec FED §4).</summary>
    public static string? SitesRefusal(IReadOnlyCollection<string> sites, LocalSite site, out HashSet<Guid> read)
    {
        read = [];
        if (sites.Count > MaxSites)
        {
            return FedErrors.ProtocolInvalidCode;
        }

        foreach (var text in sites)
        {
            if (!Guid.TryParse(text, out var id))
            {
                return FedErrors.ProtocolInvalidCode;
            }

            read.Add(id);
        }

        return read.Contains(site.Id.Value) ? FedErrors.LoopDetectedCode : null;
    }

    private static string RoleName(FederationRole role) => role == FederationRole.Child ? "child" : "central";
}
