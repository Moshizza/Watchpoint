using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.Extensions.Logging;
using Shouldly;
using Watchpoint.Identity.Contracts;
using Watchpoint.Identity.Internal;
using Watchpoint.Identity.Internal.Audit;
using Watchpoint.Identity.Internal.Directory;
using Watchpoint.Identity.Internal.Lockout;
using Watchpoint.Identity.Internal.Mfa;
using Watchpoint.Identity.Internal.Passwords;
using Watchpoint.Identity.Internal.Providers;
using Watchpoint.Identity.Internal.Sessions;
using Watchpoint.Identity.Internal.Storage;
using Watchpoint.Identity.Internal.Tokens;
using Watchpoint.Kernel.Testing;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Identity.Tests;

internal sealed class TestIdentityHarness : IDisposable
{
    // Keeps the shared in-memory database alive; contexts open their own connections to it.
    private readonly SqliteConnection _keepAlive;

    public Microsoft.Extensions.Time.Testing.FakeTimeProvider Clock { get; }
    public IDbContextFactory<IdentityDbContext> DbFactory { get; }
    public Argon2PasswordHasher FastHasher { get; }
    public Argon2PasswordHasher RealHasher { get; }
    public PasswordPolicy PasswordPolicy { get; }
    public SigningKeyRing KeyRing { get; }
    public SessionRegistry SessionRegistry { get; }
    public RefreshTokenStore RefreshStore { get; }
    public JwtTokenService TokenService { get; }
    public LockoutService LockoutService { get; }
    public SignInRateLimiter RateLimiter { get; }
    public UserCache UserCache { get; }
    public UserDirectory UserDirectory { get; }
    public FakeSecretVault Vault { get; } = new();
    public RecordingAuditSink Audit { get; } = new();
    public RecordingSystemEventSink Events { get; } = new();
    public IdentityAuditor Auditor { get; }
    public WebAuthnService WebAuthn { get; }
    public MfaService Mfa { get; }
    public FakePermissionProvider Permissions { get; } = new();
    public ClientBindingOptions ClientBinding { get; set; } = new();
    public WebClientOptions Web { get; set; } = new();
    public List<ISessionAdmission> Admissions { get; } = [];
    public IdentityProviderStore Providers { get; }
    public FakeLdapConnector Ldap { get; } = new();
    public RecordingMappingTarget MappingTarget { get; } = new();
    public ExternalAccountProvisioner Provisioner { get; }
    public DirectorySignIn Directory { get; }

    public TestIdentityHarness(
        Microsoft.Extensions.Time.Testing.FakeTimeProvider? clock = null,
        PasswordPolicyOptions? policyOptions = null,
        MfaOptions? mfaOptions = null,
        WebAuthnOptions? webAuthnOptions = null,
        LockoutOptions? lockoutOptions = null,
        Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor? interceptor = null)
    {
        Clock = clock ?? TestTime.CreateProvider();
        // One connection per context, to a named shared-cache in-memory database: SessionRegistry.Touch persists on a
        // background task, and two contexts sharing one SqliteConnection fail with "unable to delete/modify
        // user-function due to active statements" when that write overlaps the test's own query.
        var connectionString = $"Data Source=file:identity-{Guid.NewGuid():N}?mode=memory&cache=shared";
        _keepAlive = new SqliteConnection(connectionString);
        _keepAlive.Open();

        // No tracking by default, as in production (PostgresProvider, ModuleContextActivator): a test harness that tracks
        // hides edit-in-place saves that persist nothing on PostgreSQL (T0.21).
        var builder = new DbContextOptionsBuilder<IdentityDbContext>().UseSqlite(connectionString).UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking);
        if (interceptor is not null)
        {
            builder.AddInterceptors(interceptor);
        }

        var options = builder.Options;

        var info = new StorageContextInfo("Identity", StorageNaming.TablePrefixes, Clock);
        DbFactory = new SimpleDbContextFactory(() => new SqliteIdentityDbContext(options, info));

        using (var db = DbFactory.CreateDbContext())
        {
            db.Database.EnsureCreated();
        }

        FastHasher = new Argon2PasswordHasher(Argon2PasswordHasher.TestParameters);
        RealHasher = new Argon2PasswordHasher(Argon2PasswordHasher.DefaultParameters);

        PasswordPolicy = new PasswordPolicy(policyOptions ?? new PasswordPolicyOptions(), DbFactory, FastHasher);
        KeyRing = new SigningKeyRing(Clock);
        SessionRegistry = new SessionRegistry(DbFactory, Clock);
        RefreshStore = new RefreshTokenStore(DbFactory, SessionRegistry, Clock);
        TokenService = new JwtTokenService(KeyRing, SessionRegistry, Clock);
        Auditor = new IdentityAuditor(Clock, Audit, Events);
        LockoutService = new LockoutService(DbFactory, Clock, lockoutOptions, auditor: Auditor);
        RateLimiter = new SignInRateLimiter(Clock);

        // Loaded as the start-up task does; in-memory SQLite completes at once.
        UserCache = new UserCache(DbFactory);
        UserCache.RefreshAsync(CancellationToken.None).IsCompletedSuccessfully.ShouldBeTrue();
        SessionRegistry.LoadAsync(CancellationToken.None).IsCompletedSuccessfully.ShouldBeTrue();

        UserDirectory = new UserDirectory(DbFactory, SessionRegistry, PasswordPolicy, FastHasher, Clock, LockoutService, policyOptions, Auditor, cache: UserCache);
        WebAuthn = new WebAuthnService(DbFactory, Clock, webAuthnOptions);
        Mfa = new MfaService(DbFactory, UserDirectory, FastHasher, Clock, WebAuthn, Auditor, mfaOptions, Permissions, Vault);
        Providers = new IdentityProviderStore(DbFactory, UserDirectory, Clock, Auditor, Vault, mappingTarget: MappingTarget);
        Provisioner = new ExternalAccountProvisioner(DbFactory, UserDirectory, Clock, MappingTarget);
        Directory = new DirectorySignIn(Providers, new LdapAuthenticator(Ldap, Providers), Provisioner);
    }

    public DirectorySignIn CreateDirectory(ILdapConnector connector, ILogger<LdapAuthenticator>? logger = null) =>
        new(Providers, new LdapAuthenticator(connector, Providers, logger), Provisioner);

    public AuthenticationService CreateAuthService(SignInRateLimiter? rateLimiter = null, Argon2PasswordHasher? hasher = null, ILogger<AuthenticationService>? logger = null,
        DirectorySignIn? directory = null) =>
        new(DbFactory, UserDirectory, hasher ?? FastHasher, TokenService, RefreshStore, SessionRegistry, LockoutService, rateLimiter ?? RateLimiter, Admissions, Clock,
            Mfa, Auditor, logger: logger, permissions: Permissions, binding: ClientBinding, directory: directory ?? Directory,
            web: new WebAccess(Web));

    public void Dispose()
    {
        Mfa.Dispose();
        UserCache.Dispose();
        KeyRing.Dispose();
        _keepAlive.Dispose();
    }

    /// <summary>The model with times SQLite can compare, so that the queries of the product run as they are.</summary>
    private sealed class SqliteIdentityDbContext(DbContextOptions options, StorageContextInfo info) : IdentityDbContext(options, info)
    {
        protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
        {
            base.ConfigureConventions(configurationBuilder);
            configurationBuilder.Properties<DateTimeOffset>().HaveConversion<DateTimeOffsetToBinaryConverter>();
        }
    }

    private sealed class SimpleDbContextFactory(Func<IdentityDbContext> factory) : IDbContextFactory<IdentityDbContext>
    {
        public IdentityDbContext CreateDbContext() => factory();
        public Task<IdentityDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(factory());
    }
}
