using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Watchpoint.Identity.Internal;
using Watchpoint.Identity.Internal.Audit;
using Watchpoint.Identity.Internal.Configuration;
using Watchpoint.Identity.Internal.Directory;
using Watchpoint.Identity.Internal.Lockout;
using Watchpoint.Identity.Internal.Mfa;
using Watchpoint.Identity.Internal.Oidc;
using Watchpoint.Identity.Internal.Passwords;
using Watchpoint.Identity.Internal.Providers;
using Watchpoint.Identity.Internal.Sessions;
using Watchpoint.Identity.Internal.Storage;
using Watchpoint.Identity.Internal.Tokens;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Identity.Contracts;

/// <summary>Service collection extension methods for identity module (spec IDN §2, §3).</summary>
public static class IdentityServiceCollectionExtensions
{
    /// <summary>
    /// Registers the identity module with validated settings (spec IDN §7.1): the host binds them with
    /// <see cref="IdentitySettings.Bind"/> and refuses to start when they are invalid.
    /// </summary>
    /// <param name="services">The services.</param>
    /// <param name="settings">The bound settings.</param>
    /// <param name="configure">Further options (test parameters, for example).</param>
    /// <returns><paramref name="services"/>.</returns>
    public static IServiceCollection AddIdentityModule(this IServiceCollection services, IdentitySettings settings, Action<IdentityOptionsBuilder>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(settings);
        return services.AddIdentityModule(b =>
        {
            b.UseJwtOptions(settings.Jwt)
                .UseRefreshTokenOptions(settings.RefreshTokens)
                .UseRateLimiterOptions(settings.RateLimiter)
                .UseLockoutOptions(settings.Lockout)
                .UsePasswordPolicy(settings.Password)
                .UseBootstrapAdminOptions(settings.BootstrapAdmin)
                .UseMfaOptions(settings.Mfa)
                .UseWebAuthnOptions(settings.WebAuthn)
                .UseClientBindingOptions(settings.ClientBinding)
                .UseWebClientOptions(settings.Web);
            configure?.Invoke(b);
        });
    }

    /// <summary>Registers identity module services, password hasher, session registry, token service and storage.</summary>
    public static IServiceCollection AddIdentityModule(this IServiceCollection services, Action<IdentityOptionsBuilder>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var builder = new IdentityOptionsBuilder();
        configure?.Invoke(builder);

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(builder.Argon2Params ?? Argon2PasswordHasher.DefaultParameters);
        services.AddSingleton<Argon2PasswordHasher>();

        services.AddSingleton(builder.PasswordPolicy ?? new PasswordPolicyOptions());
        services.AddSingleton<IPasswordPolicy, PasswordPolicy>();

        services.AddSingleton<SigningKeyRing>();
        services.AddSingleton(builder.JwtOptions ?? new JwtTokenOptions(TimeSpan.FromMinutes(10)));
        services.AddSingleton<ITokenService, JwtTokenService>();

        services.AddSingleton(builder.RefreshTokenOptions ?? new RefreshTokenOptions(
            TimeSpan.FromHours(12), TimeSpan.FromHours(12), TimeSpan.FromDays(7), TimeSpan.FromDays(30)));
        services.AddSingleton<RefreshTokenStore>();

        services.AddSingleton<IDatabaseClock, DatabaseClock>();
        services.AddSingleton<SessionRegistry>();
        services.AddSingleton<ISessionRegistry>(sp => sp.GetRequiredService<SessionRegistry>());
        services.AddHostedService<SessionRegistryLoader>();

        // Audit and system events: the audit module (AUD) and the events module (EVT) replace these when composed.
        services.TryAddSingleton<IIdentityAuditSink, LoggingIdentityAuditSink>();
        services.AddSingleton(sp => new IdentityAuditor(sp.GetRequiredService<TimeProvider>(), sp.GetService<IIdentityAuditSink>(), sp.GetService<ISystemEventSink>()));
        services.TryAddSingleton<IPermissionSummaryProvider, AdministratorPermissionSummaryProvider>();

        services.AddSingleton(builder.LockoutOptions ?? new LockoutOptions());
        services.AddSingleton<LockoutService>();
        services.AddSingleton<ILockoutManager>(sp => sp.GetRequiredService<LockoutService>());

        services.AddSingleton(builder.RateLimiterOptions ?? new SignInRateLimiterOptions());
        services.AddSingleton<SignInRateLimiter>();

        // Users in memory for the synchronous reads (#272), loaded and refreshed in the background.
        services.AddSingleton<UserCache>();
        services.AddSingleton<UserWriteGate>();
        services.AddSingleton<UserDirectory>();
        services.AddSingleton<IUserDirectory>(sp => sp.GetRequiredService<UserDirectory>());
        services.AddSingleton<IUserNames>(sp => sp.GetRequiredService<UserDirectory>());
        services.AddSingleton<UserCacheRefresher>();
        services.AddHostedService(sp => sp.GetRequiredService<UserCacheRefresher>());
        services.AddConfigurationPart(ConfigurationParts.Identity, (sp, ct) => sp.GetRequiredService<UserCacheRefresher>().RefreshOnceAsync(ct));

        // External providers (spec IDN §8, §9); RGT registers IDirectoryMappingTarget to apply group mappings.
        services.AddSingleton<IdentityProviderStore>();
        services.AddSingleton<IIdentityProviderStore>(sp => sp.GetRequiredService<IdentityProviderStore>());
        services.AddSingleton<IIdentityConfiguration, IdentityConfiguration>();
        services.TryAddSingleton<ILdapConnector, LdapWireConnector>();
        services.AddSingleton<LdapAuthenticator>();
        services.AddSingleton<ExternalAccountProvisioner>();
        services.AddSingleton<DirectorySignIn>();

        services.AddSingleton<SignInFailureCounter>();
        services.AddSingleton<IIdentityStatistics>(sp => sp.GetRequiredService<SignInFailureCounter>());
        services.AddSingleton<AuthenticationService>();
        services.AddSingleton<IAuthenticationService>(sp => sp.GetRequiredService<AuthenticationService>());
        services.AddSingleton<OidcStateStore>();
        services.TryAddSingleton<OidcHttp>(_ => new OidcHttp());
        services.AddSingleton<OidcSignInService>();
        services.AddSingleton<IIdentityProviderTester, ProviderTester>();
        services.AddSingleton<IOidcSignIn>(sp => sp.GetRequiredService<OidcSignInService>());

        services.AddSingleton(builder.BootstrapAdminOptions ?? new BootstrapAdminOptions());
        services.AddSingleton<IBootstrapAdminService, BootstrapAdminService>();

        services.AddSingleton(builder.MfaOptions ?? new MfaOptions());
        services.AddSingleton(builder.WebAuthnOptions ?? new WebAuthnOptions());
        services.AddSingleton(builder.ClientBindingOptions ?? new ClientBindingOptions());
        services.AddSingleton(new WebAccess(builder.WebClientOptions ?? new WebClientOptions()));
        services.AddSingleton<WebAuthnService>();
        services.AddSingleton<MfaService>();
        services.AddSingleton<IMfaService>(sp => sp.GetRequiredService<MfaService>());
        services.AddSingleton<ISessionManagement, SessionManagement>();
        services.AddSingleton<Watchpoint.Identity.Internal.Workstations.WorkstationService>();
        services.AddSingleton<IWorkstationService>(sp => sp.GetRequiredService<Watchpoint.Identity.Internal.Workstations.WorkstationService>());
        services.AddSingleton<ICurrentUserService, CurrentUserService>();

        // Register module storage (schema wp_identity)
        services.AddModuleStorage<IdentityDbContext>(IdentityDbContext.ModuleName, p => p.Add<IdentityPostgresDbContext>("postgres"));

        return services;
    }

    /// <summary>
    /// Loads the users and sessions into memory; the host calls it after the schema migrations, before anything reads them
    /// synchronously (spec IDN §4).
    /// </summary>
    /// <param name="services">The node service provider.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public static async Task LoadIdentityAsync(this IServiceProvider services, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        await services.GetRequiredService<SessionRegistry>().LoadAsync(cancellationToken).ConfigureAwait(false);
        var users = services.GetRequiredService<UserCache>();
        if (users.Current is null)
        {
            await users.RefreshAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>Builder for configuring identity module options.</summary>
public sealed class IdentityOptionsBuilder
{
    internal Argon2Parameters? Argon2Params { get; private set; }
    internal PasswordPolicyOptions? PasswordPolicy { get; private set; }
    internal JwtTokenOptions? JwtOptions { get; private set; }
    internal RefreshTokenOptions? RefreshTokenOptions { get; private set; }
    internal LockoutOptions? LockoutOptions { get; private set; }
    internal SignInRateLimiterOptions? RateLimiterOptions { get; private set; }
    internal BootstrapAdminOptions? BootstrapAdminOptions { get; private set; }
    internal MfaOptions? MfaOptions { get; private set; }
    internal WebAuthnOptions? WebAuthnOptions { get; private set; }
    internal ClientBindingOptions? ClientBindingOptions { get; private set; }
    internal WebClientOptions? WebClientOptions { get; private set; }

    /// <summary>Configures Argon2id parameters.</summary>
    public IdentityOptionsBuilder UseArgon2Parameters(Argon2Parameters parameters)
    {
        Argon2Params = parameters;
        return this;
    }

    /// <summary>Configures password policy options.</summary>
    public IdentityOptionsBuilder UsePasswordPolicy(PasswordPolicyOptions options)
    {
        PasswordPolicy = options;
        return this;
    }

    /// <summary>Configures JWT token options.</summary>
    public IdentityOptionsBuilder UseJwtOptions(JwtTokenOptions options)
    {
        JwtOptions = options;
        return this;
    }

    /// <summary>Configures refresh token options.</summary>
    public IdentityOptionsBuilder UseRefreshTokenOptions(RefreshTokenOptions options)
    {
        RefreshTokenOptions = options;
        return this;
    }

    /// <summary>Configures lockout options.</summary>
    public IdentityOptionsBuilder UseLockoutOptions(LockoutOptions options)
    {
        LockoutOptions = options;
        return this;
    }

    /// <summary>Configures rate limiter options.</summary>
    public IdentityOptionsBuilder UseRateLimiterOptions(SignInRateLimiterOptions options)
    {
        RateLimiterOptions = options;
        return this;
    }

    /// <summary>Configures bootstrap admin options.</summary>
    public IdentityOptionsBuilder UseBootstrapAdminOptions(BootstrapAdminOptions options)
    {
        BootstrapAdminOptions = options;
        return this;
    }

    /// <summary>Configures the multi-factor policy.</summary>
    public IdentityOptionsBuilder UseMfaOptions(MfaOptions options)
    {
        MfaOptions = options;
        return this;
    }

    /// <summary>Configures WebAuthn.</summary>
    public IdentityOptionsBuilder UseWebAuthnOptions(WebAuthnOptions options)
    {
        WebAuthnOptions = options;
        return this;
    }

    /// <summary>Configures client kind binding.</summary>
    public IdentityOptionsBuilder UseClientBindingOptions(ClientBindingOptions options)
    {
        ClientBindingOptions = options;
        return this;
    }

    /// <summary>Configures the web client.</summary>
    public IdentityOptionsBuilder UseWebClientOptions(WebClientOptions options)
    {
        WebClientOptions = options;
        return this;
    }
}
