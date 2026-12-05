using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Rights.Contracts;

/// <summary>
/// Template rights for directory users (spec RGT §8, IDN §8): at sign-in IDN gives a directory user the grants of the
/// template mapped to one of their directory groups, through the rights-copy engine in Merge mode with the source
/// <see cref="GrantSource.DirectoryMapping"/>.
/// </summary>
public interface IDirectoryRightsMapping
{
    /// <summary>Merges the template's grants into the user's grants (grants the user already has are kept as they are).</summary>
    /// <param name="user">The directory user.</param>
    /// <param name="templateUser">The template user of the mapping.</param>
    /// <param name="providerId">The identity provider.</param>
    /// <param name="groupDn">The directory group that matched.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The number of grants added, or <c>rights.copy.source_unknown</c>.</returns>
    Task<Result<int>> ApplyTemplateAsync(UserId user, UserId templateUser, Guid providerId, string groupDn, CancellationToken ct);
}
