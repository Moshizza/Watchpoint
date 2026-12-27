using Watchpoint.Api.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using FileInfo = Watchpoint.Files.Contracts.FileInfo;

namespace Watchpoint.Files.Internal.Access;

/// <summary>Asks the category's policy. No policy, no access; no right to read looks like no file.</summary>
internal sealed class FileAccessControl(IEnumerable<IFileAccessPolicy> policies, IFileStore store, IFileReferences references)
{
    private readonly Dictionary<string, IFileAccessPolicy> _policies = policies.ToDictionary(p => p.Category, StringComparer.Ordinal);

    public ValueTask<bool> CanUploadAsync(string category, UploadTarget? target, ICurrentUser user, CancellationToken ct) =>
        user.IsAuthenticated && _policies.TryGetValue(category, out var policy)
            ? policy.CanUploadAsync(target, user, ct)
            : ValueTask.FromResult(false);

    public ValueTask<bool> CanImportAsync(string category, ICurrentUser user, CancellationToken ct) =>
        user.IsAuthenticated && _policies.TryGetValue(category, out var policy) ? policy.CanImportAsync(user, ct) : ValueTask.FromResult(false);

    /// <summary>Why an upload is refused; <see langword="null"/> when it is not.</summary>
    public async Task<Error?> RefuseUploadAsync(string category, UploadTarget? target, ICurrentUser user, CancellationToken ct) =>
        await CanUploadAsync(category, target, user, ct).ConfigureAwait(false)
            ? await _policies[category].RefuseUploadAsync(target, user, ct).ConfigureAwait(false)
            : Error.Forbidden("common.forbidden");

    public async Task<Result<FileInfo>> ReadableAsync(FileId id, ICurrentUser user, CancellationToken ct)
    {
        var info = await store.GetInfoAsync(id, ct).ConfigureAwait(false);
        if (!info.TryGetValue(out var file, out var error))
        {
            return error;
        }

        return user.IsAuthenticated && _policies.TryGetValue(file.Category.Code, out var policy)
            && await policy.CanReadAsync(file, await references.GetAsync(id, ct).ConfigureAwait(false), user, ct).ConfigureAwait(false)
            ? file
            : Error.NotFound(FileErrors.FileNotFound, ("id", id.ToString()));
    }

    public async Task<bool> CanDeleteAsync(FileInfo file, ICurrentUser user, CancellationToken ct) =>
        _policies.TryGetValue(file.Category.Code, out var policy)
        && await policy.CanDeleteAsync(file, await references.GetAsync(file.Id, ct).ConfigureAwait(false), user, ct).ConfigureAwait(false);
}
