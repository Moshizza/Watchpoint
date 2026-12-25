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

    public async Task StartedAsync(Guid id, DateTimeOffset at, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.Runs.Where(r => r.Id == id).ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, (short)ReportRunStatus.Running).SetProperty(r => r.StartedAt, at), ct).ConfigureAwait(false);
    }

    public async Task FinishedAsync(Guid id, DateTimeOffset at, IReadOnlyList<ReportOutput>? outputs, long rows, string? error, CancellationToken ct)
    {
        var status = (short)(outputs is null ? ReportRunStatus.Failed : ReportRunStatus.Succeeded);
        var json = JsonSerializer.Serialize([.. outputs ?? []], ReportJson.Default.ListReportOutput);
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.Runs.Where(r => r.Id == id).ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, status).SetProperty(r => r.FinishedAt, at).SetProperty(r => r.Outputs, json)
            .SetProperty(r => r.Rows, rows).SetProperty(r => r.Error, error), ct).ConfigureAwait(false);
    }

    /// <summary>Ends the runs this node was making when it stopped, and forgets those whose files are gone.</summary>
    public async Task CleanAsync(Guid node, DateTimeOffset now, TimeSpan retention, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.Runs.Where(r => r.Node == node && r.FinishedAt == null).ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, (short)ReportRunStatus.Failed)
            .SetProperty(r => r.FinishedAt, now).SetProperty(r => r.Error, ReportErrors.InterruptedCode), ct).ConfigureAwait(false);
        await PurgeAsync(now, retention, ct).ConfigureAwait(false);
    }

    public async Task PurgeAsync(DateTimeOffset now, TimeSpan retention, CancellationToken ct)
    {
        var before = now - retention;
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.Runs.Where(r => r.QueuedAt < before).ExecuteDeleteAsync(ct).ConfigureAwait(false);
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
