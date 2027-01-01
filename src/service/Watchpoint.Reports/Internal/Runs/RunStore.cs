using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Reports.Contracts;
using Watchpoint.Reports.Internal.Model;
using Watchpoint.Reports.Internal.Storage;

namespace Watchpoint.Reports.Internal.Runs;

/// <summary>The runs of reports in the database (spec RPT §9).</summary>
internal sealed class RunStore(IDbContextFactory<ReportsDbContext> factory)
{
    public async Task AddAsync(RunRecord run, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        db.Runs.Add(run);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>A node begins to make a run.</summary>
    /// <returns><see langword="false"/> when it does not wait any more.</returns>
    public async Task<bool> StartedAsync(RunRecord run, Guid node, DateTimeOffset at, CancellationToken ct)
    {
        var (id, attempt) = (run.Id, run.Attempt + 1);
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var taken = await db.Runs.Where(r => r.Id == id && r.Status == (short)ReportRunStatus.Queued).ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, (short)ReportRunStatus.Running)
            .SetProperty(r => r.StartedAt, at).SetProperty(r => r.Node, node).SetProperty(r => r.Attempt, attempt), ct).ConfigureAwait(false) == 1;
        if (taken)
        {
            run.Attempt = attempt;
        }

        return taken;
    }

    /// <summary>A run ended; nothing changes when another node has begun it again meanwhile.</summary>
    public async Task FinishedAsync(RunRecord run, DateTimeOffset at, IReadOnlyList<ReportOutput>? outputs, long rows, string? error, CancellationToken ct)
    {
        var status = (short)(outputs is null ? ReportRunStatus.Failed : ReportRunStatus.Succeeded);
        var (id, attempt) = (run.Id, run.Attempt);
        var json = JsonSerializer.Serialize([.. outputs ?? []], ReportJson.Default.ListReportOutput);
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.Runs.Where(r => r.Id == id && r.Attempt == attempt && r.FinishedAt == null).ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, status).SetProperty(r => r.FinishedAt, at).SetProperty(r => r.Outputs, json)
            .SetProperty(r => r.Rows, rows).SetProperty(r => r.Error, error), ct).ConfigureAwait(false);
    }

    /// <summary>Ends the runs this node was making for people when it stopped, and forgets those whose files are gone.</summary>
    public async Task CleanAsync(Guid node, DateTimeOffset now, TimeSpan retention, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.Runs.Where(r => r.Node == node && r.FinishedAt == null && r.Schedule == null).ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, (short)ReportRunStatus.Failed)
            .SetProperty(r => r.FinishedAt, now).SetProperty(r => r.Error, ReportErrors.InterruptedCode), ct).ConfigureAwait(false);
        await PurgeAsync(now, retention, ct).ConfigureAwait(false);
    }

    public async Task PurgeAsync(DateTimeOffset now, TimeSpan retention, CancellationToken ct)
    {
        var before = now - retention;
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.Runs.Where(r => r.QueuedAt < before).ExecuteDeleteAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Adds the runs of one time of a schedule, all or none.</summary>
    /// <returns>The runs of that time: these, or those another node added before.</returns>
    public async Task<IReadOnlyList<Guid>> AddScheduledAsync(IReadOnlyList<RunRecord> rows, CancellationToken ct)
    {
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
            db.Runs.AddRange(rows);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return [.. rows.Select(r => r.Id)];
        }
        catch (DbUpdateException)
        {
            // The index on schedule, time and reader lets only one node in.
            if (await OfTimeAsync(rows[0].Schedule!.Value, rows[0].ScheduledAt!.Value, ct).ConfigureAwait(false) is { Count: > 0 } known)
            {
                return known;
            }

            throw;
        }
    }

    /// <summary>The runs of one time of a schedule.</summary>
    public async Task<IReadOnlyList<Guid>> OfTimeAsync(Guid schedule, DateTimeOffset at, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Runs.Where(r => r.Schedule == schedule && r.ScheduledAt == at).Select(r => r.Id).ToListAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The latest runs of a schedule.</summary>
    public async Task<IReadOnlyList<RunRecord>> OfScheduleAsync(Guid schedule, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Runs.AsNoTracking().Where(r => r.Schedule == schedule).OrderByDescending(r => r.Id).Take(100).ToListAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Whether runs of a schedule are not made yet.</summary>
    public async Task<bool> IsBusyAsync(Guid schedule, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Runs.AnyAsync(r => r.Schedule == schedule && r.FinishedAt == null, ct).ConfigureAwait(false);
    }

    /// <summary>The run of a schedule that waits the longest.</summary>
    public async Task<RunRecord?> NextScheduledAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Runs.AsNoTracking().Where(r => r.Schedule != null && r.Status == (short)ReportRunStatus.Queued).OrderBy(r => r.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The runs of schedules that ended and about which nobody was told yet, the oldest first.</summary>
    public async Task<IReadOnlyList<RunRecord>> UndeliveredAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Runs.AsNoTracking().Where(r => r.Schedule != null && r.DeliveredAt == null && r.FinishedAt != null).OrderBy(r => r.FinishedAt).Take(100).ToListAsync(ct).ConfigureAwait(false);
    }

    public async Task DeliveredAsync(Guid id, DateTimeOffset at, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.Runs.Where(r => r.Id == id).ExecuteUpdateAsync(s => s.SetProperty(r => r.DeliveredAt, at), ct).ConfigureAwait(false);
    }

    /// <summary>The runs that ended and wait for their export folder, the oldest first.</summary>
    public async Task<IReadOnlyList<RunRecord>> ToExportAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Runs.AsNoTracking().Where(r => r.ToExport && r.FinishedAt != null).OrderBy(r => r.FinishedAt).ToListAsync(ct).ConfigureAwait(false);
    }

    /// <summary>A run is in its folder, or will not be.</summary>
    public async Task ExportedAsync(Guid id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.Runs.Where(r => r.Id == id).ExecuteUpdateAsync(s => s.SetProperty(r => r.ToExport, false), ct).ConfigureAwait(false);
    }

    /// <summary>The runs of schedules a node was making when it stopped wait again; those begun too often end.</summary>
    public async Task RequeueAsync(int maxAttempts, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var cut = db.Runs.Where(r => r.Schedule != null && r.Status == (short)ReportRunStatus.Running);
        await cut.Where(r => r.Attempt >= maxAttempts).ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, (short)ReportRunStatus.Failed)
            .SetProperty(r => r.FinishedAt, now).SetProperty(r => r.Error, ReportErrors.InterruptedCode), ct).ConfigureAwait(false);
        await cut.ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, (short)ReportRunStatus.Queued), ct).ConfigureAwait(false);
    }

    public async Task<RunRecord?> FindAsync(Guid id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Runs.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct).ConfigureAwait(false);
    }

    /// <summary>The runs, newest first.</summary>
    /// <param name="reader">Of whom; <see langword="null"/> for all.</param>
    /// <param name="page">The page.</param>
    /// <param name="ct">Cancellation.</param>
    public async Task<Result<Page<RunRecord>>> ListAsync(UserId? reader, PageRequest page, CancellationToken ct)
    {
        Guid? after = null;
        if (page.Cursor is { } cursor)
        {
            if (!Guid.TryParseExact(cursor, "N", out var id))
            {
                return CommonErrors.CursorInvalid();
            }

            after = id;
        }

        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var query = db.Runs.AsNoTracking();
        if (reader is { } own)
        {
            query = query.Where(r => r.Reader == own.Value);
        }

        if (after is { } last)
        {
            // The ids grow with time.
            query = query.Where(r => r.Id < last);
        }

        var rows = await query.OrderByDescending(r => r.Id).Take(page.Limit + 1).ToListAsync(ct).ConfigureAwait(false);
        return new Page<RunRecord>([.. rows.Take(page.Limit)], rows.Count > page.Limit ? rows[page.Limit - 1].Id.ToString("N") : null);
    }
}
