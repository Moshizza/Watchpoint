using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Files.Contracts;
using Watchpoint.Files.Internal.Blobs;
using Watchpoint.Files.Internal.Storage;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using FileInfo = Watchpoint.Files.Contracts.FileInfo;

namespace Watchpoint.Files.Internal.Uploads;

/// <summary>What a resumable upload announces.</summary>
internal sealed record NewUpload(string Name, string Category, long Size, string? Sha256 = null, string? ContentType = null, UploadTarget? Target = null);

/// <summary>A session as its owner sees it; <see cref="Received"/> holds <c>[first, last]</c> byte ranges.</summary>
internal sealed record UploadSession(Guid UploadId, string Category, long Size, long ChunkSize, DateTimeOffset ExpiresAt,
    IReadOnlyList<long[]> Received, UploadTarget? Target, Guid? FileId);

/// <summary>Resumable uploads (spec FIL §6.1). A session belongs to the user who made it and to the node that holds its bytes.</summary>
internal sealed class UploadSessionService(IDbContextFactory<FilesDbContext> factory, LocalBlobStore blobs, FileStore store,
    IFileCategories categories, FilesSettings settings, TimeProvider time)
{
    public const long ChunkSize = 8 * 1024 * 1024;
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);
    private const int MaxOpenPerUser = 20;

    public async Task<Result<UploadSession>> CreateAsync(NewUpload upload, UserId user, CancellationToken ct)
    {
        if (categories.Find(upload.Category) is not { } category)
        {
            return Error.Unprocessable(FileErrors.CategoryUnknown, ("category", upload.Category));
        }

        if (upload.Size < 1 || upload.Size > category.MaxFileBytes)
        {
            return Error.Unprocessable(FileErrors.SizeTooLarge, ("limit", category.MaxFileBytes));
        }

        if (string.IsNullOrWhiteSpace(upload.Name) || upload.Name.Length > 1024
            || upload.Sha256 is { } sha && (sha.Length != 64 || !sha.All(char.IsAsciiHexDigit)))
        {
            return Error.Create(ErrorKind.Validation, "common.value.invalid_format", ("field", "upload"));
        }

        if (!blobs.HasRoomFor(upload.Size))
        {
            return Error.Unavailable(FileErrors.DiskFull);
        }

        var now = time.GetUtcNow();
        var row = new UploadRecord
        {
            Id = Guid.CreateVersion7(),
            Name = upload.Name,
            Category = category.Code,
            ContentType = upload.ContentType,
            Size = upload.Size,
            Sha256 = upload.Sha256,
            CreatedBy = user.Value,
            CreatedAt = now,
            ExpiresAt = now + Lifetime,
            Target = upload.Target is null ? null : JsonSerializer.Serialize(upload.Target),
            Node = settings.Node.Value,
        };
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        if (await store.CheckQuotaAsync(db, category, upload.Size, null, ct).ConfigureAwait(false) is { } full)
        {
            return full;
        }

        if (await db.Uploads.CountAsync(u => u.CreatedBy == user.Value && u.ExpiresAt > now && u.FileId == null, ct).ConfigureAwait(false) >= MaxOpenPerUser)
        {
            return Error.Unprocessable(FileErrors.UploadTooMany, ("max", MaxOpenPerUser));
        }

        db.Uploads.Add(row);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return ToSession(row);
    }

    public async Task<Result<UploadSession>> GetAsync(Guid id, UserId user, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var found = await FindAsync(db, id, user, ct).ConfigureAwait(false);
        return found.TryGetValue(out var row, out var error) ? ToSession(row) : error;
    }

    public async Task<Result<UploadSession>> WriteAsync(Guid id, UserId user, long first, long last, long total, Stream content, CancellationToken ct)
    {
        UploadRecord row;
        await using (var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false))
        {
            var found = await FindAsync(db, id, user, ct).ConfigureAwait(false);
            if (!found.TryGetValue(out var session, out var error))
            {
                return error;
            }

            row = session;
        }

        if (row.Completing || row.FileId is not null || total != row.Size || first < 0 || last < first || last >= row.Size || last - first + 1 > ChunkSize)
        {
            return Error.Unprocessable(FileErrors.UploadRangeInvalid);
        }

        var written = await blobs.WriteChunkAsync(row.Id, first, last - first + 1, content, ct).ConfigureAwait(false);
        if (!written.IsSuccess)
        {
            return written.Error;
        }

        await using var update = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var transaction = await update.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        if (await LockAsync(update, id, ct).ConfigureAwait(false) == 0)
        {
            return Error.NotFound(FileErrors.UploadNotFound);
        }

        var current = await update.Uploads.SingleAsync(u => u.Id == id, ct).ConfigureAwait(false);
        current.Received = JsonSerializer.Serialize(Merge(Ranges(current.Received), first, last));
        await update.Uploads.Where(u => u.Id == id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Received, current.Received), ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return ToSession(current);
    }

    /// <summary>Forgets a session and what it assembled, freeing its reservation; a file it became stays.</summary>
    public async Task<Result> CancelAsync(Guid id, UserId user, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var found = await FindAsync(db, id, user, ct).ConfigureAwait(false);
        if (!found.TryGetValue(out _, out var error))
        {
            return error;
        }

        // In one statement, so that no completion starts in between.
        if (await db.Uploads.Where(u => u.Id == id && !u.Completing).ExecuteDeleteAsync(ct).ConfigureAwait(false) == 0)
        {
            return Error.Conflict(FileErrors.UploadCompleting);
        }

        blobs.DeleteUpload(id);
        return Result.Success();
    }

    public async Task<Result<FileInfo>> CompleteAsync(Guid id, UserId user, CancellationToken ct)
    {
        UploadRecord row;
        await using (var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false))
        {
            var found = await FindAsync(db, id, user, ct).ConfigureAwait(false);
            if (!found.TryGetValue(out var session, out var error))
            {
                return error;
            }

            row = session;

            // The client lost the answer: it gets the same file.
            if (row.FileId is { } done1)
            {
                return await store.GetInfoAsync(Kernel.Ids.FileId.From(done1), ct).ConfigureAwait(false);
            }

            if (Ranges(row.Received) is not [[0, var end]] || end != row.Size - 1)
            {
                return Error.Unprocessable(FileErrors.UploadIncomplete);
            }

            // One completion at a time; chunks are refused from here.
            if (await db.Uploads.Where(u => u.Id == id && !u.Completing)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.Completing, true), ct).ConfigureAwait(false) == 0)
            {
                return Error.Conflict(FileErrors.UploadCompleting);
            }
        }

        Result<FileInfo>? stored = null;
        try
        {
            var target = row.Target is null ? null : JsonSerializer.Deserialize<UploadTarget>(row.Target);
            var file = new NewFile(row.Name, row.ContentType, row.Category, user, null, InitialReference: target is null
                ? null
                : new FileRef(default, target.OwnerModule, target.EntityType, target.EntityId, target.Role));
            var assembled = File.OpenRead(blobs.UploadPath(row.Id));
            await using (assembled.ConfigureAwait(false))
            {
                stored = await store.PutAsync(file, assembled, row.Sha256, row.Id, ct).ConfigureAwait(false);
            }

            return stored.Value;
        }
        finally
        {
            await using var db = await factory.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false);
            if (stored is { IsSuccess: true })
            {
                // The row stays until it expires, with the file it became.
                await db.Uploads.Where(u => u.Id == id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Completing, false), CancellationToken.None)
                    .ConfigureAwait(false);
                blobs.DeleteUpload(id);
            }
            else if (stored is { IsSuccess: false } refused
                && refused.Error.Code.Value is not (FileErrors.DiskFull or FileErrors.ScannerUnavailable or FileErrors.QuotaExceeded))
            {
                // What the bytes are cannot be mended; time or an administrator can mend the rest, which keeps the session.
                await db.Uploads.Where(u => u.Id == id).ExecuteDeleteAsync(CancellationToken.None).ConfigureAwait(false);
                blobs.DeleteUpload(id);
            }
            else
            {
                await db.Uploads.Where(u => u.Id == id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Completing, false), CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
    }

    /// <summary>A completion cut off by a restart may be asked again.</summary>
    public async Task ReopenAsync(CancellationToken ct)
    {
        var node = settings.Node.Value;
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.Uploads.Where(u => u.Node == node && u.Completing)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.Completing, false), ct).ConfigureAwait(false);
    }

    private static Task<int> LockAsync(FilesDbContext db, Guid id, CancellationToken ct) =>
        db.Uploads.Where(u => u.Id == id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Revision, u => u.Revision + 1), ct);

    private async Task<Result<UploadRecord>> FindAsync(FilesDbContext db, Guid id, UserId user, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var row = await db.Uploads.SingleOrDefaultAsync(u => u.Id == id && u.CreatedBy == user.Value && u.ExpiresAt > now, ct).ConfigureAwait(false);
        if (row is null)
        {
            return Error.NotFound(FileErrors.UploadNotFound);
        }

        return row.Node == settings.Node.Value
            ? row
            : Error.Unavailable(FileErrors.BlobElsewhere, ("node", NodeId.From(row.Node).ToString()));
    }

    private static List<long[]> Ranges(string json) => JsonSerializer.Deserialize<List<long[]>>(json)!;

    private static List<long[]> Merge(List<long[]> ranges, long first, long last)
    {
        List<long[]> merged = [];
        foreach (var range in ranges.Append([first, last]).OrderBy(r => r[0]))
        {
            if (merged.Count > 0 && range[0] <= merged[^1][1] + 1)
            {
                merged[^1][1] = Math.Max(merged[^1][1], range[1]);
            }
            else
            {
                merged.Add([range[0], range[1]]);
            }
        }

        return merged;
    }

    private static UploadSession ToSession(UploadRecord row) => new(row.Id, row.Category, row.Size, ChunkSize, row.ExpiresAt, Ranges(row.Received),
        row.Target is null ? null : JsonSerializer.Deserialize<UploadTarget>(row.Target), row.FileId);
}
