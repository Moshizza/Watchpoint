using Watchpoint.Api.Contracts;
using Watchpoint.Health.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Health.Internal.Api;

/// <summary>The end of a licence that is weeks away is the business of who manages it (spec LIC §11): the others get the item without its text.</summary>
internal static class LicenceTerm
{
    private static readonly PermissionCode _manage = PermissionCode.FromTrusted("config.licence");

    /// <summary>The items as a user may see them.</summary>
    /// <param name="items">The items.</param>
    /// <param name="user">The user.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The same items, or those without the text.</returns>
    public static async ValueTask<IReadOnlyList<HealthItem>> ForAsync(IReadOnlyList<HealthItem> items, ICurrentUser user, CancellationToken ct) =>
        !items.Any(Announces) || await user.HasPermissionAsync(_manage, ct).ConfigureAwait(false) ? items : [.. items.Select(i => Announces(i) ? i with { Message = null } : i)];

    private static bool Announces(HealthItem item) => item is { Category: HealthCategories.Licence, Status: HealthStatus.Ok, Message: not null };
}
