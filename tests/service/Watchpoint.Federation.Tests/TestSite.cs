using System.Net;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Watchpoint.Audit.Contracts;
using Watchpoint.Federation.Contracts;
using Watchpoint.Federation.Internal;
using Watchpoint.Federation.Internal.Links;
using Watchpoint.Federation.Internal.Pairing;
using Watchpoint.Federation.Internal.Storage;
using Watchpoint.Identity.Contracts;
using Watchpoint.Integrations.Tests.Support;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Testing;
using Watchpoint.Secrets.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Federation.Tests;

/// <summary>One site: its own site CA, database, accounts and audit.</summary>
internal sealed class TestSite : IAsyncDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly string _data = Path.Combine(Path.GetTempPath(), "wp-fed-" + Guid.NewGuid().ToString("N")[..12]);
    private readonly ServiceProvider _secrets;
    private readonly LinkAudit _audit;

    /// <param name="name">Its name.</param>
    /// <param name="time">The clock.</param>
    /// <param name="client">How it reaches other sites.</param>
    /// <param name="options">The settings.</param>
    public TestSite(string name, TimeProvider time, IPairingClient? client = null, FederationOptions? options = null)
    {
        (Name, Time) = (name, time);
        Options = options ?? new FederationOptions { PublicAddresses = [$"https://{name}:7445"] };
        _connection.Open();
        using (var db = new Databases(_connection, time).CreateDbContext())
        {
            db.Database.EnsureCreated();
        }

        var services = new ServiceCollection().AddLogging().AddSingleton(time);
        services.AddWatchpointSecrets(new ConfigurationBuilder().Build(), o => (o.DataDirectory, o.NodeId, o.MasterKeyProvider) = (_data, "node-1", "file"));
        _secrets = services.BuildServiceProvider();
        Certificates = _secrets.GetRequiredService<ISiteCertificateService>();
        Client = client ?? new DirectClient();
        AuditGate = new FailingAudit(Audit);
        _audit = new LinkAudit(AuditGate, null, time, NullLogger<LinkAudit>.Instance);
        (Links, Listener, Service) = Node();
    }

    public string Name { get; }

    public TimeProvider Time { get; }

    public SiteId Id { get; } = SiteId.New();

    public UserId Admin { get; } = UserId.New();

    public FederationOptions Options { get; }

    public ISiteCertificateService Certificates { get; }

    public IPairingClient Client { get; }

    public Accounts Users { get; } = new();

    public RecordingAuditSink Audit { get; } = new();

    /// <summary>It is a cluster.</summary>
    public bool HasOtherNodes { get; set; }

    /// <summary>The audit takes nothing.</summary>
    public FailingAudit AuditGate { get; }

    public Licence Licence { get; } = new();

    public LinkStore Links { get; }

    public FederationListener Listener { get; }

    public LinkService Service { get; }

    public string Fingerprint => Certificates.GetCaFingerprintSha256();

    /// <summary>A node of this site: the same database, its own memory.</summary>
    public (LinkStore Links, FederationListener Listener, LinkService Service) Node()
    {
        var links = new LinkStore(new Databases(_connection, Time), NullLogger<LinkStore>.Instance);
        LinkService? service = null;
        var listener = new FederationListener(links, Options, Certificates, () => service!, Time, NullLoggerFactory.Instance);
        // The port stays closed unless a test opens it: in most of them the other site is called directly.
        service = new LinkService(links, new LocalSite(() => (Id, Name), () => HasOtherNodes), Certificates, Client, Options.Urls is ["https://127.0.0.1:0"] ? listener : new NoListener(), Licence, Options,
            Users, _audit, Time, NullLogger<LinkService>.Instance);
        return (links, listener, service);
    }

    public FederationDbContext Database() => new Databases(_connection, Time).CreateDbContext();

    /// <summary>Invites as <paramref name="role"/>; the other site may reach this one by its name.</summary>
    public async Task<CreatedInvitation> InviteAsync(FederationRole role, CancellationToken ct, params TestSite[] reachableFrom)
    {
        foreach (var other in reachableFrom)
        {
            ((DirectClient)other.Client).Sites[Options.PublicAddresses[0]] = this;
        }

        return (await Service.InviteAsync("a link", role, Admin, ct)).ShouldBeSuccess();
    }

    public async ValueTask DisposeAsync()
    {
        await Listener.DisposeAsync();
        Links.Dispose();
        await _audit.DisposeAsync();
        await _secrets.DisposeAsync();
        await _connection.DisposeAsync();
        if (Directory.Exists(_data))
        {
            Directory.Delete(_data, recursive: true);
        }
    }

    private sealed class Databases(SqliteConnection connection, TimeProvider time) : IDbContextFactory<FederationDbContext>
    {
        public FederationDbContext CreateDbContext() => new(
            new DbContextOptionsBuilder().UseSqlite(connection).UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking).Options,
            new StorageContextInfo(FederationDbContext.ModuleName, StorageNaming.TablePrefixes, time));
    }

    private sealed class NoListener : IFederationListener
    {
        public Task SyncAsync(CancellationToken ct) => Task.CompletedTask;
    }
}

/// <summary>An audit that can be away.</summary>
internal sealed class FailingAudit(IAuditSink inner) : IAuditSink
{
    public bool Fails { get; set; }

    public ValueTask WriteAsync(AuditRecord record, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Fails ? throw new InvalidOperationException("The audit is away.") : inner.WriteAsync(record, ct);
    }
}

internal sealed class Licence : IFederationLicence
{
    public bool AllowsCentral { get; set; } = true;
}

/// <summary>Calls the other site without a network.</summary>
internal sealed class DirectClient : IPairingClient
{
    public Dictionary<string, TestSite> Sites { get; } = [];

    public int Requests { get; private set; }

    /// <summary>The answer gets lost on its way back.</summary>
    public bool LosesAnswer { get; set; }

    public async Task<Result<PairAnswer>> PairAsync(Invitation invitation, PairRequest request, CancellationToken ct)
    {
        Requests++;
        if (!Sites.TryGetValue(invitation.Addresses[0], out var site))
        {
            return FedErrors.PairingUnreachable(invitation.Addresses);
        }

        var answer = await site.Service.PairAsync(request, IPAddress.Loopback, ct);
        return LosesAnswer ? FedErrors.PairingUnreachable(invitation.Addresses) : answer;
    }
}

/// <summary>The accounts of a site, as far as a link needs them.</summary>
internal sealed class Accounts : IUserDirectory
{
    private readonly Dictionary<UserId, User> _users = [];

    /// <summary>The next change or deletion breaks off.</summary>
    public bool FailsOnce { get; set; }

#pragma warning disable CS0067 // Nobody listens in these tests.
    public event EventHandler<UserChangedEventArgs>? Changed;
#pragma warning restore CS0067

    public IReadOnlyCollection<User> All => _users.Values;

    public Result<User> Get(UserId id) => _users.TryGetValue(id, out var user) ? user : IdentityErrors.UserNotFound(id);

    public Result<User> FindByLogin(string login) => _users.Values.FirstOrDefault(u => u.Login == login) is { } user ? user : IdentityErrors.UserNotFound(default);

    public Page<User> Query(UserQuery query, PageRequest page) => new([.. _users.Values], null);

    public Task<Result<UserId>> CreateAsync(NewUser user, string? initialPassword, ChangeContext ctx, CancellationToken ct)
    {
        var id = UserId.New();
        _users[id] = new User(id, user.Login, user.DisplayName, null, null, "en", null, user.Kind, user.Enabled, user.Administrator, user.AuthSource, null, null, null, null,
            new HashSet<ClientKind>(), [], SessionPolicy.Default, user.Mfa, null, false, null, null, 1);
        return Task.FromResult<Result<UserId>>(id);
    }

    public Task<Result> UpdateAsync(UserId id, UserUpdate update, long expectedVersion, ChangeContext ctx, CancellationToken ct)
    {
        BreakOff(ct);
        _users[id] = _users[id] with { Enabled = update.Enabled ?? _users[id].Enabled };
        return Task.FromResult(Result.Success());
    }

    public Task<Result> DeleteAsync(UserId id, ChangeContext ctx, CancellationToken ct)
    {
        BreakOff(ct);
        return Task.FromResult(_users.Remove(id) ? Result.Success() : IdentityErrors.UserNotFound(id));
    }

    private void BreakOff(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (FailsOnce)
        {
            FailsOnce = false;
            throw new InvalidOperationException("The database is away.");
        }
    }

    public Task<Result> SetPasswordAsync(UserId id, string newPassword, bool mustChange, ChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> ChangeOwnPasswordAsync(UserId id, string current, string newPassword, SessionId? currentSession, CancellationToken ct) => throw new NotSupportedException();
}
