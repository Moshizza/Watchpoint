using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using Watchpoint.Api.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using FileInfo = Watchpoint.Files.Contracts.FileInfo;

namespace Watchpoint.Configuration.Tests;

/// <summary>A file store in memory that keeps contents. It refuses content that starts with <c>bad:</c> with the code that follows, and cleans <c>&lt;script/&gt;</c> out of a drawing.</summary>
internal sealed class ContentFiles : IFileStore, IFileTransfer, IFileReferences
{
    /// <summary>What drafts reference.</summary>
    public Dictionary<Guid, IReadOnlyList<FileRef>> References { get; } = [];

    /// <summary>A file that goes as soon as it is held: the collector is faster than the draft.</summary>
    public bool CollectHeld { get; set; }

    public Dictionary<Guid, (FileInfo Info, byte[] Content)> Stored { get; } = [];

    /// <summary>Files whose content is on another node.</summary>
    public HashSet<Guid> Elsewhere { get; } = [];

    /// <summary>Categories the user may not bring files of.</summary>
    public HashSet<string> Denied { get; } = [];

    public List<Guid> Held { get; } = [];

    /// <summary>How many contents were checked but not kept.</summary>
    public int Checked { get; private set; }

    public static string Hash(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    public Guid Add(byte[] content, string category = "synoptic.plan", UserId? by = null, string name = "floor.png", string type = "image/png")
    {
        var id = Guid.CreateVersion7();
        Stored[id] = (new FileInfo(FileId.From(id), name, type, content.Length, Hash(content), new FileCategory(category, "Test", long.MaxValue, new HashSet<string>()),
            by, null, DateTimeOffset.UnixEpoch.AddSeconds(Stored.Count), null, new Dictionary<string, string>(), FileState.Available), content);
        return id;
    }

    public async Task<Result<FileInfo>> PutAsync(NewFile file, Stream content, CancellationToken ct)
    {
        var (bytes, refused) = await ReadAsync(file, content, ct);
        return refused is null ? Stored[Add(bytes, file.Category, file.CreatedBy, file.Name, file.ContentType!)].Info : refused;
    }

    public Task<Result<FileInfo>> GetInfoAsync(FileId id, CancellationToken ct) =>
        Task.FromResult(Stored.TryGetValue(id.Value, out var file) ? (Result<FileInfo>)file.Info : NotFound());

    public Task<Result<FileContent>> OpenAsync(FileId id, ByteRange? range, CancellationToken ct) => Task.FromResult(
        Elsewhere.Contains(id.Value) ? (Result<FileContent>)Error.Unavailable(FileErrors.BlobElsewhere, ("node", "n"))
        : Stored.TryGetValue(id.Value, out var file) ? new FileContent(file.Info, new MemoryStream(file.Content), 0, file.Content.Length) : NotFound());

    public ValueTask<bool> CanImportAsync(string category, ICurrentUser user, CancellationToken ct) => ValueTask.FromResult(!Denied.Contains(category));

    public async Task<Result<string>> CheckAsync(NewFile file, Stream content, CancellationToken ct)
    {
        Checked++;
        var (bytes, refused) = await ReadAsync(file, content, ct);
        return refused is null ? Hash(bytes) : refused;
    }

    /// <summary>Everybody reads their own files only.</summary>
    public Task<FileInfo?> FindSameAsync(string category, string sha256, FileId? preferred, ICurrentUser user, CancellationToken ct) => Task.FromResult(Stored.Values
        .Select(f => f.Info).Where(f => f.Category.Code == category && f.Sha256 == sha256 && f.CreatedBy == user.UserId)
        .OrderByDescending(f => f.Id == preferred).ThenByDescending(f => f.CreatedAt).FirstOrDefault());

    public Task<Result> HoldAsync(FileId id, CancellationToken ct)
    {
        Held.Add(id.Value);
        var held = Stored.ContainsKey(id.Value) ? Result.Success() : NotFound();
        if (CollectHeld)
        {
            Stored.Remove(id.Value);
        }

        return Task.FromResult(held);
    }

    public Task<Result> ReplaceForEntityAsync(string ownerModule, string entityType, Guid entityId, IReadOnlyList<FileRef> references, DbConnection? connection, DbTransaction? transaction,
        CancellationToken ct)
    {
        References[entityId] = references;
        return Task.FromResult(Result.Success());
    }

    public Task<Result> AddAsync(FileRef reference, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> RemoveAsync(FileRef reference, CancellationToken ct) => throw new NotSupportedException();

    public Task<IReadOnlyList<FileRef>> GetAsync(FileId file, CancellationToken ct) => throw new NotSupportedException();

    public Task<IReadOnlyList<FileInfo>> FilesOfAsync(string ownerModule, string entityType, Guid entityId, CancellationToken ct) => throw new NotSupportedException();

    public Task<IReadOnlyList<FileInfo>> ListAsync(string category, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> DeleteAsync(FileId id, string reason, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result<FileInfo>> CopyAsync(FileId id, string targetCategory, string? newName, CancellationToken ct) => throw new NotSupportedException();

    private static Error NotFound() => Error.NotFound(FileErrors.FileNotFound);

    private static async Task<(byte[] Content, Error? Refused)> ReadAsync(NewFile file, Stream content, CancellationToken ct)
    {
        using var read = new MemoryStream();
        await content.CopyToAsync(read, ct);
        var bytes = read.ToArray();
        var text = Encoding.UTF8.GetString(bytes);
        return (Encoding.UTF8.GetBytes(text.Replace("<script/>", "", StringComparison.Ordinal)), file.ExpectedSha256 is { } expected && expected != Hash(bytes) ? Error.Unprocessable(FileErrors.UploadHashMismatch)
            : text.StartsWith("bad:", StringComparison.Ordinal) ? text == "bad:" + FileErrors.DiskFull ? Error.Unavailable(FileErrors.DiskFull) : Error.Unprocessable(text[4..]) : null);
    }
}
