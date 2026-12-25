using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Automations.Internal.Storage;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Automations.Internal.History;

/// <summary>Which runs a list has.</summary>
/// <param name="Automations">Only runs of these; <see langword="null"/>: of any, also of those that are gone.</param>
/// <param name="Statuses">Only runs that stand like this.</param>
/// <param name="From">Only runs whose reason happened at this time or later.</param>
/// <param name="To">Only runs whose reason happened before this time.</param>
internal sealed record RunQuery(IReadOnlyCollection<Guid>? Automations, IReadOnlyList<RunStage>? Statuses = null, DateTimeOffset? From = null, DateTimeOffset? To = null);

/// <summary>The runs in the database (spec AUT §7.6).</summary>
internal interface IRunHistoryStore
{
    /// <summary>Up to where the log is in the tables.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Which <c>WP_AUT</c>, and its last record.</returns>
    Task<(int Generation, long Position)> PositionAsync(CancellationToken ct);

    /// <summary>Changes rows and the position together.</summary>
    /// <param name="from">Where the tables must be now.</param>
    /// <param name="to">Where they are afterwards.</param>
    /// <param name="rows">The rows the change needs.</param>
    /// <param name="nameOf">The name of an automation now.</param>
    /// <param name="change">The change.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Whether it was done; else another node writes them.</returns>
    Task<bool> ApplyAsync((int Generation, long Position) from, (int Generation, long Position) to, IReadOnlyCollection<Guid> rows, Func<AutomationId, string> nameOf, Action<RunFold> change,
        CancellationToken ct);

    /// <summary>Lists runs, the newest first.</summary>
    /// <param name="query">Which ones.</param>
    /// <param name="page">The page.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The runs, or <c>common.cursor.invalid</c>.</returns>
    Task<Result<Page<RunRow>>> QueryAsync(RunQuery query, PageRequest page, CancellationToken ct);

    /// <summary>Reads a run.</summary>
    /// <param name="id">The run.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The run with its steps in their order, or <see langword="null"/>.</returns>
    Task<(RunRow Run, IReadOnlyList<RunStepRow> Steps)?> FindAsync(Guid id, CancellationToken ct);

    /// <summary>The runs that have not ended and began before a time.</summary>
    /// <param name="before">The time.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The runs.</returns>
    Task<IReadOnlyList<Guid>> UnfinishedAsync(DateTimeOffset before, CancellationToken ct);

    /// <summary>Ends runs of which the log has no end.</summary>
    /// <param name="runs">The runs.</param>
    /// <param name="error">Why.</param>
    /// <param name="at">When.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    Task EndAsync(IReadOnlyCollection<Guid> runs, string error, DateTimeOffset at, CancellationToken ct);

    /// <summary>Deletes runs that ended before a time.</summary>
    /// <param name="before">The time.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>How many.</returns>
    Task<int> DeleteAsync(DateTimeOffset before, CancellationToken ct);
}

/// <summary>The runs in the database.</summary>
/// <param name="factory">The context factory.</param>
internal sealed class RunHistoryStore(IDbContextFactory<AutomationsDbContext> factory) : IRunHistoryStore
{
    private const int CursorVersion = 1;

    /// <inheritdoc />
    public async Task<(int Generation, long Position)> PositionAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.History.AsNoTracking().FirstOrDefaultAsync(ct).ConfigureAwait(false) is { } row ? (row.Generation, row.Position) : default;
    }

    /// <inheritdoc />
    public async Task<bool> ApplyAsync((int Generation, long Position) from, (int Generation, long Position) to, IReadOnlyCollection<Guid> rows, Func<AutomationId, string> nameOf,
        Action<RunFold> change, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(change);
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

        // Changing the position first takes its lock: of two nodes that write for a moment, the second one finds another position and changes nothing.
        if (await db.History.Where(h => h.Generation == from.Generation && h.Position == from.Position)
            .ExecuteUpdateAsync(s => s.SetProperty(h => h.Generation, to.Generation).SetProperty(h => h.Position, to.Position), ct).ConfigureAwait(false) == 0)
        {
            return false;
        }

        var fold = new RunFold(await db.Runs.AsTracking().Where(r => rows.Contains(r.Id)).ToListAsync(ct).ConfigureAwait(false),
            await db.RunSteps.AsTracking().Where(s => rows.Contains(s.RunId)).ToListAsync(ct).ConfigureAwait(false), nameOf);
        change(fold);
        db.Runs.AddRange(fold.NewRuns);
        db.RunSteps.AddRange(fold.NewSteps);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc />
    public async Task<Result<Page<RunRow>>> QueryAsync(RunQuery query, PageRequest page, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(page);
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var runs = db.Runs.AsNoTracking();
        if (query.Automations is { } automations)
        {
            runs = runs.Where(r => automations.Contains(r.AutomationId));
        }

        if (query.Statuses is { } statuses)
        {
            runs = runs.Where(r => statuses.Contains(r.Status));
        }

        if (query.From is { } from)
        {
            runs = runs.Where(r => r.RequestedAt >= from);
        }

        if (query.To is { } to)
        {
            runs = runs.Where(r => r.RequestedAt < to);
        }

        if (page.Cursor is { } cursor)
        {
            if (!CursorCodec.Decode(cursor, CursorVersion).TryGetValue(out var decoded, out var error))
            {
                return error;
            }

            if (decoded.KeyValues is not [{ ValueKind: JsonValueKind.String } key] || !key.TryGetDateTimeOffset(out var at))
            {
                return CommonErrors.CursorInvalid();
            }

            var last = decoded.LastId;
            at = at.ToUniversalTime();
            runs = runs.Where(r => r.RequestedAt < at || (r.RequestedAt == at && r.Id < last));
        }

        var found = await runs.OrderByDescending(r => r.RequestedAt).ThenByDescending(r => r.Id).Take(page.Limit + 1).ToListAsync(ct).ConfigureAwait(false);
        var items = found.Take(page.Limit).ToList();
        return new Page<RunRow>(items, found.Count > page.Limit ? CursorCodec.Encode(CursorVersion, [items[^1].RequestedAt], items[^1].Id) : null);
    }

    /// <inheritdoc />
    public async Task<(RunRow Run, IReadOnlyList<RunStepRow> Steps)?> FindAsync(Guid id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Runs.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct).ConfigureAwait(false) is { } run
            ? (run, await db.RunSteps.AsNoTracking().Where(s => s.RunId == id).OrderBy(s => s.Number).ToListAsync(ct).ConfigureAwait(false))
            : null;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Guid>> UnfinishedAsync(DateTimeOffset before, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Runs.Where(r => r.FinishedAt == null && r.RequestedAt < before).Select(r => r.Id).ToListAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task EndAsync(IReadOnlyCollection<Guid> runs, string error, DateTimeOffset at, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.RunSteps.Where(s => runs.Contains(s.RunId) && s.CompletedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.CompletedAt, at).SetProperty(x => x.Error, error), ct).ConfigureAwait(false);
        await db.Runs.Where(r => runs.Contains(r.Id) && r.FinishedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.FinishedAt, at).SetProperty(r => r.Error, error).SetProperty(r => r.Status, RunStage.Failed), ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<int> DeleteAsync(DateTimeOffset before, CancellationToken ct)
    {
        // Their steps go with them (foreign key).
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Runs.Where(r => r.FinishedAt < before).ExecuteDeleteAsync(ct).ConfigureAwait(false);
    }
}
