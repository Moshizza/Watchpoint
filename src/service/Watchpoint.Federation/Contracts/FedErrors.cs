using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Federation.Contracts;

/// <summary>The errors of the federation (spec FED §11).</summary>
public static class FedErrors
{
    /// <summary>The code of <see cref="InvitationInvalid"/>.</summary>
    public const string InvitationInvalidCode = "fed.invitation.invalid";

    /// <summary>The code of <see cref="InvitationExpired"/>.</summary>
    public const string InvitationExpiredCode = "fed.invitation.expired";

    /// <summary>The code of <see cref="LoopDetected"/>.</summary>
    public const string LoopDetectedCode = "fed.loop.detected";

    /// <summary>The code of <see cref="LinkExists"/>.</summary>
    public const string LinkExistsCode = "fed.link.exists";

    /// <summary>The code of <see cref="RateLimited"/>.</summary>
    public const string RateLimitedCode = "fed.pairing.rate_limited";

    /// <summary>A cluster does not know by which addresses other sites reach its nodes.</summary>
    /// <returns>The error.</returns>
    public static Error AddressesRequired() => Error.Conflict("fed.addresses.required", ("setting", "Federation:PublicAddresses"));

    /// <summary>There is no such link.</summary>
    /// <param name="id">The link.</param>
    /// <returns>The error.</returns>
    public static Error LinkNotFound(FederationLinkId id) => Error.NotFound("fed.link.not_found", ("linkId", id.Value));

    /// <summary>The link does not allow this where it stands.</summary>
    /// <param name="status">Where it stands.</param>
    /// <returns>The error.</returns>
    public static Error LinkStatus(FederationLinkStatus status) =>
        Error.Conflict("fed.link.status", ("status", System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(status.ToString())));

    /// <summary>The two sites have a link already.</summary>
    /// <param name="site">The name of the other site.</param>
    /// <returns>The error.</returns>
    public static Error LinkExists(string site) => Error.Conflict(LinkExistsCode, ("site", site));

    /// <summary>The text is no invitation, or the invitation was used, replaced or taken back. Says no more, also to who should not have it.</summary>
    /// <returns>The error.</returns>
    public static Error InvitationInvalid() => Error.Create(ErrorKind.Validation, InvitationInvalidCode);

    /// <summary>The invitation is too old.</summary>
    /// <returns>The error.</returns>
    public static Error InvitationExpired() => Error.Create(ErrorKind.Validation, InvitationExpiredCode);

    /// <summary>No address of the invitation answers.</summary>
    /// <param name="addresses">The addresses that were tried.</param>
    /// <returns>The error.</returns>
    public static Error PairingUnreachable(IEnumerable<string> addresses) =>
        Error.Create(ErrorKind.Unavailable, "fed.pairing.unreachable", ("addresses", string.Join(", ", addresses)));

    /// <summary>Somebody else than the inviting site answers at the address. Nothing was sent to it.</summary>
    /// <param name="address">The address.</param>
    /// <returns>The error.</returns>
    public static Error PairingWrongSite(string address) => Error.Unprocessable("fed.pairing.wrong_site", ("address", address));

    /// <summary>Too many requests to pair from one address.</summary>
    /// <param name="retryAfterSeconds">When to try again.</param>
    /// <returns>The error.</returns>
    public static Error RateLimited(int retryAfterSeconds) =>
        Error.Create(ErrorKind.TooManyRequests, RateLimitedCode, ("retryAfterSeconds", retryAfterSeconds));

    /// <summary>The fingerprint the administrator confirmed is not the one of the other site.</summary>
    /// <returns>The error.</returns>
    public static Error FingerprintMismatch() => Error.Unprocessable("fed.fingerprint.mismatch");

    /// <summary>The licence does not allow a new link as central site.</summary>
    /// <returns>The error.</returns>
    public static Error CentralNotLicensed() => Error.Unprocessable("fed.licence.central_required");

    /// <summary>The link would lead back to this site.</summary>
    /// <returns>The error.</returns>
    public static Error LoopDetected() => Error.Unprocessable(LoopDetectedCode);
}
