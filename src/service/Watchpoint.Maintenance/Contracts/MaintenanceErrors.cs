using Watchpoint.Kernel.Results;

namespace Watchpoint.Maintenance.Contracts;

/// <summary>Error factories for the maintenance module (spec MNT §9).</summary>
public static class MaintenanceErrors
{
    /// <summary>A session or sign-in was refused because maintenance is active over its scope.</summary>
    /// <param name="startedBy">The display name of who started the active period.</param>
    /// <param name="reason">The active period's reason.</param>
    /// <param name="expectedEnd">The active period's expected end.</param>
    public static Error Active(string startedBy, string reason, DateTimeOffset expectedEnd) =>
        Error.Forbidden("maintenance.active", ("startedBy", startedBy), ("reason", reason), ("expectedEnd", expectedEnd));

    /// <summary>A period was requested over a scope that already has an active period.</summary>
    public static Error AlreadyActive() => Error.Conflict("maintenance.already_active");

    /// <summary>The requested expected end is outside <c>(now + 5 min, now + 30 days]</c>.</summary>
    public static Error ExpectedEndInvalid() => Error.Create(ErrorKind.Validation, "maintenance.expected_end_invalid");

    /// <summary>The reason is missing or shorter than 5 characters.</summary>
    public static Error ReasonRequired() => Error.Create(ErrorKind.Validation, "maintenance.reason_required");

    /// <summary>The request's impact confirmation token is missing, expired, or does not match the actor and scope.</summary>
    public static Error ConfirmationRequired() => Error.Unprocessable("maintenance.confirmation_required");

    /// <summary>No maintenance period exists with the given id.</summary>
    /// <param name="id">The period id.</param>
    public static Error NotFound(Guid id) => Error.NotFound("maintenance.not_found", ("id", id));

    /// <summary>The period has already ended.</summary>
    public static Error AlreadyEnded() => Error.Conflict("maintenance.already_ended");
}
