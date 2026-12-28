using System.Data.Common;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Watchpoint.Audit.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.Files.Internal.Blobs;
using Watchpoint.Files.Internal.Copies;
using Watchpoint.Files.Internal.Lifecycle;
using Watchpoint.Files.Internal.Storage;
using Watchpoint.Files.Internal.Validation;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using FileInfo = Watchpoint.Files.Contracts.FileInfo;

namespace Watchpoint.Files.Internal;

internal sealed class FileStore(IDbContextFactory<FilesDbContext> factory, LocalBlobStore blobs, IFileCategories categories,
    IFileReplicator replicator, IEnumerable<IFileValidator> validators, IFileScanner scanner, IAuditSink audit, FilesSettings settings,
    FileStoreStatus status, TimeProvider time, ILogger<FileStore> logger, FileCopies? copies = null) : IFileStore, IFileReferences, IFileStatistics
{
    /// <summary>A node that runs removes deleted content within the hour.</summary>
    private static readonly TimeSpan _purgesAllowed = TimeSpan.FromHours(2);

    private const int MaxNameLength = 255;
    private const int MaxMetadataEntries = 20;
    private const int MaxMetadataLength = 1024;

    // Never stored unless a validator has read them (FIL §6.3).
    private static readonly string[] _needValidator = ["image/svg+xml", "application/pdf"];

    public Task<Result<FileInfo>> PutAsync(NewFile file, Stream content, CancellationToken ct) => PutAsync(file, content, file?.ExpectedSha256, null, ct);

    /// <summary>
    /// <see cref="PutAsync(NewFile, Stream, CancellationToken)"/> for a finished upload session: the hash the client announced
    /// must match, and the session's own reservation does not count against the quota.
    /// </summary>
    public async Task<Result<FileInfo>> PutAsync(NewFile file, Stream content, string? expectedSha256, Guid? session, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(content);
        var result = await StoreAsync(file, content, expectedSha256, session, keep: true, ct).ConfigureAwait(false);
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

    /// <summary>Every check of <see cref="PutAsync(NewFile, Stream, CancellationToken)"/> but the quota; nothing is kept.</summary>
    public async Task<Result<string>> CheckAsync(NewFile file, Stream content, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(content);
        return (await StoreAsync(file, content, file.ExpectedSha256, null, keep: false, ct).ConfigureAwait(false)).TryGetValue(out var kept, out var refused)
            ? kept.Sha256 : refused;
    }

    /// <summary>The available files of a category with this content, the preferred one first, then the newest; not those whose content is lost here.</summary>
    public async Task<IReadOnlyList<FileId>> FindContentAsync(string category, string sha256, FileId? preferred, CancellationToken ct)
    {
        var sha = sha256.ToLowerInvariant();
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var rows = await db.Files.AsNoTracking().Where(f => f.Sha256 == sha && f.Category == category && f.State == (short)FileState.Available)
            .Select(f => new { f.Id, f.Node, f.CreatedAt }).ToListAsync(ct).ConfigureAwait(false);
        return [.. rows.Where(f => f.Node != settings.Node.Value || blobs.Exists(sha))
            .OrderByDescending(f => f.Id == preferred?.Value).ThenByDescending(f => f.CreatedAt).ThenByDescending(f => f.Id).Select(f => FileId.From(f.Id))];
    }

    /// <summary>Starts the grace before collection again.</summary>
    public async Task<Result> HoldAsync(FileId id, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Files.Where(f => f.Id == id.Value && f.State == (short)FileState.Available)
            .ExecuteUpdateAsync(s => s.SetProperty(f => f.ReleasedAt, now).SetProperty(f => f.Revision, f => f.Revision + 1), ct).ConfigureAwait(false) == 1
            ? Result.Success() : NotFound(id);
    }

    public async Task<Result<FileInfo>> GetInfoAsync(FileId id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var row = await FindAsync(db, id, ct).ConfigureAwait(false);
        return row is null || categories.Find(row.Category) is not { } category ? NotFound(id) : ToInfo(row, category);
    }

    public async Task<IReadOnlyList<FileInfo>> ListAsync(string category, CancellationToken ct)
    {
        if (categories.Find(category) is not { } known)
        {
            return [];
        }

        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var rows = await db.Files.AsNoTracking().Where(f => f.Category == category && f.State == (short)FileState.Available).ToListAsync(ct).ConfigureAwait(false);
        return [.. rows.OrderByDescending(f => f.CreatedAt).ThenByDescending(f => f.Id).Select(f => ToInfo(f, known))];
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

    public async Task<Result> DeleteAsync(FileId id, string reason, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var locked = await db.Files.Where(f => f.Id == id.Value && f.State != (short)FileState.Deleted)
            .ExecuteUpdateAsync(s => s.SetProperty(f => f.Revision, f => f.Revision + 1), ct).ConfigureAwait(false);
        if (locked == 0)
        {
            return NotFound(id);
        }

        if (await db.References.AnyAsync(r => r.FileId == id.Value, ct).ConfigureAwait(false))
        {
            return Error.Conflict(FileErrors.FileReferenced, ("id", id.ToString()));
        }

        var now = time.GetUtcNow();
        await db.Files.Where(f => f.Id == id.Value).ExecuteUpdateAsync(
            s => s.SetProperty(f => f.State, (short)FileState.Deleted).SetProperty(f => f.DeletedAt, now), ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        FilesLog.Deleted(logger, id.Value, reason);
        return Result.Success();
    }

    public FileCopyState? Copies => copies is null ? null : new FileCopyState(status.CopyProblem, status.CopiesTooLarge);

    public async Task<FilesStatistics> SampleAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var used = await db.Files.Where(f => f.State != (short)FileState.Deleted && f.State != (short)FileState.Quarantined)
            .GroupBy(f => f.Category).Select(g => new { g.Key, Bytes = g.Sum(f => f.Size) }).ToDictionaryAsync(g => g.Key, g => g.Bytes, ct)
            .ConfigureAwait(false);
        var issues = await db.Files.CountAsync(f => f.IntegrityFailed && f.State != (short)FileState.Deleted, ct).ConfigureAwait(false);
        var unknown = await db.Blobs.Where(b => b.UnknownSince != null).GroupBy(_ => 1)
            .Select(g => new { Contents = g.LongCount(), First = g.Min(b => b.UnknownSince) }).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var late = time.GetUtcNow() - _purgesAllowed;
        var open = await db.Blobs.Where(b => b.PurgeAt < late).GroupBy(b => b.Node)
            .Select(g => new { Node = g.Key, Contents = g.LongCount() }).ToListAsync(ct).ConfigureAwait(false);
        return new FilesStatistics([.. ((FileCategories)categories).All().Select(c => new FileUsage(c.Code, used.GetValueOrDefault(c.Code), QuotaOf(c)))], issues + status.Missing.Count, status.Problem)
        {
            CopiesMissing = copies is null ? null : await copies.CountMissingAsync(ct).ConfigureAwait(false),
            CopiesAlone = copies is null ? null : status.CopiesAlone,
            CopiesLeftOut = status.CopiesLeftOut,
            Unknown = unknown?.Contents ?? 0,
            UnknownUntil = unknown?.First + FileGarbageCollector.PurgeAfter,
            OpenPurges = [.. open.Select(o => new OpenPurges(NodeId.From(o.Node), o.Contents)).OrderBy(o => o.Node.Value)],
        };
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
        if (await CheckQuotaAsync(db, category, row.Size, null, ct).ConfigureAwait(false) is { } full)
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
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var row = ToRecord(reference);
        await ReleaseAsync(db, [row.FileId], ct).ConfigureAwait(false);
        await db.References.Where(r => r.FileId == row.FileId && r.OwnerModule == row.OwnerModule && r.EntityType == row.EntityType
            && r.EntityId == row.EntityId && r.Role == row.Role).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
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
        var wanted = references.Select(r => r.File.Value).ToHashSet();
        var dropped = await db.References.Where(r => r.OwnerModule == ownerModule && r.EntityType == entityType && r.EntityId == entityId)
            .Select(r => r.FileId).ToListAsync(ct).ConfigureAwait(false);
        foreach (var file in wanted.Union(dropped).Order().ToList())
        {
            if (wanted.Contains(file))
            {
                if (!await db.TryLockFileAsync(file, ct).ConfigureAwait(false))
                {
                    return NotFound(FileId.From(file));
                }
            }
            else
            {
                await ReleaseAsync(db, [file], ct).ConfigureAwait(false);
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

    public async Task<IReadOnlyList<FileInfo>> FilesOfAsync(string ownerModule, string entityType, Guid entityId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var used = db.References.Where(r => r.OwnerModule == ownerModule && r.EntityType == entityType && r.EntityId == entityId).Select(r => r.FileId);
        var rows = await db.Files.AsNoTracking().Where(f => f.State == (short)FileState.Available && used.Contains(f.Id)).ToListAsync(ct).ConfigureAwait(false);
        return [.. rows.Where(f => categories.Find(f.Category) is not null).Select(f => ToInfo(f, categories.Find(f.Category)!))];
    }

    private async Task<Result<FileInfo>> StoreAsync(NewFile file, Stream content, string? expectedSha256, Guid? session, bool keep,
        CancellationToken ct)
    {
        if (categories.Find(file.Category) is not { } category)
        {
            return Error.Unprocessable(FileErrors.CategoryUnknown, ("category", file.Category));
        }

        if (!TryName(file.Name, out var name))
        {
            return Invalid("name");
        }

        var metadata = new Dictionary<string, string>(file.Metadata ?? new Dictionary<string, string>(), StringComparer.Ordinal);
        if (metadata.Count > MaxMetadataEntries || metadata.Any(e => e.Key.Length + e.Value.Length > MaxMetadataLength))
        {
            return Invalid("metadata");
        }

        var declared = file.ContentType?.Split(';')[0].Trim().ToLowerInvariant();
        if (declared is not null && !category.AllowedContentTypes.Contains(declared))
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

        Stream? replacement = null;
        using (temp)
        {
            sniffer.Complete();
            if (expectedSha256 is not null && !string.Equals(expectedSha256, temp.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return Error.Unprocessable(FileErrors.UploadHashMismatch);
            }

            var type = declared ?? sniffer.Detect();
            var validator = type is null ? null
                : validators.Where(v => v.ContentTypes.Contains(type) && (v.Category is null || v.Category == category.Code)).OrderBy(v => v.Category is null).FirstOrDefault();
            if (type is null || !category.AllowedContentTypes.Contains(type) || (validator is null && _needValidator.Contains(type)))
            {
                return Error.Unprocessable(FileErrors.TypeNotAllowed, ("type", type));
            }

            if (!sniffer.Matches(type))
            {
                return Error.Unprocessable(FileErrors.TypeMismatch, ("type", type));
            }

            // Watchpoint's own PDFs (reports) are not searched for scripts; everything else is read by its validator.
            if (validator is not null && !(file.Generated && type == "application/pdf"))
            {
                var checkedFile = await ValidateAsync(validator, temp, file, ct).ConfigureAwait(false);
                if (!checkedFile.TryGetValue(out var validated, out var refused))
                {
                    return refused;
                }

                foreach (var (key, value) in validated.Metadata)
                {
                    metadata[key] = value;
                }

                replacement = validated.Replacement;
            }

            // The upload as it came is scanned, not what a validator made of it.
            var scan = await ScanAsync(temp, ct).ConfigureAwait(false);
            if (scan.Verdict == ScanVerdict.Infected)
            {
                return !keep ? Error.Unprocessable(FileErrors.Infected) : await QuarantineAsync(file, category, name, type, temp, scan.Detail ?? "unknown", ct).ConfigureAwait(false);
            }

            if (scan.Verdict == ScanVerdict.Error && !file.Generated && !settings.AcceptOnScanError)
            {
                return Error.Unavailable(FileErrors.ScannerUnavailable);
            }

            if (!keep)
            {
                // This file exists nowhere: it only says what would be kept.
                var (size, sha) = (temp.Size, temp.Sha256);
                if (replacement is not null)
                {
                    await using (replacement.ConfigureAwait(false))
                    {
                        (size, sha) = (replacement.Length, Convert.ToHexStringLower(await SHA256.HashDataAsync(replacement, ct).ConfigureAwait(false)));
                    }
                }

                return size > category.MaxFileBytes
                    ? Error.Unprocessable(FileErrors.SizeTooLarge, ("limit", category.MaxFileBytes))
                    : ToInfo(NewRow(category, name, type, size, sha, null, null, null, "{}"), category);
            }

            if (replacement is null)
            {
                return await KeepAsync(file, category, name, type, temp, metadata, session, ct).ConfigureAwait(false);
            }

            await using (replacement.ConfigureAwait(false))
            {
                var rewritten = await blobs.WriteTempAsync(replacement, category.MaxFileBytes, null, ct).ConfigureAwait(false);
                if (!rewritten.TryGetValue(out var clean, out var failed))
                {
                    return failed;
                }

                using (clean)
                {
                    return await KeepAsync(file, category, name, type, clean, metadata, session, ct).ConfigureAwait(false);
                }
            }
        }
    }

    private static async Task<Result<ValidatedFile>> ValidateAsync(IFileValidator validator, TempBlob temp, NewFile file, CancellationToken ct)
    {
        var stream = File.OpenRead(temp.Path);
        await using (stream.ConfigureAwait(false))
        {
            return await validator.ValidateAsync(stream, file, ct).ConfigureAwait(false);
        }
    }

    private async Task<ScanResult> ScanAsync(TempBlob temp, CancellationToken ct)
    {
        var stream = File.OpenRead(temp.Path);
        await using (stream.ConfigureAwait(false))
        {
            var result = await scanner.ScanAsync(stream, ct).ConfigureAwait(false);
            if (result.Verdict == ScanVerdict.Error)
            {
                FilesLog.ScanFailed(logger, result.Detail ?? "unknown");
            }

            return result;
        }
    }

    // A record of who sent what; the content itself is not kept.
    private async Task<Result<FileInfo>> QuarantineAsync(NewFile file, FileCategory category, string name, string type, TempBlob temp,
        string threat, CancellationToken ct)
    {
        var row = NewRow(category, name, type, temp.Size, temp.Sha256, file.CreatedBy?.Value, file.CreatedByModule,
            category.DefaultRetention, JsonSerializer.Serialize(new Dictionary<string, string> { ["threat"] = threat }));
        row.State = (short)FileState.Quarantined;
        await using (var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false))
        {
            db.Files.Add(row);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        FilesLog.Quarantined(logger, row.Id, threat);
        var actor = file.CreatedBy is { } user
            ? AuditActor.User(user.Value, user.ToString())
            : AuditActor.System(file.CreatedByModule ?? "files");
        await audit.WriteAsync(new AuditRecord(new AuditAction("files.quarantined"), AuditOutcome.Denied, actor,
            [new AuditObjectRef("files.file", row.Id, name)], threat,
            null, AuditSeverity.Sensitive), ct).ConfigureAwait(false);
        return Error.Unprocessable(FileErrors.Infected);
    }

    private async Task<Result<FileInfo>> KeepAsync(NewFile file, FileCategory category, string name, string type, TempBlob temp,
        Dictionary<string, string> metadata, Guid? session, CancellationToken ct)
    {
        var row = NewRow(category, name, type, temp.Size, temp.Sha256, file.CreatedBy?.Value, file.CreatedByModule,
            file.Retention ?? category.DefaultRetention, JsonSerializer.Serialize(metadata));
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using (var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false))
        {
            if (await CheckQuotaAsync(db, category, row.Size, session, ct).ConfigureAwait(false) is { } full)
            {
                return full;
            }

            // Under the blob's lock the collector cannot remove it between the rename and the row. A crash leaves at most
            // a blob without a row, which the collector removes.
            await db.LockBlobAsync(row.Node, row.Sha256, ct).ConfigureAwait(false);
            blobs.Commit(temp);
            await db.HaveBlobAsync(row.Node, row.Sha256, time.GetUtcNow(), ct).ConfigureAwait(false);
            db.Files.Add(row);

            // In the same transaction: a completion cut off after this cannot make a second file.
            if (session is { } upload)
            {
                await db.Uploads.Where(u => u.Id == upload).ExecuteUpdateAsync(s => s.SetProperty(u => u.FileId, row.Id), ct).ConfigureAwait(false);
            }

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

    /// <summary>Locks the category and checks its quota; open upload sessions have their size reserved.</summary>
    public async Task<Error?> CheckQuotaAsync(FilesDbContext db, FileCategory category, long size, Guid? session, CancellationToken ct)
    {
        await db.LockCategoryAsync(category.Code, ct).ConfigureAwait(false);
        if (QuotaOf(category) is not { } limit)
        {
            return null;
        }

        var used = await db.Files.Where(f => f.Category == category.Code && f.State != (short)FileState.Deleted && f.State != (short)FileState.Quarantined)
            .SumAsync(f => f.Size, ct).ConfigureAwait(false);
        var now = time.GetUtcNow();
        var reserved = await db.Uploads.Where(u => u.Category == category.Code && u.ExpiresAt > now && u.FileId == null && u.Id != (session ?? Guid.Empty))
            .SumAsync(u => u.Size, ct).ConfigureAwait(false);
        return used + reserved + size > limit ? Error.Unprocessable(FileErrors.QuotaExceeded, ("limit", limit)) : null;
    }

    // Locks the files and notes that a reference may be going: the grace before collection starts from here.
    private Task<int> ReleaseAsync(FilesDbContext db, Guid[] files, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        return db.Files.Where(f => files.Contains(f.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(f => f.ReleasedAt, now).SetProperty(f => f.Revision, f => f.Revision + 1), ct);
    }

    private long? QuotaOf(FileCategory category) =>
        settings.Quotas.TryGetValue(category.Code, out var configured) ? configured : category.QuotaBytes;

    // Another node's content, verified against the hash before it is kept.
    private async Task<FileStream?> FetchAsync(FileRecord row, CancellationToken ct)
    {
        var remote = await replicator.FetchMissingAsync(row.Sha256, ct).ConfigureAwait(false);
        if (remote is null)
        {
            // Not there, or put in its place meanwhile.
            return blobs.TryOpen(row.Sha256);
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
        return name.Length is > 0 and <= MaxNameLength && name is not ("." or "..") && !name.Any(c => char.IsControl(c) || IsDirectionOverride(c));
    }

    // Embeddings, overrides and isolates can show "exe.png" for "gnp.exe"; right-to-left letters need none of them.
    private static bool IsDirectionOverride(char c) => c is (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069');

    private static FileRefRecord ToRecord(FileRef r) =>
        new() { FileId = r.File.Value, OwnerModule = r.OwnerModule, EntityType = r.EntityType, EntityId = r.EntityId, Role = r.Role ?? string.Empty };

    private static FileInfo ToInfo(FileRecord row, FileCategory category) => new(FileId.From(row.Id), row.Name, row.ContentType, row.Size,
        row.Sha256, category, row.CreatedBy is { } user ? UserId.From(user) : null, row.CreatedByModule, row.CreatedAt, row.ExpiresAt,
        JsonSerializer.Deserialize<Dictionary<string, string>>(row.Metadata)!, (FileState)row.State);

    private static Error NotFound(FileId id) => Error.NotFound(FileErrors.FileNotFound, ("id", id.ToString()));

    private static Error Invalid(string field) => Error.Create(ErrorKind.Validation, "common.value.invalid_format", ("field", field));
}
