using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using NodaTime;
using Watchpoint.Api.Contracts;
using Watchpoint.Audit.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Contacts;
using Watchpoint.Reports.Contracts;
using Watchpoint.Reports.Internal.Execution;
using Watchpoint.Reports.Internal.Export;
using Watchpoint.Reports.Internal.Model;
using Watchpoint.Reports.Internal.Rendering;
using Watchpoint.Reports.Internal.Runs;
using Watchpoint.Reports.Internal.Storage;
using Watchpoint.Scheduling.Contracts;

namespace Watchpoint.Reports.Internal.Schedules;

/// <summary>
/// The schedules of reports (spec RPT §8). When one is due, each of its recipients gets a run of their own, made with their own rights. The
/// owner answers for the schedule: without the rights for it, it stops.
/// </summary>
internal sealed partial class ScheduleService(ScheduleStore store, RunStore runs, ReportService reports, ReportExecutor executor, ScheduleTimes times, ScheduleSignal signal, IUserDirectory users,
    IPermissionEvaluator evaluator, IUserNames names, IAuditSink audit, ReportsNode node, TimeProvider time, ILogger<ScheduleService> logger, ICalendarUsage? calendars = null, ISchedulePause? pause = null, IExternalContacts? contacts = null, ExportFolders? folders = null)
{
    /// <summary>The most users and contacts one schedule is for.</summary>
    public const int MaxRecipients = 20;

    /// <summary>The most schedules of one person.</summary>
    public const int MaxPerOwner = 50;

    public const int MaxNameLength = 100;

    /// <summary>How late a missed report is still made.</summary>
    public static readonly TimeSpan CatchUp = TimeSpan.FromHours(24);

    private static readonly PermissionCode _run = PermissionCode.FromTrusted(ReportPermissions.Run);
    private static readonly PermissionCode _own = PermissionCode.FromTrusted(ReportPermissions.Schedule);
    private static readonly PermissionCode _manage = PermissionCode.FromTrusted(ReportPermissions.ScheduleManage);

    /// <summary>Called when a schedule was changed on this node, where its triggers are registered.</summary>
    public Func<CancellationToken, Task>? Changed { get; set; }

    /// <summary>The next time a schedule is due.</summary>
    public DateTimeOffset? NextOf(Schedule schedule) => schedule.Enabled ? times.Next(schedule.Document.Trigger, schedule.Document.TimeZone, time.GetUtcNow()) : null;

    public async Task<Result<IReadOnlyList<Schedule>>> ListAsync(bool all, ICurrentUser user, CancellationToken ct) =>
        all && !await user.HasPermissionAsync(_manage, ct).ConfigureAwait(false) ? CommonErrors.Forbidden(_manage) : Result.Success(await store.ListAsync(all ? null : user.UserId, ct).ConfigureAwait(false));

    /// <summary>A schedule the user may see and change: the own ones, or all.</summary>
    public async Task<Result<Schedule>> GetAsync(Guid id, ICurrentUser user, CancellationToken ct) =>
        await store.FindAsync(id, ct).ConfigureAwait(false) is { } schedule && (schedule.Owner == user.UserId || await user.HasPermissionAsync(_manage, ct).ConfigureAwait(false))
            ? schedule
            : ReportErrors.ScheduleNotFound(id);

    public async Task<Result<Schedule>> CreateAsync(ScheduleDocument document, bool enabled, ICurrentUser user, CancellationToken ct)
    {
        if ((await store.ListAsync(user.UserId, ct).ConfigureAwait(false)).Count >= MaxPerOwner)
        {
            return ReportErrors.TooManySchedules(MaxPerOwner);
        }

        if (!(await UseAsync(document, user, ct).ConfigureAwait(false)).TryGetValue(out var lease, out var error))
        {
            return error;
        }

        using (lease)
        {
            var schedule = new Schedule(Guid.CreateVersion7(time.GetUtcNow()), user.UserId, document, enabled, time.GetUtcNow(), null, null, 1);
            await store.AddAsync(schedule, ct).ConfigureAwait(false);
            await AuditAsync("reports.scheduleCreated", schedule, user, ct).ConfigureAwait(false);
            await ChangedAsync(ct).ConfigureAwait(false);
            return schedule;
        }
    }

    /// <summary>
    /// Replaces a schedule. Who changes more than whether it is on becomes its owner: nobody decides what is made with the rights of
    /// somebody else.
    /// </summary>
    public async Task<Result<Schedule>> UpdateAsync(Guid id, ScheduleDocument document, bool enabled, long version, ICurrentUser user, CancellationToken ct)
    {
        if (!(await GetAsync(id, user, ct).ConfigureAwait(false)).TryGetValue(out var before, out var error))
        {
            return error;
        }

        if (before.Version != version)
        {
            return Conflict(version, before.Version);
        }

        var same = Text(before.Document) == Text(document);
        IDisposable? lease = null;
        if (!same && !(await UseAsync(document, user, ct).ConfigureAwait(false)).TryGetValue(out lease, out error))
        {
            return error;
        }

        using (lease)
        {
            // A new time counts from now on: what was due before it was set, or while it was off, is not caught up.
            var armed = enabled && before.Enabled && before.Document.Trigger == document.Trigger && before.Document.TimeZone == document.TimeZone ? before.ArmedAt : time.GetUtcNow();
            var after = before with { Owner = same ? before.Owner : user.UserId, Document = document, Enabled = enabled, ArmedAt = armed, Problem = null, Notice = null, Version = version + 1 };
            if (!await store.UpdateAsync(after, ct).ConfigureAwait(false))
            {
                return await store.FindAsync(id, ct).ConfigureAwait(false) is { } now ? Conflict(version, now.Version) : ReportErrors.ScheduleNotFound(id);
            }

            await AuditAsync("reports.scheduleChanged", after, user, ct).ConfigureAwait(false);
            await ChangedAsync(ct).ConfigureAwait(false);
            return after;
        }
    }

    public async Task<Result> DeleteAsync(Guid id, ICurrentUser user, CancellationToken ct)
    {
        if (!(await GetAsync(id, user, ct).ConfigureAwait(false)).TryGetValue(out var schedule, out var error))
        {
            return error;
        }

        await store.DeleteAsync(id, ct).ConfigureAwait(false);
        await AuditAsync("reports.scheduleDeleted", schedule, user, ct).ConfigureAwait(false);
        await ChangedAsync(ct).ConfigureAwait(false);
        return Result.Success();
    }

    /// <summary>Makes the reports of a schedule now, also of one that is off.</summary>
    /// <returns>The runs.</returns>
    public async Task<Result<IReadOnlyList<Guid>>> RunNowAsync(Guid id, ICurrentUser user, CancellationToken ct) =>
        (await GetAsync(id, user, ct).ConfigureAwait(false)).TryGetValue(out var schedule, out var error)
            ? await StartAsync(schedule, DateTimeOffset.FromUnixTimeMilliseconds(time.GetUtcNow().ToUnixTimeMilliseconds()), ct, byHand: true).ConfigureAwait(false)
            : error;

    /// <summary>The latest runs of a schedule, for who may see it.</summary>
    public async Task<Result<IReadOnlyList<RunRecord>>> RunsAsync(Guid id, ICurrentUser user, CancellationToken ct) =>
        (await GetAsync(id, user, ct).ConfigureAwait(false)).TryGetValue(out _, out var error) ? Result.Success(await runs.OfScheduleAsync(id, ct).ConfigureAwait(false)) : error;

    /// <summary>A schedule is due: the callback of SCH, which may bring the same time more than once.</summary>
    public async Task DueAsync(Guid id, ScheduleDue fired, CancellationToken ct)
    {
        if (await store.FindAsync(id, ct).ConfigureAwait(false) is not { Enabled: true } schedule)
        {
            return;
        }

        // After an interruption the last missed report is made, not one for each time.
        var oldest = fired.FiredAt - CatchUp;
        var at = !fired.CatchUp ? fired.ScheduledAt
            : times.Latest(schedule.Document.Trigger, schedule.Document.TimeZone, schedule.ArmedAt > oldest ? schedule.ArmedAt : oldest, fired.FiredAt);
        if (at is not { } due || due < schedule.ArmedAt)
        {
            LogSkipped(id, fired.ScheduledAt, "missed");
            return;
        }

        if (pause?.Paused == true)
        {
            var paused = ReportErrors.SchedulesPaused().Code.Value;
            await store.NoteAsync(id, due.ToUniversalTime(), paused, ct).ConfigureAwait(false);
            LogSkipped(id, due, paused);
            return;
        }

        if ((await StartAsync(schedule, due.ToUniversalTime(), ct).ConfigureAwait(false)) is { IsSuccess: false } refused)
        {
            LogSkipped(id, due, refused.Error.Code.Value);
        }
    }

    private async Task<Result<IReadOnlyList<Guid>>> StartAsync(Schedule schedule, DateTimeOffset at, CancellationToken ct, bool byHand = false)
    {
        if (await runs.OfTimeAsync(schedule.Id, at, ct).ConfigureAwait(false) is { Count: > 0 } known)
        {
            return Result.Success(known);
        }

        var (id, document) = (schedule.Id, schedule.Document);
        var owner = new ReportReader(schedule.Owner, null, users, evaluator, time);
        Error? error = null;
        StoredTemplate? template = null;
        IReadOnlyDictionary<string, JsonElement>? parameters = null;
        if (!await MayAsync(document, owner, ct).ConfigureAwait(false) || (!(await reports.GetAsync(document.Template, owner, ct).ConfigureAwait(false)).TryGetValue(out template, out error) && error.Kind == ErrorKind.Forbidden))
        {
            error = ReportErrors.OwnerRights();
            if (schedule.Enabled && await store.UpdateAsync(schedule with { Enabled = false, Problem = error.Code.Value, Notice = Schedule.Stopped, Version = schedule.Version + 1 }, ct).ConfigureAwait(false))
            {
                LogStopped(id, schedule.Owner.Value);
                await AuditAsync("reports.scheduleStopped", schedule, null, ct).ConfigureAwait(false);
                signal.Set();
            }

            return error;
        }

        if (template is null || !executor.Resolve(template.Template, document.Parameters, at, DateTimeZoneProviders.Tzdb[document.TimeZone]).TryGetValue(out parameters, out error))
        {
            await FailedAsync(id, at, error!, byHand, ct).ConfigureAwait(false);
            return error!;
        }

        if (await runs.IsBusyAsync(id, ct).ConfigureAwait(false))
        {
            error = ReportErrors.Busy();
            await FailedAsync(id, at, error, byHand, ct).ConfigureAwait(false);
            return error;
        }

        var now = time.GetUtcNow();
        var values = JsonSerializer.Serialize(parameters.ToDictionary(), ReportJson.Default.DictionaryStringJsonElement);
        var formats = JsonSerializer.Serialize(document.Formats, ReportJson.Default.ListReportFormat);

        // The contacts and the folder get the report of the owner, unless its template has become one that does not leave the application.
        var external = document.Contacts is { Count: > 0 } || document.Export is not null;
        var refused = external && executor.StaysInside(template.Template);
        var readers = external && !refused ? document.Recipients.Append(schedule.Owner.Value).Distinct() : document.Recipients;
        List<RunRecord> rows = [.. readers.Select(r => new RunRecord
        {
            Id = Guid.CreateVersion7(now),
            Template = document.Template,
            TemplateVersion = template.Version,
            Reader = r,
            Node = node.Id,
            Parameters = values,
            Culture = ReportTexts.LanguageOf(document.Culture ?? (users.Get(UserId.From(r)).TryGetValue(out var reader, out _) ? reader.Language : null)),
            TimeZone = document.TimeZone,
            Status = (short)ReportRunStatus.Queued,
            QueuedAt = now,
            Schedule = id,
            ScheduledAt = at,
            Formats = formats,
            ToExport = document.Export is not null && !refused && r == schedule.Owner.Value,
        })];
        var started = await runs.AddScheduledAsync(rows, ct).ConfigureAwait(false);
        await store.NoteAsync(id, at, null, ct).ConfigureAwait(false);
        if (refused)
        {
            await store.FailedAsync(id, ReportErrors.PersonalDataExternal().Code.Value, ct).ConfigureAwait(false);
        }

        signal.Set();
        return Result.Success(started);
    }

    private async Task FailedAsync(Guid id, DateTimeOffset at, Error error, bool byHand, CancellationToken ct)
    {
        await store.NoteAsync(id, at, error.Code.Value, ct).ConfigureAwait(false);
        if (!byHand)
        {
            // Who asked for it now sees the answer; nobody sees that of a time that passes.
            await store.FailedAsync(id, null, ct).ConfigureAwait(false);
            signal.Set();
        }
    }

    // The new time counts at once here, on other nodes within a minute.
    private async Task ChangedAsync(CancellationToken ct)
    {
        try
        {
            await (Changed?.Invoke(ct) ?? Task.CompletedTask).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogNotRegistered(ex);
        }
    }

    /// <summary>Checks what a person wants to save and keeps its calendars from being deleted meanwhile.</summary>
    private async Task<Result<IDisposable>> UseAsync(ScheduleDocument document, ICurrentUser user, CancellationToken ct)
    {
        List<FieldError> fields = [];
        if (string.IsNullOrWhiteSpace(document.Name))
        {
            fields.Add(CommonErrors.RequiredAt("/name"));
        }
        else if (document.Name.Length > MaxNameLength)
        {
            fields.Add(CommonErrors.TooLongAt("/name", MaxNameLength));
        }

        if (document.Formats.Count == 0 || document.Formats.Any(f => !Enum.IsDefined(f)))
        {
            fields.Add(CommonErrors.RequiredAt("/formats"));
        }

        if (document.Recipients.Count + (document.Contacts?.Count ?? 0) is var count && (count > MaxRecipients || (count == 0 && document.Export is null)))
        {
            fields.Add(CommonErrors.OutOfRangeAt("/recipients", 1, MaxRecipients));
        }

        if (document.Export is { } export && !ExportNames.IsValid(export.Pattern))
        {
            fields.Add(FieldError.Create("/export/pattern", ErrorCode.FromTrusted(ReportErrors.ExportPatternCode)));
        }

        if (fields.Count > 0)
        {
            return CommonErrors.ValidationFailed(fields);
        }

        if (!await MayAsync(document, user, ct).ConfigureAwait(false))
        {
            return CommonErrors.Forbidden(ForOthers(document, user.UserId) ? _manage : _own);
        }

        if (document.Recipients.FirstOrDefault(r => !users.Get(UserId.From(r)).IsSuccess) is var unknown && unknown != Guid.Empty)
        {
            return CommonErrors.NotFound("identity.user", unknown);
        }

        if (DateTimeZoneProviders.Tzdb.GetZoneOrNull(document.TimeZone) is not { } zone)
        {
            return ReportErrors.ParameterInvalid("timeZone", "unknown");
        }

        if (document.Trigger is CronTrigger cron && ScheduleTimes.Problem(cron.Expression, time.GetUtcNow()) is { } problem)
        {
            return ReportErrors.ScheduleInvalid(problem);
        }

        if (!(await reports.GetAsync(document.Template, user, ct).ConfigureAwait(false)).TryGetValue(out var template, out var error))
        {
            return error;
        }

        if ((document.Contacts is { Count: > 0 } || document.Export is not null) && executor.StaysInside(template.Template))
        {
            return ReportErrors.PersonalDataExternal();
        }

        if (document.Export is { } target && folders?.Has(target.Folder) != true)
        {
            return ReportErrors.ExportNotAllowed(target.Folder);
        }

        if (document.Contacts is { Count: > 0 } external)
        {
            foreach (var id in external)
            {
                if (contacts is null || !(await contacts.GetAsync(new ContactId(id), ct).ConfigureAwait(false)).TryGetValue(out var contact, out _))
                {
                    return CommonErrors.NotFound("notifications.contact", id);
                }

                if (contact.Email is null)
                {
                    return Error.Validation(NotificationErrors.RecipientNoAddress, [FieldError.Create("/contacts", ErrorCode.FromTrusted(NotificationErrors.RecipientNoAddress))]);
                }
            }
        }

        IDisposable lease = new NoLease();
        if (ScheduleCalendars.Of(document) is { Count: > 0 } keys && calendars is not null && !calendars.Begin(keys, []).TryGetValue(out lease!, out var gone))
        {
            return Error.Conflict(ReportErrors.CalendarUnknownCode, ("calendar", gone.Args.GetValueOrDefault("calendar")));
        }

        // A new calendar has no period that ended; it may have one when the report is due.
        if (!executor.Resolve(template.Template, document.Parameters, time.GetUtcNow(), zone).TryGetValue(out _, out error) && error.Args.GetValueOrDefault("reason") is not ParameterResolver.NoPeriod)
        {
            lease.Dispose();
            return error;
        }

        return Result.Success(lease);
    }

    /// <summary>Whether a person may have such a schedule: for themselves, or for others when they manage all.</summary>
    public static async Task<bool> MayAsync(ScheduleDocument document, ICurrentUser user, CancellationToken ct) =>
        await user.HasPermissionAsync(_run, ct).ConfigureAwait(false)
        && await user.HasPermissionAsync(_own, ct).ConfigureAwait(false)
        && (!ForOthers(document, user.UserId) || await user.HasPermissionAsync(_manage, ct).ConfigureAwait(false));

    private static bool ForOthers(ScheduleDocument document, UserId owner) => document.Contacts is { Count: > 0 } || document.Export is not null || document.Recipients.Any(r => r != owner.Value);

    private static string Text(ScheduleDocument document) => JsonSerializer.Serialize(document, ReportJson.Default.ScheduleDocument);

    private static Error Conflict(long expected, long actual) => CommonErrors.VersionConflict(expected.ToString(CultureInfo.InvariantCulture), actual.ToString(CultureInfo.InvariantCulture));

    private async Task AuditAsync(string action, Schedule schedule, ICurrentUser? user, CancellationToken ct)
    {
        var details = JsonSerializer.SerializeToElement(new ScheduleDetails(schedule.Owner.Value, schedule.Document, schedule.Enabled), ReportJson.Default.ScheduleDetails);
        var actor = user is null ? AuditActor.System("reports") : AuditActor.User(user.UserId.Value, names.NameOf(user.UserId) ?? user.UserId.Value.ToString("D"));
        await audit.WriteAsync(new AuditRecord(new AuditAction(action), AuditOutcome.Success, actor, [new AuditObjectRef("reports.schedule", schedule.Id, schedule.Document.Name)], null, details), ct).ConfigureAwait(false);
    }

    [LoggerMessage(EventId = 3271, Level = LogLevel.Warning, Message = "Schedule {Schedule} stopped: its owner {Owner} does not have the rights for it")]
    private partial void LogStopped(Guid schedule, Guid owner);

    [LoggerMessage(EventId = 3272, Level = LogLevel.Warning, Message = "Schedule {Schedule} made no report for {ScheduledAt}: {Reason}")]
    private partial void LogSkipped(Guid schedule, DateTimeOffset scheduledAt, string reason);

    [LoggerMessage(EventId = 3274, Level = LogLevel.Warning, Message = "The time of a changed schedule counts only from the next minute on")]
    private partial void LogNotRegistered(Exception exception);

    private sealed class NoLease : IDisposable
    {
        public void Dispose()
        {
        }
    }
}

/// <summary>What the audit trail keeps of a schedule.</summary>
internal sealed record ScheduleDetails(Guid Owner, ScheduleDocument Schedule, bool Enabled);
