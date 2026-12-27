using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Video.Contracts;
using Watchpoint.Video.Internal.Storage;

namespace Watchpoint.Video.Internal.Exports;

/// <summary>The exports in the database. Every change names the state it starts from: a node that lost the connection meanwhile changes nothing.</summary>
internal sealed class ExportStore(IDbContextFactory<VideoDbContext> factory)
{
    private const string SerializationFailure = "40001";

    /// <summary>How many exports of a person did not end.</summary>
    public async Task<int> CountOpenAsync(UserId requester, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Exports.CountAsync(e => e.Requester == requester.Value && e.FinishedAt == null, ct).ConfigureAwait(false);
    }

    public async Task AddAsync(ExportRecord export, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        db.Exports.Add(export);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task<ExportRecord?> FindAsync(Guid id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Exports.AsNoTracking().FirstOrDefaultAsync(e => e.Id == id, ct).ConfigureAwait(false);
    }

    /// <summary>Those that did not end, and those whose password is still there; the oldest first.</summary>
    public async Task<List<ExportRecord>> OpenAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Exports.AsNoTracking().Where(e => e.FinishedAt == null || e.Password != null).OrderBy(e => e.Id).ToListAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The exports of a person, the newest first.</summary>
    public async Task<Result<Page<ExportRecord>>> ListAsync(UserId requester, PageRequest page, CancellationToken ct)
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
        var query = db.Exports.AsNoTracking().Where(e => e.Requester == requester.Value);
        if (after is { } last)
        {
            query = query.Where(e => e.Id < last);
        }

        var rows = await query.OrderByDescending(e => e.Id).Take(page.Limit + 1).ToListAsync(ct).ConfigureAwait(false);
        return new Page<ExportRecord>([.. rows.Take(page.Limit)], rows.Count > page.Limit ? rows[page.Limit - 1].Id.ToString("N") : null);
    }

    /// <summary>Takes one that waits. The person may have <paramref name="most"/> running, on whichever node.</summary>
    /// <returns><see langword="false"/> when it does not wait any more, or has to wait longer.</returns>
    public async Task<bool> ClaimAsync(ExportRecord export, int most, DateTimeOffset at, CancellationToken ct)
    {
        var (id, requester) = (export.Id, export.Requester);
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);

            // Two nodes that count at the same moment: the database lets only one of them through.
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct).ConfigureAwait(false);
            if (await db.Exports.CountAsync(e => e.Requester == requester && (e.State == CameraExportState.Starting || e.State == CameraExportState.Running), ct).ConfigureAwait(false) >= most
                || await db.Exports.Where(e => e.Id == id && e.State == CameraExportState.Waiting)
                    .ExecuteUpdateAsync(s => s.SetProperty(e => e.State, CameraExportState.Starting).SetProperty(e => e.StartedAt, at), ct).ConfigureAwait(false) != 1)
            {
                return false;
            }

            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when ((ex as DbException ?? ex.InnerException as DbException)?.SqlState == SerializationFailure)
        {
            return false;
        }
    }

    /// <summary>Somebody decides: only one can.</summary>
    /// <returns><see langword="false"/> when it does not wait for that any more.</returns>
    public Task<bool> DecideAsync(Guid id, UserId approver, string? reason, CancellationToken ct) =>
        ChangeAsync(id, CameraExportState.AwaitingApproval, db => db.Where(e => e.Approver == null).ExecuteUpdateAsync(s => s.SetProperty(e => e.Approver, approver.Value).SetProperty(e => e.DecisionReason, reason), ct), ct);

    /// <summary>The decision could not be recorded: it did not happen.</summary>
    public Task<bool> UndecidedAsync(Guid id, CancellationToken ct) =>
        ChangeAsync(id, CameraExportState.AwaitingApproval, db => db.ExecuteUpdateAsync(s => s.SetProperty(e => e.Approver, (Guid?)null).SetProperty(e => e.DecisionReason, (string?)null), ct), ct);

    /// <summary>It was approved, and waits for its turn.</summary>
    public Task<bool> ApprovedAsync(Guid id, CancellationToken ct) =>
        ChangeAsync(id, CameraExportState.AwaitingApproval, db => db.ExecuteUpdateAsync(s => s.SetProperty(e => e.State, CameraExportState.Waiting), ct), ct);

    /// <summary>The system has begun.</summary>
    public Task<bool> BegunAsync(Guid id, string handle, CancellationToken ct) =>
        ChangeAsync(id, CameraExportState.Starting, db => db.ExecuteUpdateAsync(s => s.SetProperty(e => e.State, CameraExportState.Running).SetProperty(e => e.Handle, handle), ct), ct);

    public Task<bool> ProgressAsync(Guid id, int progress, CancellationToken ct) =>
        ChangeAsync(id, CameraExportState.Running, db => db.ExecuteUpdateAsync(s => s.SetProperty(e => e.Progress, progress), ct), ct);

    /// <summary>Its file is fetched once more.</summary>
    public Task<bool> FetchingAsync(Guid id, CancellationToken ct) =>
        ChangeAsync(id, CameraExportState.Running, db => db.ExecuteUpdateAsync(s => s.SetProperty(e => e.Attempts, e => e.Attempts + 1), ct), ct);

    public Task<bool> ReadyAsync(Guid id, Files.Contracts.FileInfo file, DateTimeOffset at, CancellationToken ct) =>
        ChangeAsync(id, CameraExportState.Running, db => db.ExecuteUpdateAsync(s => s.SetProperty(e => e.State, CameraExportState.Ready).SetProperty(e => e.FinishedAt, at).SetProperty(e => e.Progress, 100)
            .SetProperty(e => e.File, file.Id.Value).SetProperty(e => e.Name, file.Name).SetProperty(e => e.Bytes, file.Size).SetProperty(e => e.Sha256, file.Sha256), ct), ct);

    /// <summary>The second person refused it.</summary>
    /// <returns><see langword="false"/> when it had ended before.</returns>
    public Task<bool> RejectedAsync(Guid id, DateTimeOffset at, CancellationToken ct) =>
        ChangeAsync(id, CameraExportState.AwaitingApproval, db => db.ExecuteUpdateAsync(s => s.SetProperty(e => e.State, CameraExportState.Failed).SetProperty(e => e.FinishedAt, at)
            .SetProperty(e => e.Error, VideoErrors.ExportRejected), ct), ct);

    /// <summary>It ends without a file. A decision that took no effect until then is none.</summary>
    /// <returns><see langword="false"/> when it had ended before, or is not <paramref name="only"/> any more.</returns>
    public async Task<bool> EndAsync(Guid id, CameraExportState state, string? error, DateTimeOffset at, CancellationToken ct, CameraExportState? only = null)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Exports.Where(e => e.Id == id && e.FinishedAt == null && (only == null || e.State == only))
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.State, state).SetProperty(e => e.FinishedAt, at).SetProperty(e => e.Error, error)
                .SetProperty(e => e.Approver, e => e.State == CameraExportState.AwaitingApproval ? null : e.Approver)
                .SetProperty(e => e.DecisionReason, e => e.State == CameraExportState.AwaitingApproval ? null : e.DecisionReason), ct).ConfigureAwait(false) == 1;
    }

    public async Task PasswordGoneAsync(Guid id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.Exports.Where(e => e.Id == id).ExecuteUpdateAsync(s => s.SetProperty(e => e.Password, (Guid?)null), ct).ConfigureAwait(false);
    }

    private async Task<bool> ChangeAsync(Guid id, CameraExportState from, Func<IQueryable<ExportRecord>, Task<int>> change, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await change(db.Exports.Where(e => e.Id == id && e.State == from)).ConfigureAwait(false) == 1;
    }
}
