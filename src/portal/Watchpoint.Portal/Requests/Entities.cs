using Watchpoint.Licensing.Format;

namespace Watchpoint.Portal.Requests;

internal enum RequestStatus
{
    Submitted,
    InReview,
    Approved,
    Issued,
    Rejected,
    NeedsCorrection,
}

internal static class RequestStates
{
    /// <summary>A request in one of these waits for the team or the signer.</summary>
    public static RequestStatus[] Waiting { get; } = [RequestStatus.Submitted, RequestStatus.InReview, RequestStatus.Approved];
}

/// <summary>A licence request that a site sent or a person uploaded.</summary>
internal sealed class LicenceRequest
{
    /// <summary>The id that the site gave it.</summary>
    public Guid Id { get; init; }

    public required string InstallationId { get; init; }

    public required RequestKind Kind { get; init; }

    /// <summary>The part of an order whose code came with it.</summary>
    public Guid? OrderSiteId { get; init; }

    /// <summary>What the site signed, byte for byte.</summary>
    public required string Document { get; init; }

    public required byte[] PublicKey { get; init; }

    /// <summary>Whether the key was not the registered one when the request came.</summary>
    public bool OtherKey { get; init; }

    public DateTimeOffset ReceivedAt { get; init; }

    /// <summary>Who uploaded the file; <see langword="null"/> when the site sent it.</summary>
    public Guid? UploadedBy { get; init; }

    /// <summary>Who of the team started it for a renewal, with what the site sent before; <see langword="null"/> when it came from the site.</summary>
    public Guid? StartedBy { get; init; }

    public RequestStatus Status { get; set; }

    /// <summary>Goes up with every change of the review.</summary>
    public int Revision { get; set; }

    public Guid? AssignedTo { get; set; }

    /// <summary>The first of the two people that a large licence needs.</summary>
    public Guid? FirstApprovedBy { get; set; }

    /// <summary>What kind of licence the reviewer chose; the second person must choose the same.</summary>
    public LicenceType LicenceType { get; set; }

    public DateTimeOffset? DecidedAt { get; set; }

    public Guid? DecidedBy { get; set; }

    /// <summary>What the site is told with <see cref="RequestStatus.Rejected"/> and <see cref="RequestStatus.NeedsCorrection"/>.</summary>
    public string? Message { get; set; }
}
