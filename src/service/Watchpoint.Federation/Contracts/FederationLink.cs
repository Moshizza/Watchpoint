using Watchpoint.Kernel.Ids;

namespace Watchpoint.Federation.Contracts;

/// <summary>What a site is on a link (spec FED §4).</summary>
public enum FederationRole
{
    /// <summary>Sends its data and executes requests, within what it allows.</summary>
    Child,

    /// <summary>Receives the data and sends requests.</summary>
    Central,
}

/// <summary>Where a link stands, as people decided it (spec FED §4). Whether the line is up is another question.</summary>
public enum FederationLinkStatus
{
    /// <summary>This site made an invitation that the other site has not used yet.</summary>
    Invited,

    /// <summary>The other site used the invitation of this one; an administrator here has to confirm who it is. Nothing flows.</summary>
    Unconfirmed,

    /// <summary>Both sites trust each other.</summary>
    Paired,

    /// <summary>Switched off here for a while.</summary>
    Suspended,

    /// <summary>Ended for good: the other site is not trusted any more. Only a new pairing connects the two again.</summary>
    Revoked,
}

/// <summary>A link to another site (spec FED §4).</summary>
/// <param name="Id">The link; the same id on both sites.</param>
/// <param name="Name">Its name on this site.</param>
/// <param name="Role">What this site is on the link.</param>
/// <param name="Status">Where it stands.</param>
/// <param name="Dials">Whether this site opens the connection; otherwise it listens.</param>
/// <param name="Addresses">Where the other site listens when this one dials; else the addresses given in the invitation.</param>
/// <param name="Peer">The other site; <see langword="null"/> before it used the invitation.</param>
/// <param name="Identity">On the child: the identity whose rights limit what the central site sees and does; <see langword="null"/> before it is confirmed, and on the central.</param>
/// <param name="InvitationExpiresAt">When an unused invitation ends.</param>
/// <param name="CreatedAt">When it was created.</param>
/// <param name="PairedAt">When the two sites were paired.</param>
/// <param name="RevokedAt">When it was revoked.</param>
/// <param name="Version">The version, for <c>If-Match</c>.</param>
public sealed record FederationLink(
    FederationLinkId Id,
    string Name,
    FederationRole Role,
    FederationLinkStatus Status,
    bool Dials,
    IReadOnlyList<string> Addresses,
    FederationPeer? Peer,
    UserId? Identity,
    DateTimeOffset? InvitationExpiresAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset? PairedAt,
    DateTimeOffset? RevokedAt,
    long Version)
{
    /// <summary>Gets what this site sends as the child; <see langword="null"/> until somebody chose it, and nothing is sent until then.</summary>
    public FederationFilter? Filter { get; init; }
}

/// <summary>The site at the other end of a link.</summary>
/// <param name="Site">Its site id.</param>
/// <param name="Name">The name it gave.</param>
/// <param name="CaFingerprint">The SHA-256 of its site CA (upper-case hex): what this site trusts, and what people compare.</param>
public sealed record FederationPeer(SiteId Site, string Name, string CaFingerprint);

/// <summary>The links of this site.</summary>
public interface IFederationLinks
{
    /// <summary>Gets every link, in the order of creation.</summary>
    IReadOnlyList<FederationLink> All { get; }

    /// <summary>Raised when a link changed, here or on another node.</summary>
    event Action? Changed;
}

/// <summary>How the connection of a link stands.</summary>
/// <param name="Link">The link.</param>
/// <param name="Connected">Whether the two sites are connected.</param>
/// <param name="Since">Since when.</param>
/// <param name="Reason">The error code of why they are not (spec FED §11), or <see langword="null"/>.</param>
/// <param name="Node">The node that has the connection, or tried last.</param>
/// <param name="PeerVersion">The product version of the other site, as last seen.</param>
/// <param name="ClockDifference">How far the clock of the other site is ahead of this one, as last measured.</param>
/// <param name="OpenErasures">On the child: how many erases the central has not confirmed yet (spec FED §7).</param>
public sealed record FederationConnection(
    FederationLinkId Link, bool Connected, DateTimeOffset Since, string? Reason, string Node, string? PeerVersion, TimeSpan? ClockDifference, int OpenErasures = 0);

/// <summary>The connections of the links, whichever node has them.</summary>
public interface IFederationConnections
{
    /// <summary>Reads them from the database. A link that was never tried has none.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The connections.</returns>
    Task<IReadOnlyList<FederationConnection>> ReadAsync(CancellationToken ct);
}

/// <summary>The licence gate of the federation (LIC, option <c>opt.federation.central</c>); the host implements it.</summary>
public interface IFederationLicence
{
    /// <summary>Gets whether this site may become the central site of a new link. Links that exist go on without it.</summary>
    bool AllowsCentral { get; }
}
