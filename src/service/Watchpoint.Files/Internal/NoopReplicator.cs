using Watchpoint.Files.Contracts;
using FileInfo = Watchpoint.Files.Contracts.FileInfo;

namespace Watchpoint.Files.Internal;

internal sealed class NoopReplicator : IFileReplicator
{
    public ValueTask OnStoredAsync(FileInfo file, CancellationToken ct) => ValueTask.CompletedTask;

    public ValueTask<Stream?> FetchMissingAsync(string sha256, CancellationToken ct) => ValueTask.FromResult<Stream?>(null);
}
