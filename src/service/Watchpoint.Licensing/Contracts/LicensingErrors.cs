namespace Watchpoint.Licensing.Contracts;

/// <summary>Error codes the licensing module returns (spec LIC §12), for the parts implemented by T7.01.</summary>
public static class LicensingErrors
{
    /// <summary>The licence's signature does not verify, or the document is malformed.</summary>
    public const string InvalidSignature = "licensing.licence.invalid_signature";

    /// <summary>The signing key id is not trusted, or not valid at the licence's <c>issuedAt</c>.</summary>
    public const string UnknownKey = "licensing.licence.unknown_key";

    /// <summary>The licence document's <c>format</c> major version is not supported.</summary>
    public const string FormatUnsupported = "licensing.licence.format_unsupported";

    /// <summary>No licensed node matched the local node's footprint closely enough (args: <c>node</c>, <c>matched</c>).</summary>
    public const string FootprintMismatch = "licensing.licence.footprint_mismatch";

    /// <summary>The local node has the licensed parts, but not the key in its security chip that the licence names (args: <c>node</c>).</summary>
    public const string ChipKeyMismatch = "licensing.licence.chip_key_mismatch";

    /// <summary>An online-validated licence's <c>site.installationId</c> does not match this installation.</summary>
    public const string InstallationMismatch = "licensing.licence.installation_mismatch";

    /// <summary>The licence's term, trial or demo period has ended.</summary>
    public const string Expired = "licensing.licence.expired";

    /// <summary>A quota is exceeded (args: <c>quota</c>, <c>used</c>, <c>projected</c>, <c>limit</c>).</summary>
    public const string QuotaExceeded = "licensing.quota.exceeded";

    /// <summary>A container has no mounted host-id file; only online-validated licences work there.</summary>
    public const string ContainerWithoutHostId = "licensing.footprint.container_without_hostid";

    /// <summary>A later version of the same licence was accepted before (args: <c>version</c>).</summary>
    public const string Superseded = "licensing.licence.superseded";

    /// <summary>A licence that was accepted before, and issued later, replaces this one (args: <c>by</c>, its id).</summary>
    public const string Replaced = "licensing.licence.replaced";

    /// <summary>The site is restricted: nothing new until a valid licence is imported.</summary>
    public const string Restricted = "licensing.restricted.connection";

    /// <summary>The licence does not include the feature (args: <c>feature</c>).</summary>
    public const string FeatureMissing = "licensing.feature.missing";

    /// <summary>Every seat of the client kind is taken (args: <c>kind</c>, <c>since</c>).</summary>
    public const string SeatsExhausted = "licensing.seats.exhausted";

    /// <summary>The licence has no room for one more user of the mobile app.</summary>
    public const string MobileUsersExhausted = "licensing.mobile_users.exhausted";

    /// <summary>Another licence was imported at the same moment.</summary>
    public const string ImportConflict = "licensing.licence.import_conflict";

    /// <summary>A field of a licence request is too long or not of its form (arg <c>field</c>).</summary>
    public const string RequestInvalid = "licensing.request.invalid";

    /// <summary>There is no such licence request.</summary>
    public const string RequestNotFound = "licensing.request.not_found";

    /// <summary>A member of the cluster has not said what its hardware is yet (arg <c>nodes</c>).</summary>
    public const string RequestNodeUnknown = "licensing.request.node_unknown";

    /// <summary>The secrets vault does not give the installation key.</summary>
    public const string RequestKeyUnavailable = "licensing.request.key_unavailable";

    /// <summary>No licensing portal is configured; requests go by file.</summary>
    public const string PortalNotConfigured = "licensing.portal.not_configured";

    /// <summary>The licensing portal did not answer.</summary>
    public const string PortalUnreachable = "licensing.portal.unreachable";

    /// <summary>The portal refused the request (arg <c>status</c>).</summary>
    public const string RequestRejected = "licensing.request.rejected";

    /// <summary>What is to be sent is not what was previewed.</summary>
    public const string RequestChanged = "licensing.request.changed";

    /// <summary>A setting of the warnings is not allowed (the field says which).</summary>
    public const string WarningsInvalid = "licensing.warnings.invalid";

    /// <summary>A test of the warnings was sent less than a minute ago.</summary>
    public const string WarningsTestTooSoon = "licensing.warnings.test_too_soon";

    /// <summary>The request was already sent or answered.</summary>
    public const string RequestNotOpen = "licensing.request.not_open";
}
