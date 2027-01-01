using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Watchpoint.Api.Contracts;
using Watchpoint.Audit.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Contacts;
using Watchpoint.Reports.Contracts;
using Watchpoint.Reports.Internal.Execution;
using Watchpoint.Reports.Internal.Model;
using Watchpoint.Reports.Internal.Rendering;
using Watchpoint.Reports.Internal.Runs;
using Watchpoint.Reports.Internal.Storage;
using FileInfo = Watchpoint.Files.Contracts.FileInfo;

namespace Watchpoint.Reports.Internal.Schedules;

/// <summary>
/// Tells people about the reports of the schedules (spec RPT §8.3): each user about the own one, the external contacts get the one of the owner
/// by e-mail, the owner hears of what is missing. The messages are handed to NOT with ids that follow from the run and the person: what a node
/// did not finish is done again, and nobody gets a message twice.
/// </summary>
internal sealed partial class ReportDelivery(RunStore runs, ScheduleStore schedules, IFileStore files, ReportExecutor executor, ReportTexts texts, IUserDirectory users, IPermissionEvaluator evaluator,
    IAuditSink audit, TimeProvider time, ILogger<ReportDelivery> logger, INotificationService? notifications = null, IExternalContacts? contacts = null)
{
    /// <summary>The most that is attached to one e-mail.</summary>
    public const long MaxAttached = 10 * 1024 * 1024;

    /// <summary>How long after a report was made its messages are tried.</summary>
    public static readonly TimeSpan GiveUp = TimeSpan.FromHours(24);

    private static readonly PermissionCode _manage = PermissionCode.FromTrusted(ReportPermissions.ScheduleManage);

    private readonly OutputPolicy _policy = new(executor);

    /// <summary>
    /// Hands over what waits. What fails is tried again the next time, for a day, and does not keep the others from being sent.
    /// </summary>
    public async Task SendAsync(CancellationToken ct)
    {
        if (notifications is null)
        {
            return;
        }

        foreach (var run in await runs.UndeliveredAsync(ct).ConfigureAwait(false))
        {
            var sent = await TryAsync(run.Id, async () =>
            {
                if (await schedules.FindAsync(run.Schedule!.Value, ct).ConfigureAwait(false) is { } schedule)
                {
                    await DeliverAsync(run, schedule, ct).ConfigureAwait(false);
                }

                await runs.DeliveredAsync(run.Id, time.GetUtcNow(), ct).ConfigureAwait(false);
            }).ConfigureAwait(false);
            if (!sent && run.FinishedAt < time.GetUtcNow() - GiveUp)
            {
                // Tried once more after the day, so that a node that was down for longer still sends.
                await schedules.FailedAsync(run.Schedule!.Value, ReportErrors.NotSentCode, ct).ConfigureAwait(false);
                await runs.DeliveredAsync(run.Id, time.GetUtcNow(), ct).ConfigureAwait(false);
            }
        }

        foreach (var schedule in await schedules.NoticesAsync(ct).ConfigureAwait(false))
        {
            await TryAsync(schedule.Id, async () =>
            {
                await TellAsync(schedule, ct).ConfigureAwait(false);
                await schedules.ToldAsync(schedule.Id, schedule.Notice!, ct).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
    }

    private async Task<bool> TryAsync(Guid id, Func<Task> send)
    {
        try
        {
            await send().ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            LogNotSent(id, ex);
            return false;
        }
    }

    private async Task DeliverAsync(RunRecord run, Schedule schedule, CancellationToken ct)
    {
        var reader = new ReportReader(UserId.From(run.Reader), null, users, evaluator, time);
        var made = await MadeAsync(run, ct).ConfigureAwait(false);
        if ((ReportRunStatus)run.Status != ReportRunStatus.Succeeded || made.Count == 0)
        {
            await schedules.FailedAsync(schedule.Id, null, ct).ConfigureAwait(false);
            return;
        }

        var small = made.Sum(f => f.Size) <= MaxAttached;
        var sent = 0;
        if (schedule.Document.Recipients.Contains(run.Reader))
        {
            var language = ReportTexts.LanguageOf(users.Get(reader.UserId).TryGetValue(out var user, out _) ? user.Language : null);
            await SendAsync(run, schedule, new RecipientRef.User(reader.UserId), run.Reader, language, schedule.Document.Attach && small ? made : [], ct).ConfigureAwait(false);
            sent++;
        }

        // The owner of when it was made: who took the schedule over since has not sent this one.
        if (schedule.Owner == reader.UserId && schedule.Document.Contacts is { Count: > 0 } outside)
        {
            var problem = made.Any(StaysInside) ? ReportErrors.PersonalDataExternal().Code.Value
                : !small ? ReportErrors.TooLargeCode
                : !await ScheduleService.MayAsync(schedule.Document, reader, ct).ConfigureAwait(false) ? ReportErrors.OwnerRights().Code.Value
                : null;
            foreach (var id in problem is null ? outside : [])
            {
                if (await SendOutsideAsync(run, schedule, new ContactId(id), made, ct).ConfigureAwait(false))
                {
                    sent++;
                }
                else
                {
                    problem = ReportErrors.NotSentCode;
                }
            }

            if (problem is not null)
            {
                await schedules.FailedAsync(schedule.Id, problem, ct).ConfigureAwait(false);
            }
        }

        LogDelivered(schedule.Id, sent);
    }

    /// <summary>The files of a run that its reader may still read: the rights may have changed since it was made.</summary>
    internal async Task<List<FileInfo>> MadeAsync(RunRecord run, CancellationToken ct)
    {
        var reader = new ReportReader(UserId.From(run.Reader), null, users, evaluator, time);
        List<FileInfo> made = [];
        foreach (var output in JsonSerializer.Deserialize(run.Outputs, ReportJson.Default.ListReportOutput) ?? [])
        {
            if ((await files.GetInfoAsync(FileId.From(output.FileId), ct).ConfigureAwait(false)).TryGetValue(out var file, out _) && await _policy.CanReadAsync(file, [], reader, ct).ConfigureAwait(false))
            {
                made.Add(file);
            }
        }

        return made;
    }

    /// <summary>Whether the owner may still have the schedule.</summary>
    internal Task<bool> MayAsync(Schedule schedule, CancellationToken ct) => ScheduleService.MayAsync(schedule.Document, new ReportReader(schedule.Owner, null, users, evaluator, time), ct);

    /// <summary>Whether a report must not leave the application.</summary>
    internal bool StaysInside(FileInfo file) => !file.Metadata.TryGetValue(OutputPolicy.SourcesKey, out var sources) || !file.Metadata.TryGetValue(OutputPolicy.ByPersonKey, out var byPerson)
        || executor.StaysInside(sources.Split(',', StringSplitOptions.RemoveEmptyEntries), byPerson != "false");

    /// <summary>Sends the report of the owner to an external contact; it is in the audit trail before it leaves.</summary>
    private async Task<bool> SendOutsideAsync(RunRecord run, Schedule schedule, ContactId id, List<FileInfo> made, CancellationToken ct)
    {
        if (contacts is null || !(await contacts.GetAsync(id, ct).ConfigureAwait(false)).TryGetValue(out var contact, out _) || contact.Email is null)
        {
            return false;
        }

        var details = JsonSerializer.SerializeToElement(new ReportSentDetails(schedule.Owner.Value, run.Id, run.Template, [.. made.Select(f => f.Name)]), ReportJson.Default.ReportSentDetails);
        await audit.WriteAsync(new AuditRecord(new AuditAction("reports.sentExternal"), AuditOutcome.Success, AuditActor.System("reports"),
            [new AuditObjectRef("reports.schedule", schedule.Id, schedule.Document.Name), new AuditObjectRef("notifications.contact", id.Value)], null, details, AuditSeverity.Sensitive), ct).ConfigureAwait(false);
        return await SendAsync(run, schedule, new RecipientRef.Contact(id), id.Value, ReportTexts.LanguageOf(contact.Language), made, ct, outside: true).ConfigureAwait(false);
    }

    private async Task<bool> SendAsync(RunRecord run, Schedule schedule, RecipientRef recipient, Guid person, string language, List<FileInfo> attached, CancellationToken ct, bool outside = false)
    {
        var parameters = JsonSerializer.Deserialize(run.Parameters, ReportJson.Default.DictionaryStringJsonElement)!;
        var format = new ValueFormatter(language, run.TimeZone, texts.For(language));
        var period = ReportExecutor.RangeOf(parameters.Values) is { } range ? format.Range(range.From, range.To) : format.Time(run.ScheduledAt ?? run.QueuedAt);
        var model = JsonSerializer.SerializeToElement(new ReportMessage(new ReportMessageBody(schedule.Document.Name, period, run.FinishedAt), outside ? new ReportMessageLink() : null), ReportJson.Default.ReportMessage);

        // A contact has no account: no link, and only the channel that carries the files.
        var ticket = await notifications!.SendAsync(new NotificationRequest(NotificationKind.ReportReady, [recipient], outside ? [ChannelKind.Email] : null, null, model, NotificationPriority.Normal,
            new NotificationContext(run.Id, new NotificationIssuer(ReportsDbContext.ModuleName), Page: outside ? null : "/reports/runs/" + run.Id.ToString("D")),
            attached.Count > 0 ? [.. attached.Select(f => f.Id)] : null, Id: IdOf($"{run.Id:N}|{person:N}")), ct).ConfigureAwait(false);
        return ticket.TryGetValue(out var accepted, out var error)
            ? accepted.Duplicate || accepted.Messages + accepted.Suppressed > 0
            : throw new InvalidOperationException(error.Code.Value);
    }

    /// <summary>Tells the owner, once a day at most, or who manages the schedules that one stopped.</summary>
    private async Task TellAsync(Schedule schedule, CancellationToken ct)
    {
        var stopped = schedule.Notice == Schedule.Stopped;
        List<RecipientRef> who = [new RecipientRef.User(schedule.Owner)];
        if (stopped)
        {
            who.AddRange((await ManagersAsync(ct).ConfigureAwait(false)).Where(u => u != schedule.Owner).Select(u => new RecipientRef.User(u)));
        }

        var id = stopped ? IdOf($"{schedule.Id:N}|stopped|{schedule.Version}") : IdOf($"{schedule.Id:N}|failed|{time.GetUtcNow():yyyyMMdd}");
        var model = JsonSerializer.SerializeToElement(new ReportMessage(new ReportMessageBody(schedule.Document.Name, null, null), null), ReportJson.Default.ReportMessage);
        if (!(await notifications!.SendAsync(new NotificationRequest(stopped ? NotificationKind.ReportStopped : NotificationKind.ReportFailed, who, null, null, model, NotificationPriority.Normal,
                new NotificationContext(schedule.Id, new NotificationIssuer(ReportsDbContext.ModuleName), Page: "/reports/schedules/" + schedule.Id.ToString("D")), Id: id), ct).ConfigureAwait(false))
            .TryGetValue(out _, out var error))
        {
            // Refused for good: the schedule says what happened, asking again would not help.
            LogNotSent(schedule.Id, new InvalidOperationException(error.Code.Value));
        }
    }

    private async Task<List<UserId>> ManagersAsync(CancellationToken ct)
    {
        List<UserId> managers = [];
        string? cursor = null;
        do
        {
            var page = users.Query(new UserQuery(Enabled: true), new PageRequest(PageRequest.MaxLimit, cursor));
            foreach (var user in page.Items.Where(u => u.Kind == UserKind.Person))
            {
                if (await new ReportReader(user.Id, null, users, evaluator, time).HasPermissionAsync(_manage, ct).ConfigureAwait(false))
                {
                    managers.Add(user.Id);
                }
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null);
        return managers;
    }

    private static Guid IdOf(string cause) => new(SHA256.HashData(Encoding.UTF8.GetBytes("reports|" + cause)).AsSpan(0, 16));

    [LoggerMessage(EventId = 3270, Level = LogLevel.Information, Message = "Scheduled report {Schedule} delivered to {Recipients} recipients")]
    private partial void LogDelivered(Guid schedule, int recipients);

    [LoggerMessage(EventId = 3275, Level = LogLevel.Error, Message = "The message about {Id} (a run or a schedule) could not be sent; trying again for a day")]
    private partial void LogNotSent(Guid id, Exception exception);
}

/// <summary>The data of the messages (<c>schemas/notification-models/report.*.json</c>).</summary>
internal sealed record ReportMessage(ReportMessageBody Report, ReportMessageLink? Link);

/// <summary>A report in a message.</summary>
internal sealed record ReportMessageBody(string Name, string? Period, DateTimeOffset? GeneratedAt);

/// <summary>No link: given empty, it keeps the one to the application away.</summary>
internal sealed record ReportMessageLink;

/// <summary>What the audit trail keeps of a report that left the application.</summary>
internal sealed record ReportSentDetails(Guid Owner, Guid Run, string Template, IReadOnlyList<string> Files, string? Folder = null);
