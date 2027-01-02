using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Kernel.Ids;
using Watchpoint.Reports.Contracts;
using Watchpoint.Reports.Internal.Model;
using Watchpoint.Reports.Internal.Storage;

namespace Watchpoint.Reports.Internal.Schedules;

/// <summary>What a schedule makes, when and for whom: the stored form.</summary>
/// <param name="Name">Its name, a text of its owner.</param>
/// <param name="Template">The key of the template.</param>
/// <param name="Parameters">The parameters; relative ranges are those of the time the report is due.</param>
/// <param name="Trigger">When.</param>
/// <param name="Formats">The formats.</param>
/// <param name="Culture">The language; that of each reader when not given.</param>
/// <param name="TimeZone">The time zone of the trigger and of the report.</param>
/// <param name="Recipients">The users who get a report of their own.</param>
/// <param name="Contacts">The external contacts who get the report of the owner by e-mail; <see langword="null"/> for none.</param>
/// <param name="Attach">Whether the users get the files by e-mail as well, not only a link.</param>
/// <param name="Export">The folder the report of the owner is written to; <see langword="null"/> for none.</param>
internal sealed record ScheduleDocument(string Name, string Template, Dictionary<string, JsonElement> Parameters, ScheduleTrigger Trigger, List<ReportFormat> Formats, string? Culture, string TimeZone,
    List<Guid> Recipients, List<Guid>? Contacts = null, bool Attach = false, ScheduleExport? Export = null);

/// <summary>Where the files of a schedule are written (spec RPT §8.6).</summary>
/// <param name="Folder">The name of a folder in the settings of the node.</param>
/// <param name="Pattern">The names of the files: text with <c>{schedule}</c>, <c>{template}</c>, <c>{date}</c> and <c>{time}</c>.</param>
internal sealed record ScheduleExport(string Folder, string Pattern);

/// <summary>A schedule.</summary>
internal sealed record Schedule(Guid Id, UserId Owner, ScheduleDocument Document, bool Enabled, DateTimeOffset ArmedAt, DateTimeOffset? LastRunAt, string? Problem, long Version, string? Notice = null)
{
    /// <summary>The owner has to be told that a report was not made or not sent.</summary>
    public const string Failed = "failed";

    /// <summary>Who manages the schedules has to be told that it stopped.</summary>
    public const string Stopped = "stopped";

    public static Schedule Of(ScheduleRecord r) =>
        new(r.Id, UserId.From(r.Owner), JsonSerializer.Deserialize(r.Document, ReportJson.Default.ScheduleDocument)!, r.Enabled, r.ArmedAt, r.LastRunAt, r.Problem, r.RowVersion, r.Notice);

    public ScheduleRecord ToRecord() => new()
    {
        Id = Id,
        Owner = Owner.Value,
        Document = JsonSerializer.Serialize(Document, ReportJson.Default.ScheduleDocument),
        Enabled = Enabled,
        ArmedAt = ArmedAt,
        LastRunAt = LastRunAt,
        Problem = Problem,
        Notice = Notice,
        RowVersion = Version,
    };
}

/// <summary>The schedules in the database (spec RPT §9). Not kept in memory: another node may have changed them.</summary>
internal sealed class ScheduleStore(IDbContextFactory<ReportsDbContext> factory) : IReportSchedules
{
    public async Task<bool> AnyEnabledAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Schedules.AnyAsync(s => s.Enabled, ct).ConfigureAwait(false);
    }

    /// <summary>The schedules by name.</summary>
    /// <param name="owner">Of whom; <see langword="null"/> for all.</param>
    /// <param name="ct">Cancellation.</param>
    public async Task<IReadOnlyList<Schedule>> ListAsync(UserId? owner, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var query = db.Schedules.AsNoTracking();
        if (owner is { } own)
        {
            query = query.Where(s => s.Owner == own.Value);
        }

        return [.. (await query.ToListAsync(ct).ConfigureAwait(false)).Select(Schedule.Of).OrderBy(s => s.Document.Name, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.Id)];
    }

    public async Task<Schedule?> FindAsync(Guid id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Schedules.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct).ConfigureAwait(false) is { } record ? Schedule.Of(record) : null;
    }

    public async Task AddAsync(Schedule schedule, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        db.Schedules.Add(schedule.ToRecord());
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Replaces a schedule of the version before.</summary>
    /// <returns><see langword="false"/> when it was changed or deleted meanwhile.</returns>
    public async Task<bool> UpdateAsync(Schedule schedule, CancellationToken ct)
    {
        var r = schedule.ToRecord();
        var before = r.RowVersion - 1;
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Schedules.Where(s => s.Id == r.Id && s.RowVersion == before).ExecuteUpdateAsync(s => s.SetProperty(x => x.Owner, r.Owner).SetProperty(x => x.Document, r.Document)
            .SetProperty(x => x.Enabled, r.Enabled).SetProperty(x => x.ArmedAt, r.ArmedAt).SetProperty(x => x.Problem, r.Problem).SetProperty(x => x.Notice, r.Notice).SetProperty(x => x.RowVersion, r.RowVersion), ct).ConfigureAwait(false) == 1;
    }

    /// <summary>Notes what came of a time it was due; not a change of the schedule.</summary>
    public async Task NoteAsync(Guid id, DateTimeOffset at, string? problem, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.Schedules.Where(s => s.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.LastRunAt, at).SetProperty(x => x.Problem, problem), ct).ConfigureAwait(false);
    }

    /// <summary>The owner is to be told that a report is missing.</summary>
    /// <param name="id">The schedule.</param>
    /// <param name="problem">Why, when it concerns the schedule and not one reader.</param>
    /// <param name="ct">Cancellation.</param>
    public async Task FailedAsync(Guid id, string? problem, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.Schedules.Where(s => s.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Notice, x => x.Notice ?? Schedule.Failed).SetProperty(x => x.Problem, x => problem ?? x.Problem), ct).ConfigureAwait(false);
    }

    /// <summary>What was wrong is over.</summary>
    /// <param name="id">The schedule.</param>
    /// <param name="problems">The problems that are; another one stays.</param>
    /// <param name="ct">Cancellation.</param>
    public async Task SolvedAsync(Guid id, IReadOnlyList<string> problems, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.Schedules.Where(s => s.Id == id && s.Problem != null && problems.Contains(s.Problem)).ExecuteUpdateAsync(s => s.SetProperty(x => x.Problem, (string?)null), ct).ConfigureAwait(false);
    }

    /// <summary>The schedules about which somebody has to be told something.</summary>
    public async Task<IReadOnlyList<Schedule>> NoticesAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return [.. (await db.Schedules.AsNoTracking().Where(s => s.Notice != null).ToListAsync(ct).ConfigureAwait(false)).Select(Schedule.Of)];
    }

    /// <summary>They were told.</summary>
    public async Task ToldAsync(Guid id, string notice, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.Schedules.Where(s => s.Id == id && s.Notice == notice).ExecuteUpdateAsync(s => s.SetProperty(x => x.Notice, (string?)null), ct).ConfigureAwait(false);
    }

    /// <summary>Deletes a schedule and its reports that wait; those that are made stay with their readers.</summary>
    public async Task DeleteAsync(Guid id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.Schedules.Where(s => s.Id == id).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await db.Runs.Where(r => r.Schedule == id && r.Status == (short)ReportRunStatus.Queued).ExecuteDeleteAsync(ct).ConfigureAwait(false);
    }
}
