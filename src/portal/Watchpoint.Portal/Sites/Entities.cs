using Watchpoint.Licensing.Format;

namespace Watchpoint.Portal.Sites;

/// <summary>A site's installation, known from its first request that was accepted.</summary>
internal sealed class Installation
{
    /// <summary>The id that the site gave itself; everything it sends is signed, so it is only a name.</summary>
    public required string Id { get; init; }

    public Guid CustomerId { get; init; }

    /// <summary>The site's name and country as its last request said.</summary>
    public required string Name { get; set; }

    public string? Country { get; set; }

    /// <summary>The version of the product that the last request came from.</summary>
    public required string WatchpointVersion { get; set; }

    /// <summary>The key of the first request. Another one takes its place only when a person approved it (§6.3).</summary>
    public required byte[] PublicKey { get; set; }

    public DateTimeOffset FirstSeenAt { get; init; }

    public DateTimeOffset? LastCheckInAt { get; set; }

    /// <summary>What the site wrote as the time of its last check-in: the next one must be later.</summary>
    public DateTimeOffset? LastSentAt { get; set; }

    /// <summary>When a person decided that the installation runs twice: from then on the site is told so.</summary>
    public DateTimeOffset? DuplicateSince { get; set; }
}

/// <summary>Why a person should look at an installation.</summary>
internal enum FlagKind
{
    /// <summary>A request came with another key: a new installation of the same site, or a copy.</summary>
    RequestWithOtherKey,

    /// <summary>A check-in came with another key.</summary>
    CheckInWithOtherKey,

    /// <summary>The same licence checks in more often than one site does.</summary>
    CheckInsTooOften,
}

/// <summary>A sign that something may be wrong. It changes no answer by itself: a person looks at the reason and decides.</summary>
internal sealed class SiteFlag
{
    public Guid Id { get; init; }

    public required string InstallationId { get; init; }

    public required FlagKind Kind { get; init; }

    /// <summary>The reason in detail, as JSON.</summary>
    public required string Details { get; init; }

    public DateTimeOffset RaisedAt { get; init; }

    public DateTimeOffset? ClosedAt { get; set; }

    public Guid? ClosedBy { get; set; }

    /// <summary>What the person who closed it found.</summary>
    public string? Remark { get; set; }
}

/// <summary>A licence that was issued to an installation (§7).</summary>
internal sealed class IssuedLicence
{
    public required string LicenceId { get; init; }

    public required int Version { get; init; }

    public required string InstallationId { get; init; }

    public Guid RequestId { get; init; }

    /// <summary>What reminders and reports ask for, as it is in the licence.</summary>
    public required string Edition { get; init; }

    public required LicenceModelKind Model { get; init; }

    /// <summary>The last day of the support (perpetual) or of the licence (the others), in UTC.</summary>
    public required DateOnly Until { get; init; }

    /// <summary>The text of the <c>.wplic</c>.</summary>
    public required string Document { get; init; }

    public DateTimeOffset IssuedAt { get; init; }

    public DateTimeOffset? RevokedAt { get; set; }

    /// <summary>When the push relay heard that it was taken back.</summary>
    public DateTimeOffset? RelayToldAt { get; set; }
}
