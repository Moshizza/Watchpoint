using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;

namespace Watchpoint.Synoptics.Internal.Storage;

/// <summary>A document as published.</summary>
internal sealed record StoredDocument(string Type, Guid Id, long Version, string Content, string? Summary = null)
{
    /// <summary>Gets the small picture of the background, written with the document; not read back with it.</summary>
    public byte[]? Thumbnail { get; init; }
}

/// <summary>A published plan without its document.</summary>
internal sealed record StoredSummary(Guid Id, long Version, string Summary);

/// <summary>Which publish of a plan is stored: the time too, so that a restored database is not mistaken for what was read before.</summary>
internal sealed record StoredStamp(Guid Id, long Version, DateTimeOffset UpdatedAt);

/// <summary>The published documents. Only publishing writes them, in its transaction.</summary>
internal interface ISynopticStore
{
    Task<StoredDocument?> LoadAsync(string type, Guid id, CancellationToken ct);

    /// <summary>Those of the documents that exist, with one query.</summary>
    Task<IReadOnlyList<StoredDocument>> LoadManyAsync(string type, IReadOnlyCollection<Guid> ids, CancellationToken ct);

    IAsyncEnumerable<StoredDocument> ListAsync(string type, CancellationToken ct);

    /// <summary>The summaries of published plans, without their documents: those of <paramref name="ids"/>, or all.</summary>
    Task<IReadOnlyList<StoredSummary>> SummariesAsync(IReadOnlyCollection<Guid>? ids, CancellationToken ct);

    /// <summary>Which publish of each plan is stored, without summaries or documents.</summary>
    Task<IReadOnlyList<StoredStamp>> StampsAsync(CancellationToken ct);

    Task<byte[]?> ThumbnailAsync(Guid id, CancellationToken ct);

    Task WriteAsync(IReadOnlyList<StoredDocument> upserts, IReadOnlyList<(string Type, Guid Id)> deletes, DbConnection connection, DbTransaction transaction,
        CancellationToken ct);
}

/// <summary>The documents in <c>wp_synoptics</c>. Nothing is cached: every node reads what is published.</summary>
internal sealed class SynopticStore(IDbContextFactory<SynopticsDbContext> factory, TimeProvider time) : ISynopticStore
{
    public async Task<StoredDocument?> LoadAsync(string type, Guid id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Documents.AsNoTracking().FirstOrDefaultAsync(d => d.Type == type && d.Id == id, ct).ConfigureAwait(false) is { } row
            ? new StoredDocument(row.Type, row.Id, row.Version, row.Content, row.Summary)
            : null;
    }

    public async Task<IReadOnlyList<StoredDocument>> LoadManyAsync(string type, IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var rows = await db.Documents.AsNoTracking().Where(d => d.Type == type && ids.Contains(d.Id)).ToListAsync(ct).ConfigureAwait(false);
        return [.. rows.Select(row => new StoredDocument(row.Type, row.Id, row.Version, row.Content, row.Summary))];
    }

    public async IAsyncEnumerable<StoredDocument> ListAsync(string type, [EnumeratorCancellation] CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await foreach (var row in db.Documents.AsNoTracking().Where(d => d.Type == type).OrderBy(d => d.Id).AsAsyncEnumerable().WithCancellation(ct).ConfigureAwait(false))
        {
            yield return new StoredDocument(row.Type, row.Id, row.Version, row.Content, row.Summary);
        }
    }

    public async Task<IReadOnlyList<StoredSummary>> SummariesAsync(IReadOnlyCollection<Guid>? ids, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var plans = db.Documents.AsNoTracking().Where(d => d.Type == SynopticTypes.Document && d.Summary != null);
        if (ids is not null)
        {
            plans = plans.Where(d => ids.Contains(d.Id));
        }

        return await plans.OrderBy(d => d.Id)
            .Select(d => new StoredSummary(d.Id, d.Version, d.Summary!)).ToListAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<StoredStamp>> StampsAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Documents.AsNoTracking().Where(d => d.Type == SynopticTypes.Document && d.Summary != null)
            .Select(d => new StoredStamp(d.Id, d.Version, d.UpdatedAt)).ToListAsync(ct).ConfigureAwait(false);
    }

    public async Task<byte[]?> ThumbnailAsync(Guid id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Documents.AsNoTracking().Where(d => d.Type == SynopticTypes.Document && d.Id == id).Select(d => d.Thumbnail).FirstOrDefaultAsync(ct).ConfigureAwait(false);
    }

    public async Task WriteAsync(IReadOnlyList<StoredDocument> upserts, IReadOnlyList<(string Type, Guid Id)> deletes, DbConnection connection,
        DbTransaction transaction, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        db.Database.SetDbConnection(connection, contextOwnsConnection: false);
        await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
        foreach (var (type, id) in deletes.Concat(upserts.Select(u => (u.Type, u.Id))))
        {
            await db.Documents.Where(d => d.Type == type && d.Id == id).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        }

        var now = time.GetUtcNow();
        db.Documents.AddRange(upserts.Select(u => new DocumentRow { Type = u.Type, Id = u.Id, Version = u.Version, Content = u.Content, Summary = u.Summary, Thumbnail = u.Thumbnail, UpdatedAt = now }));
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}
