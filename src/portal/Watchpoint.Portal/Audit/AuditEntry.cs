using System.Text.Json;
using Watchpoint.Portal.Storage;

namespace Watchpoint.Portal.Audit;

/// <summary>
/// One line of the portal's own audit (spec LPT §10): written in the transaction of the change it tells of, and never changed.
/// The portal's login may add and read lines, nothing else (<see cref="DatabaseSetup"/>).
/// </summary>
internal sealed class AuditEntry
{
    public long Id { get; init; }

    public DateTimeOffset At { get; init; }

    /// <summary>Who did it; <see langword="null"/> for the portal itself or somebody who is not signed in.</summary>
    public Guid? ActorId { get; init; }

    public required string Action { get; init; }

    public Guid? SubjectId { get; init; }

    public Guid? OrganisationId { get; init; }

    /// <summary>What changed, as JSON. No names, addresses, passwords or codes.</summary>
    public required string Details { get; init; }
}

internal static class Audit
{
    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);

    /// <summary>Adds a line; it is saved with the change, or not at all.</summary>
    public static void Record(this PortalDbContext db, DateTimeOffset at, Guid? actor, string action, Guid? subject, Guid? organisation = null, object? details = null) =>
        db.Audit.Add(new AuditEntry
        {
            At = at,
            ActorId = actor,
            Action = action,
            SubjectId = subject,
            OrganisationId = organisation,
            Details = JsonSerializer.Serialize(details ?? new { }, _json),
        });
}
