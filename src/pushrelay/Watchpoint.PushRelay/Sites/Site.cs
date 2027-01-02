namespace Watchpoint.PushRelay.Sites;

/// <summary>An installation that registered. No name and no address of it is known here.</summary>
internal sealed class Site
{
    /// <summary>Made by the relay; the site keeps it also when it registers again.</summary>
    public Guid Id { get; init; }

    public required string InstallationId { get; init; }

    public required string LicenceId { get; set; }

    /// <summary>The key with which the site signs, from its last code.</summary>
    public required byte[] PublicKey { get; set; }

    /// <summary>When the portal made the last code that was used: an older one counts no more.</summary>
    public DateTimeOffset CodeIssuedAt { get; set; }

    /// <summary>When the staff switched the site off: then nothing of it is taken.</summary>
    public DateTimeOffset? DisabledAt { get; set; }

    /// <summary>When its licence was taken back. A code for a later licence ends that.</summary>
    public DateTimeOffset? RevokedAt { get; set; }

    public DateTimeOffset RegisteredAt { get; init; }
}
