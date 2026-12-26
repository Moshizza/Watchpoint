namespace Watchpoint.Portal.Renewals;

/// <summary>An e-mail before the end of a licence that a person got: it goes out once for each step.</summary>
internal sealed class Reminder
{
    public required string LicenceId { get; init; }

    public required int Version { get; init; }

    /// <summary>90, 30 or 7 days before the end.</summary>
    public required int Days { get; init; }

    public required Guid UserId { get; init; }

    public DateTimeOffset SentAt { get; init; }
}
