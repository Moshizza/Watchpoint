using Watchpoint.Kernel.Results;

namespace Watchpoint.Reports.Contracts;

/// <summary>Errors of reports (spec RPT §10).</summary>
public static class ReportErrors
{
    /// <summary>The code of <see cref="TemplateInvalid"/>, also of the problems of a draft.</summary>
    public const string TemplateInvalidCode = "reports.template.invalid";

    /// <summary>The template has problems.</summary>
    /// <param name="path">Where the first one is.</param>
    /// <param name="reason">What it is; what it is about may follow a colon, and is the argument <c>name</c>.</param>
    /// <returns>The error.</returns>
    public static Error TemplateInvalid(string path, string reason)
    {
        var (word, name) = Split(reason);
        return Error.Create(ErrorKind.Unprocessable, TemplateInvalidCode, ("path", path), ("reason", word), ("name", name));
    }

    /// <summary>The word for a reason, by which a text is chosen, and what it is about.</summary>
    internal static (string Reason, string Name) Split(string reason)
    {
        ArgumentNullException.ThrowIfNull(reason);
        var at = reason.IndexOf(':', StringComparison.Ordinal);
        return at < 0 ? (reason, string.Empty) : (reason[..at], reason[(at + 1)..]);
    }

    /// <summary>There is no such template, or the reader may not run it.</summary>
    /// <param name="template">The key.</param>
    /// <returns>The error.</returns>
    public static Error TemplateNotFound(string template) => Error.NotFound("reports.template.not_found", ("template", template));

    /// <summary>The reader lacks a permission of a data source.</summary>
    /// <param name="source">The source.</param>
    /// <returns>The error.</returns>
    public static Error SourceForbidden(string source) => Error.Create(ErrorKind.Forbidden, "reports.datasource.forbidden", ("source", source));

    /// <summary>A parameter is missing or wrong.</summary>
    /// <param name="parameter">The parameter.</param>
    /// <param name="reason">Why.</param>
    /// <returns>The error.</returns>
    public static Error ParameterInvalid(string parameter, string reason) => Error.Create(ErrorKind.Validation, "reports.parameter.invalid", ("parameter", parameter), ("reason", reason));

    /// <summary>The reader already has a report in progress.</summary>
    /// <returns>The error.</returns>
    public static Error Busy() => Error.Create(ErrorKind.TooManyRequests, "reports.busy");

    /// <summary>The code of a run that ended because the node stopped.</summary>
    public const string InterruptedCode = "reports.interrupted";

    /// <summary>There is no PDF on this node.</summary>
    /// <param name="reason"><c>not_installed</c>, <c>sandbox</c> or <c>not_started</c>.</param>
    /// <returns>The error.</returns>
    public static Error PdfUnavailable(string reason) => Error.Create(ErrorKind.Unavailable, "reports.pdf.unavailable", ("reason", reason));

    /// <summary>The PDF could not be made.</summary>
    /// <param name="reason"><c>time</c>, <c>memory</c> or <c>browser</c>.</param>
    /// <returns>The error.</returns>
    public static Error RenderFailed(string reason) => Error.Create(ErrorKind.Unavailable, "reports.render.failed", ("reason", reason));

    /// <summary>The queue of the node is full.</summary>
    /// <param name="waiting">How many wait.</param>
    /// <returns>The error.</returns>
    public static Error QueueFull(int waiting) => Error.Create(ErrorKind.TooManyRequests, "reports.queue_full", ("waiting", waiting));

    /// <summary>The run ended because the node stopped.</summary>
    /// <returns>The error.</returns>
    public static Error Interrupted() => Error.Create(ErrorKind.Unavailable, InterruptedCode);

    /// <summary>There is no such run, or it is somebody else's.</summary>
    /// <param name="id">The run.</param>
    /// <returns>The error.</returns>
    public static Error RunNotFound(Guid id) => Error.NotFound("reports.run.not_found", ("id", id));

    /// <summary>There is no such schedule, or it is somebody else's.</summary>
    /// <param name="id">The schedule.</param>
    /// <returns>The error.</returns>
    public static Error ScheduleNotFound(Guid id) => Error.NotFound("reports.schedule.not_found", ("id", id));

    /// <summary>The time of a schedule is wrong.</summary>
    /// <param name="reason"><c>cron</c>, <c>never</c> or <c>too_often</c>.</param>
    /// <returns>The error.</returns>
    public static Error ScheduleInvalid(string reason) => Error.Create(ErrorKind.Validation, "reports.schedule.invalid", ("reason", reason));

    /// <summary>The person has too many schedules.</summary>
    /// <param name="max">The most.</param>
    /// <returns>The error.</returns>
    public static Error TooManySchedules(int max) => Error.Conflict("reports.schedule.too_many", ("max", max));

    /// <summary>The code of a schedule that names a calendar that does not exist.</summary>
    public const string CalendarUnknownCode = "reports.schedule.calendar_unknown";

    /// <summary>The owner of a schedule does not have the rights for it; it is off.</summary>
    /// <returns>The error.</returns>
    public static Error OwnerRights() => Error.Create(ErrorKind.Forbidden, "reports.schedule.owner_rights");

    /// <summary>The report shows sensitive data or is about persons: it does not leave the application.</summary>
    /// <returns>The error.</returns>
    public static Error PersonalDataExternal() => Error.Create(ErrorKind.Validation, "reports.delivery.personal_data_external");

    /// <summary>The code of a report whose files are too large for an e-mail to an external contact.</summary>
    public const string TooLargeCode = "reports.delivery.too_large";

    /// <summary>The code of a report that could not be sent to an external contact.</summary>
    public const string NotSentCode = "reports.delivery.not_sent";

    /// <summary>The code of an export folder that is not in the settings of the node.</summary>
    public const string ExportNotAllowedCode = "reports.export.folder_not_allowed";

    /// <summary>The code of an export folder that is not there.</summary>
    public const string ExportMissingCode = "reports.export.folder_missing";

    /// <summary>The code of an export folder the node may not write to.</summary>
    public const string ExportNotWritableCode = "reports.export.not_writable";

    /// <summary>The code of an export folder without room.</summary>
    public const string ExportFullCode = "reports.export.full";

    /// <summary>The code of an export folder that does not answer in time.</summary>
    public const string ExportSlowCode = "reports.export.too_slow";

    /// <summary>The code of an export folder that failed in another way.</summary>
    public const string ExportFailedCode = "reports.export.failed";

    /// <summary>The code of a pattern that does not make the name of a file.</summary>
    public const string ExportPatternCode = "reports.export.pattern_invalid";

    /// <summary>Gets the codes of what can be wrong with an export folder.</summary>
    internal static IReadOnlyList<string> ExportCodes { get; } = [ExportNotAllowedCode, ExportMissingCode, ExportNotWritableCode, ExportFullCode, ExportSlowCode, ExportFailedCode];

    /// <summary>The settings of the node do not have such an export folder.</summary>
    /// <param name="folder">Its name.</param>
    /// <returns>The error.</returns>
    public static Error ExportNotAllowed(string folder) => Error.Create(ErrorKind.Validation, ExportNotAllowedCode, ("folder", folder));

    /// <summary>The licence pauses the schedules.</summary>
    /// <returns>The error.</returns>
    public static Error SchedulesPaused() => Error.Create(ErrorKind.Unavailable, "reports.schedule.paused");

    /// <summary>The database user of the node may not make or change the role for BI tools: an administrator of the database has to.</summary>
    /// <returns>The error.</returns>
    public static Error BiNotAllowed() => Error.Conflict("reports.bi.not_allowed");

    /// <summary>The database has a role of the same name that can do more than read the views.</summary>
    /// <returns>The error.</returns>
    public static Error BiRoleUnsafe() => Error.Conflict("reports.bi.role_unsafe");

    /// <summary>Somebody else has changed the access since the page was loaded.</summary>
    /// <returns>The error.</returns>
    public static Error BiChanged() => Error.Conflict("reports.bi.changed");

    /// <summary>The views are not made yet.</summary>
    /// <returns>The error.</returns>
    public static Error BiNotReady() => Error.Create(ErrorKind.Unavailable, "reports.bi.not_ready");

    /// <summary>The database could not be asked, or did not do it.</summary>
    /// <returns>The error.</returns>
    public static Error BiFailed() => Error.Create(ErrorKind.Unavailable, "reports.bi.failed");

    /// <summary>The report took too long.</summary>
    /// <param name="seconds">The limit.</param>
    /// <returns>The error.</returns>
    public static Error Timeout(int seconds) => Error.Create(ErrorKind.Unavailable, "reports.timeout", ("seconds", seconds));
}
