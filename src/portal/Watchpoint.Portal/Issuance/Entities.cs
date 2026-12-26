namespace Watchpoint.Portal.Issuance;

/// <summary>
/// The licence of an approved request before and after it is signed. What the signer gets is kept word for word: when its answer was lost,
/// the same content goes there again, and one number never has two contents.
/// </summary>
internal sealed class LicenceDraft
{
    public Guid RequestId { get; init; }

    public required string InstallationId { get; init; }

    public required string LicenceId { get; init; }

    public required int Version { get; set; }

    /// <summary>The payload as canonical JSON.</summary>
    public required string Payload { get; set; }
}
