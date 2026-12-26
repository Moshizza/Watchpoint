using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Rights.Contracts;

/// <summary>
/// Template rights for directory users (spec RGT §8, IDN §8): at sign-in IDN gives a directory user the grants of the
/// template mapped to one of their directory groups, through the rights-copy engine with the source
/// <see cref="GrantSource.DirectoryMapping"/>. These grants follow the mapping; grants from elsewhere are never touched.
/// </summary>
public interface IDirectoryRightsMapping
{
    /// <summary>
    /// Gives the user the template's grants (what the user already has is kept as it is) and takes away what a mapping gave before
    /// and this one does not give.
    /// </summary>
    /// <param name="user">The directory user.</param>
    /// <param name="templateUser">The template user of the mapping, or null when none matches any more.</param>
    /// <param name="providerId">The identity provider.</param>
    /// <param name="groupDn">The directory group that matched.</param>
    /// <param name="groupsComplete">Whether the directory named all groups of the user; if not, nothing is taken away.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The number of grants added and taken away, or <c>rights.copy.source_unknown</c>: the template is gone, and what it gave is taken away all the same.</returns>
    Task<Result<int>> ApplyTemplateAsync(UserId user, UserId? templateUser, Guid providerId, string groupDn, bool groupsComplete, CancellationToken ct);
}
