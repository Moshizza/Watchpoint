using Watchpoint.Kernel.Results;

namespace Watchpoint.Events.Contracts;

/// <summary>Errors of the events module (spec EVT §10).</summary>
public static class EventErrors
{
    /// <summary>The query range exceeds the limit.</summary>
    public const string RangeTooLargeCode = "events.query.range_too_large";

    /// <summary>The event does not exist or is not visible.</summary>
    public const string NotFoundCode = "events.not_found";

    /// <summary>The operator note is too long.</summary>
    public const string NoteTooLongCode = "events.note.too_long";

    /// <summary>The export has too many rows.</summary>
    public const string TooManyRowsCode = "events.export.too_many_rows";

    /// <summary>Not all nodes have the same version, so a person cannot be erased everywhere.</summary>
    public const string EraseMixedVersionsCode = "events.erase.mixed_versions";

    /// <summary>The requested resume point is older than the log retention.</summary>
    public const string ResumeExpiredCode = "events.live.resume_expired";

    /// <summary>Creates <c>events.erase.mixed_versions</c>.</summary>
    /// <param name="nodes">The nodes with their versions.</param>
    /// <returns>The error.</returns>
    public static Error EraseMixedVersions(IEnumerable<string> nodes) => Error.Create(ErrorKind.Conflict, EraseMixedVersionsCode, ("nodes", string.Join(", ", nodes)));

    /// <summary>Creates <c>events.live.resume_expired</c>.</summary>
    /// <param name="firstAvailable">The first sequence still in the log.</param>
    /// <returns>The error.</returns>
    public static Error ResumeExpired(long firstAvailable) => Error.Create(ErrorKind.Unprocessable, ResumeExpiredCode, ("firstAvailable", firstAvailable));

    /// <summary>Creates <c>events.query.range_too_large</c>.</summary>
    /// <param name="maxDays">The limit in days.</param>
    /// <returns>The error.</returns>
    public static Error RangeTooLarge(int maxDays) => Error.Create(ErrorKind.Validation, RangeTooLargeCode, ("maxDays", maxDays));

    /// <summary>Creates <c>events.not_found</c>.</summary>
    /// <param name="id">The event id.</param>
    /// <returns>The error.</returns>
    public static Error NotFound(Guid id) => Error.Create(ErrorKind.NotFound, NotFoundCode, ("id", id));

    /// <summary>Creates <c>events.note.too_long</c>.</summary>
    /// <param name="max">The limit in characters.</param>
    /// <returns>The error.</returns>
    public static Error NoteTooLong(int max) => Error.Create(ErrorKind.Validation, NoteTooLongCode, ("max", max));

    /// <summary>Creates <c>events.export.too_many_rows</c>.</summary>
    /// <param name="max">The limit in rows.</param>
    /// <returns>The error.</returns>
    public static Error TooManyRows(int max) => Error.Create(ErrorKind.Unprocessable, TooManyRowsCode, ("max", max));
}
