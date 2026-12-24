using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Watchpoint.Files.Contracts;
using Watchpoint.Files.Internal.Blobs;
using Watchpoint.Files.Internal.Storage;
using Watchpoint.Files.Internal.Validation;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using FileInfo = Watchpoint.Files.Contracts.FileInfo;

namespace Watchpoint.Files.Internal;

internal sealed class FileStore(IDbContextFactory<FilesDbContext> factory, LocalBlobStore blobs, IFileCategories categories,
    IFileReplicator replicator, FilesSettings settings, TimeProvider time, ILogger<FileStore> logger) : IFileStore, IFileReferences
{
    private const int MaxNameLength = 255;
    private const int MaxMetadataEntries = 20;
    private const int MaxMetadataLength = 1024;

    // Stored only once a validator has read them (FIL §6.3): none yet, so they are refused.
    private static readonly string[] _needValidator = ["image/svg+xml", "application/pdf"];

    public async Task<Result<FileInfo>> PutAsync(NewFile file, Stream content, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(content);
        var result = await StoreAsync(file, content, ct).ConfigureAwait(false);
        if (result.IsSuccess)
        {
            FilesLog.Stored(logger, result.Value.Id.Value, file.Category, result.Value.Size);
        }
        else if (result.Error.Code.Value == FileErrors.DiskFull)
        {
            FilesLog.DiskFull(logger);
        }
        else
        {
            FilesLog.Rejected(logger, result.Error.Code.Value);
        }

        return result;
    }

    public async Task<Result<FileInfo>> GetInfoAsync(FileId id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var row = await FindAsync(db, id, ct).ConfigureAwait(false);
        return row is null || categories.Find(row.Category) is not { } category ? NotFound(id) : ToInfo(row, category);
    }

    public async Task<Result<FileContent>> OpenAsync(FileId id, ByteRange? range, CancellationToken ct)
    {
        FileRecord? row;
        await using (var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false))
        {
            row = await FindAsync(db, id, ct).ConfigureAwait(false);
        }

        if (row is null || row.State != (short)FileState.Available || categories.Find(row.Category) is not { } category)
        {
            return NotFound(id);
        }

        var offset = range?.Offset ?? 0;
        if (range is not null && (offset < 0 || offset >= row.Size || range.Length < 1))
        {
            return Error.Unprocessable(FileErrors.RangeInvalid, ("size", row.Size));
        }

        var stream = blobs.TryOpen(row.Sha256) ?? await FetchAsync(row, ct).ConfigureAwait(false);
        if (stream is null)
        {
            return Unavailable(row);
        }

        var length = Math.Min(range?.Length ?? long.MaxValue, row.Size - offset);
        stream.Position = offset;
        return new FileContent(ToInfo(row, category), new BoundedStream(stream, length), offset, length);
    }

    public async Task<Result<FileInfo>> CopyAsync(FileId id, string targetCategory, string? newName, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var source = await FindAsync(db, id, ct).ConfigureAwait(false);
        if (source is null || source.State != (short)FileState.Available)
        {
            return NotFound(id);
        }

        if (categories.Find(targetCategory) is not { } category)
        {
            return Error.Unprocessable(FileErrors.CategoryUnknown, ("category", targetCategory));
        }

        if (source.Size > category.MaxFileBytes)
        {
            return Error.Unprocessable(FileErrors.SizeTooLarge, ("limit", category.MaxFileBytes));
        }

        if (!category.AllowedContentTypes.Contains(source.ContentType))
        {
            return Error.Unprocessable(FileErrors.TypeNotAllowed, ("type", source.ContentType));
        }

        var name = source.Name;
        if (newName is not null && !TryName(newName, out name))
        {
            return Invalid("name");
        }

        var row = NewRow(category, name, source.ContentType, source.Size, source.Sha256, source.CreatedBy, source.CreatedByModule,
            category.DefaultRetention, source.Metadata);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        if (await CheckQuotaAsync(db, category, row.Size, ct).ConfigureAwait(false) is { } full)
        {
            return full;
        }

        await db.LockBlobAsync(row.Node, row.Sha256, ct).ConfigureAwait(false);
        if (!blobs.Exists(row.Sha256))
        {
            return Unavailable(source);
        }

        db.Files.Add(row);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        var info = ToInfo(row, category);
        await replicator.OnStoredAsync(info, ct).ConfigureAwait(false);
        return info;
    }

    public async Task<Result> AddAsync(FileRef reference, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reference);
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        if (!await db.TryLockFileAsync(reference.File.Value, ct).ConfigureAwait(false))
        {
            return NotFound(reference.File);
        }

        var row = ToRecord(reference);
        var exists = await db.References.AnyAsync(r => r.FileId == row.FileId && r.OwnerModule == row.OwnerModule
            && r.EntityType == row.EntityType && r.EntityId == row.EntityId && r.Role == row.Role, ct).ConfigureAwait(false);
        if (!exists)
        {
            db.References.Add(row);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return Result.Success();
    }

    public async Task<Result> RemoveAsync(FileRef reference, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reference);
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var row = ToRecord(reference);
        await db.References.Where(r => r.FileId == row.FileId && r.OwnerModule == row.OwnerModule && r.EntityType == row.EntityType
            && r.EntityId == row.EntityId && r.Role == row.Role).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        return Result.Success();
    }

    public async Task<Result> ReplaceForEntityAsync(string ownerModule, string entityType, Guid entityId, IReadOnlyList<FileRef> references,
        DbConnection? connection, DbTransaction? transaction, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(ownerModule);
        ArgumentException.ThrowIfNullOrEmpty(entityType);
        ArgumentNullException.ThrowIfNull(references);
        if ((connection is null) != (transaction is null))
        {
            throw new ArgumentException("Give both the connection and the transaction, or neither.", nameof(transaction));
        }

        if (references.Any(r => r.OwnerModule != ownerModule || r.EntityType != entityType || r.EntityId != entityId))
        {
            throw new ArgumentException("Every reference must be of the entity.", nameof(references));
        }

        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        if (connection is not null)
        {
            db.Database.SetDbConnection(connection, contextOwnsConnection: false);
            await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
        }

        await using var own = connection is null ? await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false) : null;

        // In one order everywhere, so that two publications cannot block each other; all before anything changes.
        foreach (var file in references.Select(r => r.File).Distinct().OrderBy(f => f.Value))
        {
            if (!await db.TryLockFileAsync(file.Value, ct).ConfigureAwait(false))
            {
                return NotFound(file);
            }
        }

        await db.References.Where(r => r.OwnerModule == ownerModule && r.EntityType == entityType && r.EntityId == entityId)
            .ExecuteDeleteAsync(ct).ConfigureAwait(false);
        db.References.AddRange(references.Distinct().Select(ToRecord));
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        if (own is not null)
        {
            await own.CommitAsync(ct).ConfigureAwait(false);
        }

        return Result.Success();
    }

    public async Task<IReadOnlyList<FileRef>> GetAsync(FileId file, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var rows = await db.References.Where(r => r.FileId == file.Value).ToListAsync(ct).ConfigureAwait(false);
        return [.. rows.Select(r => new FileRef(file, r.OwnerModule, r.EntityType, r.EntityId, r.Role.Length == 0 ? null : r.Role))];
    }

    private async Task<Result<FileInfo>> StoreAsync(NewFile file, Stream content, CancellationToken ct)
    {
        if (categories.Find(file.Category) is not { } category)
        {
            return Error.Unprocessable(FileErrors.CategoryUnknown, ("category", file.Category));
        }

        if (!TryName(file.Name, out var name))
        {
            return Invalid("name");
        }

        var metadata = file.Metadata ?? new Dictionary<string, string>();
        if (metadata.Count > MaxMetadataEntries || metadata.Any(e => e.Key.Length + e.Value.Length > MaxMetadataLength))
        {
            return Invalid("metadata");
        }

        var declared = file.ContentType?.Split(';')[0].Trim().ToLowerInvariant();
        if (declared is not null && (!category.AllowedContentTypes.Contains(declared) || _needValidator.Contains(declared)))
        {
            return Error.Unprocessable(FileErrors.TypeNotAllowed, ("type", declared));
        }

        // Refused before a byte is read when the length is known.
        if (content.CanSeek)
        {
            var length = content.Length - content.Position;
            if (length > category.MaxFileBytes)
            {
                return Error.Unprocessable(FileErrors.SizeTooLarge, ("limit", category.MaxFileBytes));
            }

            if (!blobs.HasRoomFor(length))
            {
                return Error.Unavailable(FileErrors.DiskFull);
            }
        }

        var sniffer = new ContentSniffer();
        var written = await blobs.WriteTempAsync(content, category.MaxFileBytes, sniffer.Append, ct).ConfigureAwait(false);
        if (!written.TryGetValue(out var temp, out var error))
        {
            return error;
        }

        using (temp)
        {
            sniffer.Complete();
            var type = declared ?? sniffer.Detect();
            if (type is null || !category.AllowedContentTypes.Contains(type) || _needValidator.Contains(type))
            {
                return Error.Unprocessable(FileErrors.TypeNotAllowed, ("type", type));
            }

            if (!sniffer.Matches(type))
            {
                return Error.Unprocessable(FileErrors.TypeMismatch, ("type", type));
            }

            var row = NewRow(category, name, type, temp.Size, temp.Sha256, file.CreatedBy?.Value, file.CreatedByModule,
                file.Retention ?? category.DefaultRetention, JsonSerializer.Serialize(metadata));
            await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
            await using (var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false))
            {
                if (await CheckQuotaAsync(db, category, row.Size, ct).ConfigureAwait(false) is { } full)
                {
                    return full;
                }

                // Under the blob's lock the collector cannot remove it between the rename and the row. A crash leaves at most
                // a blob without a row, which the collector removes.
                await db.LockBlobAsync(row.Node, row.Sha256, ct).ConfigureAwait(false);
                blobs.Commit(temp);
                db.Files.Add(row);
                if (file.InitialReference is { } reference)
                {
                    db.References.Add(ToRecord(reference with { File = FileId.From(row.Id) }));
                }

                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                await transaction.CommitAsync(ct).ConfigureAwait(false);
            }

            var info = ToInfo(row, category);
            await replicator.OnStoredAsync(info, ct).ConfigureAwait(false);
            return info;
        }
    }

    private async Task<Error?> CheckQuotaAsync(FilesDbContext db, FileCategory category, long size, CancellationToken ct)
    {
        await db.LockCategoryAsync(category.Code, ct).ConfigureAwait(false);
        var quota = settings.Quotas.TryGetValue(category.Code, out var configured) ? configured : category.QuotaBytes;
        if (quota is not { } limit)
        {
            return null;
        }

        var used = await db.Files.Where(f => f.Category == category.Code && f.State != (short)FileState.Deleted)
            .SumAsync(f => f.Size, ct).ConfigureAwait(false);
        return used + size > limit ? Error.Unprocessable(FileErrors.QuotaExceeded, ("limit", limit)) : null;
    }

    // Another node's content, verified against the hash before it is kept.
    private async Task<FileStream?> FetchAsync(FileRecord row, CancellationToken ct)
    {
        var remote = await replicator.FetchMissingAsync(row.Sha256, ct).ConfigureAwait(false);
        if (remote is null)
        {
            return null;
        }

        await using (remote.ConfigureAwait(false))
        {
            var written = await blobs.WriteTempAsync(remote, row.Size, null, ct).ConfigureAwait(false);
            if (!written.TryGetValue(out var temp, out _))
            {
                return null;
            }

            using (temp)
            {
                if (temp.Sha256 != row.Sha256)
                {
                    return null;
                }

                blobs.Commit(temp);
            }
        }

        return blobs.TryOpen(row.Sha256);
    }

    private Error Unavailable(FileRecord row)
    {
        if (row.Node != settings.Node.Value)
        {
            return Error.Unavailable(FileErrors.BlobElsewhere, ("node", NodeId.From(row.Node).ToString()));
        }

        FilesLog.BlobMissing(logger, row.Id);
        return Error.Unavailable(FileErrors.BlobMissing);
    }

    private FileRecord NewRow(FileCategory category, string name, string type, long size, string sha256, Guid? createdBy,
        string? createdByModule, TimeSpan? retention, string metadata)
    {
        var now = time.GetUtcNow();
        return new FileRecord
        {
            Id = FileId.New().Value,
            Name = name,
            ContentType = type,
            Size = size,
            Sha256 = sha256,
            Category = category.Code,
            CreatedBy = createdBy,
            CreatedByModule = createdByModule,
            CreatedAt = now,
            ExpiresAt = now + retention,
            Metadata = metadata,
            State = (short)FileState.Available,
            Node = settings.Node.Value,
        };
    }

    private static async Task<FileRecord?> FindAsync(FilesDbContext db, FileId id, CancellationToken ct) =>
        await db.Files.SingleOrDefaultAsync(f => f.Id == id.Value && f.State != (short)FileState.Deleted, ct).ConfigureAwait(false);

    // The name is shown and offered at download; it never becomes a path. Either separator counts on every system.
    private static bool TryName(string given, out string name)
    {
        name = given[(given.LastIndexOfAny(['/', '\\']) + 1)..].Trim();
        return name.Length is > 0 and <= MaxNameLength && name is not ("." or "..") && !name.Any(char.IsControl);
    }

    private static FileRefRecord ToRecord(FileRef r) =>
        new() { FileId = r.File.Value, OwnerModule = r.OwnerModule, EntityType = r.EntityType, EntityId = r.EntityId, Role = r.Role ?? string.Empty };

    private static FileInfo ToInfo(FileRecord row, FileCategory category) => new(FileId.From(row.Id), row.Name, row.ContentType, row.Size,
        row.Sha256, category, row.CreatedBy is { } user ? UserId.From(user) : null, row.CreatedByModule, row.CreatedAt, row.ExpiresAt,
        JsonSerializer.Deserialize<Dictionary<string, string>>(row.Metadata)!, (FileState)row.State);

    private static Error NotFound(FileId id) => Error.NotFound(FileErrors.FileNotFound, ("id", id.ToString()));

    private static Error Invalid(string field) => Error.Create(ErrorKind.Validation, "common.value.invalid_format", ("field", field));
}
