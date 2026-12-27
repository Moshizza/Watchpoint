using Watchpoint.Api.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Synoptics.Internal.Storage;
using FileInfo = Watchpoint.Files.Contracts.FileInfo;

namespace Watchpoint.Synoptics.Internal.Reading;

/// <summary>
/// Who may read a plan file (FIL §6.1): who sent it, who sees plan configuration of the whole site, and whoever may open, or
/// configure, a published plan that shows it.
/// </summary>
internal sealed class PlanFileAccess(ISynopticStore store, PlanOpening opening)
{
    public async ValueTask<bool> MayReadAsync(FileInfo file, IReadOnlyList<FileRef> used, UserId user, ISight sight, CancellationToken ct)
    {
        // Symbols are drawings of the library: whoever looks at plans may see them.
        if (file.CreatedBy == user || sight.Configures(null, change: false) || (file.Category.Code == SynopticTypes.SymbolCategory && sight.Browses()))
        {
            return true;
        }

        var plans = used.Where(r => r.OwnerModule == SynopticConfigApplier.OwnerModule && r.EntityType == SynopticConfigApplier.DocumentEntity)
            .Select(r => r.EntityId).ToHashSet();
        if (plans.Count == 0)
        {
            return false;
        }

        foreach (var stored in await store.SummariesAsync(plans, ct).ConfigureAwait(false))
        {
            if (PlanSummary.Read(stored.Summary) is var plan
                && (opening.Opens(plan, sight) || sight.Configures(plan.Location is { } at ? LocationId.From(at) : null, change: false)))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>The access policy of one synoptic file category.</summary>
internal sealed class PlanFilePolicy(string category, PlanFileAccess access, ISights sights) : IFileAccessPolicy
{
    private static readonly Watchpoint.Kernel.Ids.PermissionCode _edit = Watchpoint.Kernel.Ids.PermissionCode.FromTrusted("config.synoptics.edit");

    public string Category => category;

    /// <summary>Whoever changes plans; nobody uploads tile archives, they are made here or come with a plan of another site.</summary>
    public async ValueTask<bool> CanUploadAsync(UploadTarget? target, ICurrentUser user, CancellationToken ct) =>
        category != SynopticTypes.TilesCategory && await user.HasPermissionAsync(_edit, ct).ConfigureAwait(false);

    /// <summary>With a plan of another site its tiles come as well: whoever changes plans.</summary>
    public ValueTask<bool> CanImportAsync(ICurrentUser user, CancellationToken ct) => user.HasPermissionAsync(_edit, ct);

    public ValueTask<bool> CanReadAsync(FileInfo file, IReadOnlyList<FileRef> references, ICurrentUser user, CancellationToken ct) =>
        access.MayReadAsync(file, references, user.UserId, sights.Of(user.UserId, user.ClientKind, user.IsAdministrator), ct);

    /// <summary>The sender, or someone who changes the plans of the whole site; a referenced file is refused by the store anyway.</summary>
    public async ValueTask<bool> CanDeleteAsync(FileInfo file, IReadOnlyList<FileRef> references, ICurrentUser user, CancellationToken ct) =>
        await user.HasPermissionAsync(_edit, ct).ConfigureAwait(false)
        && (file.CreatedBy == user.UserId || sights.Of(user.UserId, user.ClientKind, user.IsAdministrator).Configures(null, change: true));
}
