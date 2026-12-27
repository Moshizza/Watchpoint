using Watchpoint.Api.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.Files.Internal.Access;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using FileInfo = Watchpoint.Files.Contracts.FileInfo;

namespace Watchpoint.Files.Internal;

internal sealed class FileTransfer(FileStore store, FileAccessControl access) : IFileTransfer
{
    public ValueTask<bool> CanImportAsync(string category, ICurrentUser user, CancellationToken ct) => access.CanImportAsync(category, user, ct);

    public Task<Result<string>> CheckAsync(NewFile file, Stream content, CancellationToken ct) => store.CheckAsync(file, content, ct);

    public async Task<FileInfo?> FindSameAsync(string category, string sha256, FileId? preferred, ICurrentUser user, CancellationToken ct)
    {
        foreach (var id in await store.FindContentAsync(category, sha256, preferred, ct).ConfigureAwait(false))
        {
            if ((await access.ReadableAsync(id, user, ct).ConfigureAwait(false)).TryGetValue(out var file, out _))
            {
                return file;
            }
        }

        return null;
    }

    public Task<Result> HoldAsync(FileId id, CancellationToken ct) => store.HoldAsync(id, ct);
}
