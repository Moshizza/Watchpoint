using Microsoft.EntityFrameworkCore;
using Watchpoint.Identity.Contracts;
using Watchpoint.Identity.Internal.Configuration;
using Watchpoint.Identity.Internal.Storage;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Identity.Internal;

/// <summary>
/// U3 (spec IDN §4): the last administrator is not locked out. The one place, for direct changes of users (<see cref="UserDirectory"/>) and of
/// providers (<see cref="Providers.IdentityProviderStore"/>) and for published configuration (<see cref="IdentityRules"/>).
/// </summary>
internal static class AdministratorRule
{
    /// <summary>
    /// Whether a change takes away the last active administrator of kind Person, or the last one who can sign in. What is missing already
    /// before the change is not its fault: it stays possible to repair such a site.
    /// </summary>
    /// <param name="before">The accounts now.</param>
    /// <param name="providersBefore">The providers now.</param>
    /// <param name="after">The accounts after the change.</param>
    /// <param name="providersAfter">The providers after the change.</param>
    /// <param name="now">The time.</param>
    /// <returns><see langword="true"/> when the change must be refused.</returns>
    public static bool LocksOut(IEnumerable<AccountState> before, IReadOnlyDictionary<Guid, ProviderState> providersBefore, IEnumerable<AccountState> after,
        IReadOnlyDictionary<Guid, ProviderState> providersAfter, DateTimeOffset now)
    {
        var (had, has) = (before.Where(u => IsActive(u, now)).ToList(), after.Where(u => IsActive(u, now)).ToList());
        return (had.Count > 0 && has.Count == 0) || (had.Any(u => CanSignIn(u, providersBefore)) && !has.Any(u => CanSignIn(u, providersAfter)));
    }

    /// <summary>Whether the provider an external account names exists and is of its kind.</summary>
    /// <param name="user">The account.</param>
    /// <param name="providers">The providers.</param>
    /// <param name="enabledOnly">Whether it must be enabled too.</param>
    /// <returns><see langword="true"/> when it does.</returns>
    public static bool HasProvider(AccountState user, IReadOnlyDictionary<Guid, ProviderState> providers, bool enabledOnly) =>
        user.External && Guid.TryParse(user.ExternalProvider, out var id) && providers.TryGetValue(id, out var provider) && (provider.Enabled || !enabledOnly)
        && provider.Kind == (user.AuthSource == AuthSource.Directory ? IdentityProviderKind.Ldap : IdentityProviderKind.Oidc);

    /// <summary>Reads the administrators and the providers a direct change is judged on.</summary>
    /// <param name="db">The context.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>The administrators that are not deleted, and the providers.</returns>
    public static async Task<(Dictionary<UserId, AccountState> Administrators, Dictionary<Guid, ProviderState> Providers)> LoadAsync(IdentityDbContext db, CancellationToken ct)
    {
        var administrators = await db.Users.AsNoTracking().Where(u => u.Administrator && u.DeletedAt == null).ToListAsync(ct).ConfigureAwait(false);
        var providers = await db.IdentityProviders.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
        return (administrators.ToDictionary(u => u.Id, AccountState.Of), providers.ToDictionary(p => p.Id, ProviderState.Of));
    }

    private static bool IsActive(AccountState u, DateTimeOffset now) =>
        u is { Kind: UserKind.Person, Administrator: true, Enabled: true, DeletedAt: null } && !(u.ValidFrom > now) && !(u.ValidUntil < now);

    private static bool CanSignIn(AccountState u, IReadOnlyDictionary<Guid, ProviderState> providers) =>
        u.AuthSource == AuthSource.Local ? u.HasPassword : HasProvider(u, providers, enabledOnly: true);
}
