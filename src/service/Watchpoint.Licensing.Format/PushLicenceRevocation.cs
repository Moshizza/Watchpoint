namespace Watchpoint.Licensing.Format;

/// <summary>
/// What the licensing portal tells the push relay when a licence was taken back (spec PSH §3.9). The request is signed like one of a site
/// (<see cref="PushRelaySignature"/>), with the portal's key for registrations and the id of this key as the sender.
/// </summary>
/// <param name="LicenceId">The number of the licence.</param>
/// <param name="RevokedAt">When it was taken back. A registration code that is newer belongs to a licence that came after it.</param>
public sealed record PushLicenceRevocation(string LicenceId, DateTimeOffset RevokedAt)
{
    /// <summary>Where the relay takes it.</summary>
    public const string Path = "/v1/licences/revoked";
}
