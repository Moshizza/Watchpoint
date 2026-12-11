using Watchpoint.Identity.Contracts;
using Watchpoint.Identity.Internal.Providers;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Identity.Internal.Directory;

/// <summary>
/// The directory part of a password sign-in (spec IDN §8): a known directory user is checked against their provider; an
/// unknown login is looked up in the enabled LDAP providers in order (the first that has the login decides).
/// </summary>
internal sealed class DirectorySignIn
{
    private readonly IdentityProviderStore _store;
    private readonly LdapAuthenticator _authenticator;
    private readonly ExternalAccountProvisioner _provisioner;

    public DirectorySignIn(IdentityProviderStore store, LdapAuthenticator authenticator, ExternalAccountProvisioner provisioner)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _authenticator = authenticator ?? throw new ArgumentNullException(nameof(authenticator));
        _provisioner = provisioner ?? throw new ArgumentNullException(nameof(provisioner));
    }

    /// <summary>The enabled LDAP providers, in order.</summary>
    public async Task<IReadOnlyList<IdentityProvider>> EnabledProvidersAsync(CancellationToken ct) =>
        (await _store.ListAsync(ct).ConfigureAwait(false)).Where(p => p.Enabled && p.Kind == IdentityProviderKind.Ldap && p.Ldap is not null).ToList();

    /// <summary>Authenticates and provisions.</summary>
    /// <param name="known">The Watchpoint user of the login when it is a directory user, or null for an unknown login.</param>
    /// <param name="login">The login.</param>
    /// <param name="password">The password.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// Null when no provider knows the login; otherwise the user, <c>invalid_credentials</c>,
    /// <c>identity.directory.unavailable</c>, <c>identity.external.account_conflict</c> or a provisioning error.
    /// </returns>
    public async Task<Result<User>?> AuthenticateAsync(User? known, string login, string password, CancellationToken ct)
    {
        if (known is not null)
        {
            var providers = await EnabledProvidersAsync(ct).ConfigureAwait(false);
            var provider = providers.FirstOrDefault(p => string.Equals(p.Id.ToString(), known.ExternalProvider, StringComparison.OrdinalIgnoreCase));
            if (provider is null)
            {
                // Provider deleted or disabled: the account cannot sign in.
                return IdentityErrors.InvalidCredentials();
            }

            var outcome = await _authenticator.AuthenticateAsync(provider, login, password, ct).ConfigureAwait(false);
            var result = await CompleteAsync(provider, outcome, ct).ConfigureAwait(false);
            if (result is null)
            {
                // Removed from the directory.
                return IdentityErrors.InvalidCredentials();
            }

            return result.Value.TryGetValue(out var user, out _) && user.Id != known.Id ? IdentityErrors.AccountConflict() : result;
        }

        var unavailable = false;
        foreach (var provider in await EnabledProvidersAsync(ct).ConfigureAwait(false))
        {
            var outcome = await _authenticator.AuthenticateAsync(provider, login, password, ct).ConfigureAwait(false);
            if (outcome.Kind == DirectoryOutcomeKind.NotFound)
            {
                continue;
            }

            if (outcome.Kind == DirectoryOutcomeKind.Unavailable)
            {
                // The login may be in this directory: unless a later one has it, the answer is "unavailable".
                unavailable = true;
                continue;
            }

            return await CompleteAsync(provider, outcome, ct).ConfigureAwait(false);
        }

        return unavailable ? (Result<User>?)IdentityErrors.DirectoryUnavailable() : null;
    }

    private async Task<Result<User>?> CompleteAsync(IdentityProvider provider, DirectoryOutcome outcome, CancellationToken ct) => outcome.Kind switch
    {
        DirectoryOutcomeKind.NotFound => (Result<User>?)null,
        DirectoryOutcomeKind.InvalidCredentials => (Result<User>)IdentityErrors.InvalidCredentials(),
        DirectoryOutcomeKind.Unavailable => (Result<User>)IdentityErrors.DirectoryUnavailable(),
        _ => await _provisioner.ProvisionAsync(provider, outcome.Account!, ct).ConfigureAwait(false),
    };
}
