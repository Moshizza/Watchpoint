using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Results;
using Watchpoint.Rights.Contracts;
using Watchpoint.Rights.Internal.Groups;

namespace Watchpoint.Rights.Internal.Adapters;

/// <summary>
/// The RGT side of IDN's directory mappings (IDN §8, RGT §8): the user has the template's grants (rights-copy engine,
/// source "directory mapping"), no longer those of an earlier mapping, and sets the user groups the mappings name.
/// </summary>
internal sealed class DirectoryMappingTarget(IDirectoryRightsMapping rights, UserGroupService groups) : IDirectoryMappingTarget
{
    public async Task<Result> ApplyAsync(DirectoryMappingRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        Error? failure = null;
        var applied = await rights.ApplyTemplateAsync(request.User, request.TemplateUser, request.ProviderId, request.TemplateGroup ?? string.Empty, request.GroupsComplete, ct)
            .ConfigureAwait(false);
        if (!applied.IsSuccess)
        {
            failure = applied.Error;
        }

        // Groups are set even when the template could not be applied: they are independent.
        var missing = await groups.SetDirectoryMembershipAsync(request.User, request.AddToGroups, request.RemoveFromGroups, ct).ConfigureAwait(false);
        if (failure is null && missing.Count > 0)
        {
            failure = RightsErrors.GroupNotFound(missing[0]);
        }

        return failure is null ? Result.Success() : Result.Failure(failure);
    }
}
