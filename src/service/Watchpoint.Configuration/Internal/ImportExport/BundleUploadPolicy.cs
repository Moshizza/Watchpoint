using Watchpoint.Api.Contracts;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Files.Contracts;
using FileInfo = Watchpoint.Files.Contracts.FileInfo;

namespace Watchpoint.Configuration.Internal.ImportExport;

/// <summary>
/// Uploaded bundles (spec CFG §10.1): whoever edits a type of configuration may send one, and only the sender sees it. The import checks the
/// rights for what is in it.
/// </summary>
internal sealed class BundleUploadPolicy(IConfigObjectTypeRegistry types) : IFileAccessPolicy
{
    public string Category => BundlePackage.Category;

    public async ValueTask<bool> CanUploadAsync(UploadTarget? target, ICurrentUser user, CancellationToken ct)
    {
        foreach (var permission in types.All.Select(t => t.PermissionFor(ConfigAccess.Edit)).Distinct())
        {
            if (await user.HasPermissionAsync(permission, ct).ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;
    }

    public ValueTask<bool> CanReadAsync(FileInfo file, IReadOnlyList<FileRef> references, ICurrentUser user, CancellationToken ct) =>
        ValueTask.FromResult(file.CreatedBy == user.UserId);

    public ValueTask<bool> CanDeleteAsync(FileInfo file, IReadOnlyList<FileRef> references, ICurrentUser user, CancellationToken ct) =>
        ValueTask.FromResult(file.CreatedBy == user.UserId);
}
