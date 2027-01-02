using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Audit.Contracts;
using Watchpoint.Events.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Time;
using Watchpoint.Kernel.Values;
using Watchpoint.Maintenance.Contracts;
using Watchpoint.Maintenance.Internal;
using Watchpoint.Maintenance.Internal.Storage;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Rights.Contracts;
using Watchpoint.Storage.Contracts;
using Watchpoint.Testing.Time;
using IdentityChangeContext = Watchpoint.Identity.Contracts.ChangeContext;

namespace Watchpoint.Maintenance.Tests;

/// <summary>A maintenance service, its collaborators and a SQLite-backed <see cref="MaintenanceDbContext"/> for the unit tests.</summary>
internal sealed class MaintenanceHarness : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");

    public MaintenanceHarness()
    {
        Clock = new TestClock();
        Registry = new FakeRegistry();
        Users = new FakeUserDirectory();
        Sessions = new FakeSessionRegistry();
        Rights = new FakeRightsEvaluator();
        Events = new RecordingEventPublisher();
        Audit = new RecordingAuditSink();
        Live = new RecordingLiveHubControl();

        _connection.Open();
        DbFactory = new SqliteFactory(_connection, Clock, new CommitWatcher(this));
        using (var db = DbFactory.CreateDbContext())
        {
            db.Database.EnsureCreated();
        }

        Status = new MaintenanceStatus(Registry);
        Impact = new ImpactCalculator(Sessions, Users, Rights, Registry);
        Service = new MaintenanceService(DbFactory, Status, Impact, Sessions, Users, Live, Events, Audit, Clock, NullLogger<MaintenanceService>.Instance);
        Admission = new MaintenanceAdmission(Status, Users, Rights, Clock);
        ScopeFilter = new MaintenanceScopeFilter(Status);
        Lease = new ManualLease();
        Timer = new MaintenanceTimerService(Service, Status, Lease, Clock, NullLogger<MaintenanceTimerService>.Instance);
    }

    /// <summary>Another node of the cluster, or this one after a restart: the same database and events, its own memory, sessions and connections.</summary>
    public (MaintenanceService Service, MaintenanceStatus Status, RecordingLiveHubControl Live, FakeSessionRegistry Sessions) AnotherNode()
    {
        var status = new MaintenanceStatus(Registry);
        var live = new RecordingLiveHubControl();
        var sessions = new FakeSessionRegistry();
        return (new MaintenanceService(DbFactory, status, Impact, sessions, Users, live, Events, Audit, Clock, NullLogger<MaintenanceService>.Instance), status, live, sessions);
    }

    /// <summary>What happens right after a transaction is committed, before the service that wrote goes on.</summary>
    public Func<Task>? AfterCommit { get; set; }

    /// <summary>The lease of the timers; the node of the harness has it from the start.</summary>
    public ManualLease Lease { get; }

    public TestClock Clock { get; }

    public FakeRegistry Registry { get; }

    public FakeUserDirectory Users { get; }

    public FakeSessionRegistry Sessions { get; }

    public FakeRightsEvaluator Rights { get; }

    public RecordingEventPublisher Events { get; }

    public RecordingAuditSink Audit { get; }

    public RecordingLiveHubControl Live { get; }

    public IDbContextFactory<MaintenanceDbContext> DbFactory { get; }

    public MaintenanceStatus Status { get; }

    public ImpactCalculator Impact { get; }

    public MaintenanceService Service { get; }

    public MaintenanceAdmission Admission { get; }

    public MaintenanceScopeFilter ScopeFilter { get; }

    public MaintenanceTimerService Timer { get; }

    /// <summary>Starts a period directly through <see cref="Service"/> (preview, then start) with sensible defaults.</summary>
    public async Task<MaintenancePeriod> StartAsync(MaintenanceScope scope, UserId actor, string reason = "Planned upgrade",
        DateTimeOffset? expectedEnd = null, bool autoEnd = true, MaintenanceNotificationMode notifications = MaintenanceNotificationMode.Continue)
    {
        var preview = await Service.PreviewImpactAsync(scope, actor, CancellationToken.None).ConfigureAwait(false);
        var request = new StartMaintenanceRequest(scope, reason, expectedEnd ?? Clock.GetUtcNow().AddHours(1), autoEnd, notifications,
            PauseNonSafetyAutomations: false, NotifyGroup: null, preview.TryGetValue(out var impact, out _) ? impact.ConfirmationToken : "");
        var started = await Service.StartAsync(request, actor, CancellationToken.None).ConfigureAwait(false);
        return started.TryGetValue(out var period, out var error) ? period : throw new InvalidOperationException(error.Code.Value);
    }

    public void Dispose()
    {
        Lease.Dispose();
        _connection.Dispose();
    }

    private sealed class SqliteFactory(SqliteConnection connection, TimeProvider clock, IInterceptor commits) : IDbContextFactory<MaintenanceDbContext>
    {
        public MaintenanceDbContext CreateDbContext() =>
            new(new DbContextOptionsBuilder().UseSqlite(connection).AddInterceptors(commits).UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking).Options,
                new StorageContextInfo(MaintenanceDbContext.ModuleName, StorageNaming.TablePrefixes, clock));
    }

    private sealed class CommitWatcher(MaintenanceHarness harness) : DbTransactionInterceptor
    {
        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default) =>
            harness.AfterCommit?.Invoke() ?? Task.CompletedTask;
    }
}

/// <summary>A lease this node holds until the test takes it away.</summary>
internal sealed class ManualLease : ILeaseGate, IDisposable
{
    private TaskCompletionSource<CancellationToken> _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource _lost = new();

    public ManualLease() => _held.SetResult(_lost.Token);

    public List<string> Asked { get; } = [];

    public async ValueTask<CancellationToken> WaitUntilHeldAsync(string lease, CancellationToken ct)
    {
        Asked.Add(lease);
        return await _held.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Another node has the lease now.</summary>
    public void Lose()
    {
        _held = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        _lost.Cancel();
    }

    /// <summary>This node has it again.</summary>
    public void Take()
    {
        _lost.Dispose();
        _lost = new CancellationTokenSource();
        _held.SetResult(_lost.Token);
    }

    public void Dispose() => _lost.Dispose();
}

/// <summary>Minimal in-memory location/device tree, enough for subtree and ancestor checks.</summary>
internal sealed class FakeRegistry : IRegistryReader
{
    private readonly Dictionary<LocationId, Location> _locations = [];
    private readonly Dictionary<DeviceId, Device> _devices = [];

    public long Revision => 1;

    public Site Site { get; } = new(SiteId.New(), new LocalizedName("Site", new Dictionary<string, string>()), "UTC", 1);

#pragma warning disable CS0067 // never raised: no test needs a registry change notification
    public event EventHandler<RegistryChangedEventArgs>? Changed;
#pragma warning restore CS0067

    public LocationId AddLocation(LocationId? parent, string name)
    {
        var id = LocationId.New();
        _locations[id] = new Location(id, parent, new LocalizedName(name, new Dictionary<string, string>()), LocationKind.Zone, "/" + name, 0, null, null, null, 0, 1);
        return id;
    }

    public DeviceId AddDevice(LocationId location)
    {
        var id = DeviceId.New();
        _devices[id] = new Device(id, new TypeRef(TypeId.FromTrusted("test.device"), new SemVersion(1, 0, 0)), ServerId.New(), null,
            id.Value.ToString(), null, "v", location, [], new Dictionary<string, WpValue>(), new Dictionary<CustomFieldId, WpValue>(),
            new HashSet<CapabilityId>(), null, true, false, false, DateTimeOffset.UtcNow, 1);
        return id;
    }

    public Result<Location> GetLocation(LocationId id) => _locations.TryGetValue(id, out var l) ? l : Error.NotFound("registry.location.not_found", ("id", id));

    public IReadOnlyList<Location> GetLocationTree() => [.. _locations.Values];

    public IReadOnlyList<Location> GetAncestors(LocationId id)
    {
        var chain = new List<Location>();
        var current = _locations.GetValueOrDefault(id);
        while (current?.ParentId is { } parentId && _locations.TryGetValue(parentId, out var parent))
        {
            chain.Insert(0, parent);
            current = parent;
        }

        return chain;
    }

    public Result<Server> GetServer(ServerId id) => throw new NotSupportedException();

    public Result<Device> GetDevice(DeviceId id) => _devices.TryGetValue(id, out var d) ? d : Error.NotFound("registry.device.not_found", ("id", id));

    public Result<Device> FindDeviceByNativeId(ServerId server, string nativeId) => throw new NotSupportedException();

    public IReadOnlyList<Server> GetServersOfConnection(ConnectionId connection) => [];

    public IReadOnlyList<Device> GetChildren(DeviceId parent) => [];

    public IReadOnlyList<DeviceLink> GetLinks(DeviceId device, LinkKind? kind = null, LinkDirection direction = LinkDirection.Both) => [];

    public Result<DeviceLink> GetLink(LinkId id) => RegistryErrors.LinkNotFound(id.Value.ToString());

    public Page<Device> QueryDevices(DeviceQuery query, PageRequest page)
    {
        ArgumentNullException.ThrowIfNull(query);
        var items = _devices.Values.AsEnumerable();
        if (query.LocationsSubtree is { } roots)
        {
            items = items.Where(d => IsWithin(d.LocationId, roots));
        }

        return new Page<Device>([.. items.OrderBy(d => d.Id.Value)], null);
    }

    public Page<Server> QueryServers(ServerQuery query, PageRequest page) => new([], null);

    public IReadOnlyList<Tag> GetTags() => [];

    public IReadOnlyList<TagFamily> GetTagFamilies() => [];

    public IReadOnlyList<CustomFieldDefinition> GetCustomFields(CustomFieldTarget target) => [];

    public DeviceEnrichment GetEnrichment(DeviceId id) => throw new NotSupportedException();

    private bool IsWithin(LocationId location, IReadOnlyList<LocationId> roots) =>
        roots.Contains(location) || GetAncestors(location).Any(a => roots.Contains(a.Id));
}

/// <summary>In-memory user directory; only <see cref="Add"/>, <see cref="Get"/> and <see cref="FindByLogin"/> are exercised.</summary>
internal sealed class FakeUserDirectory : IUserDirectory
{
    private readonly Dictionary<UserId, User> _users = [];

#pragma warning disable CS0067 // never raised: no test needs a user change notification
    public event EventHandler<UserChangedEventArgs>? Changed;
#pragma warning restore CS0067

    public UserId Add(string displayName, bool administrator = false)
    {
        var id = UserId.New();
        _users[id] = new User(id, displayName.ToLowerInvariant().Replace(' ', '.'), displayName, null, null, "en", null,
            UserKind.Person, true, administrator, AuthSource.Local, null, null, null, null,
            new HashSet<ClientKind>(), [], SessionPolicy.Default, MfaPolicy.Inherit, null, false, null, null, 1);
        return id;
    }

    public Result<User> Get(UserId id) => _users.TryGetValue(id, out var u) ? u : Error.NotFound("identity.user.not_found", ("id", id));

    public Result<User> FindByLogin(string login) =>
        _users.Values.FirstOrDefault(u => string.Equals(u.Login, login, StringComparison.OrdinalIgnoreCase)) is { } found
            ? found
            : Error.NotFound("identity.user.not_found", ("login", login));

    public Page<User> Query(UserQuery query, PageRequest page) => new([.. _users.Values], null);

    public Task<Result<UserId>> CreateAsync(NewUser user, string? initialPassword, IdentityChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> UpdateAsync(UserId id, UserUpdate update, long expectedVersion, IdentityChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> DeleteAsync(UserId id, IdentityChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> SetPasswordAsync(UserId id, string newPassword, bool mustChange, IdentityChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> ChangeOwnPasswordAsync(UserId id, string current, string newPassword, SessionId? currentSession, CancellationToken ct) => throw new NotSupportedException();
}

/// <summary>In-memory session registry; records <see cref="RevokeWhereAsync"/> calls for the revoke-reason assertions.</summary>
internal sealed class FakeSessionRegistry : ISessionRegistry
{
    private readonly Dictionary<SessionId, Session> _sessions = [];
    private readonly HashSet<SessionId> _revoked = [];

    public List<(string Reason, int Count)> RevokeWhereCalls { get; } = [];

    /// <summary>The next revocation fails, as when the database is away.</summary>
    public bool FailOnce { get; set; }

    public SessionId Add(UserId user, SessionSide side, ClientKind client, DateTimeOffset now)
    {
        var id = SessionId.New();
        _sessions[id] = new Session(id, user, client, "inst-" + id.Value, null, null, null, null, now, now, now.AddHours(8), null, null, Side: side);
        return id;
    }

    public IReadOnlyList<Session> ListActive(SessionQuery query) =>
        [.. _sessions.Values.Where(s => (query.UserId is null || s.UserId == query.UserId) && (query.ClientKind is null || s.ClientKind == query.ClientKind))];

    public Task<Result<Session>> GetAsync(SessionId id, CancellationToken ct) =>
        Task.FromResult<Result<Session>>(_sessions.TryGetValue(id, out var s) ? s : Error.NotFound("identity.session.not_found", ("id", id)));

    public Task<Result> RevokeAsync(SessionId id, string reason, UserId? actor, CancellationToken ct)
    {
        Forget(id);
        return Task.FromResult(Result.Success());
    }

    public Task<int> RevokeAllAsync(UserId user, string reason, UserId? actor, CancellationToken ct)
    {
        var ids = _sessions.Values.Where(s => s.UserId == user).Select(s => s.Id).ToList();
        foreach (var id in ids)
        {
            Forget(id);
        }

        return Task.FromResult(ids.Count);
    }

    public Task<int> RevokeWhereAsync(Func<Session, bool> predicate, string reason, CancellationToken ct)
    {
        if (FailOnce)
        {
            FailOnce = false;
            throw new IOException("the database is away");
        }

        var ids = _sessions.Values.Where(predicate).Select(s => s.Id).ToList();
        foreach (var id in ids)
        {
            Forget(id);
        }

        RevokeWhereCalls.Add((reason, ids.Count));
        return Task.FromResult(ids.Count);
    }

    /// <summary>As in the product: a session that is not known is not revoked.</summary>
    public bool IsRevoked(SessionId id) => _revoked.Contains(id);

    public void Touch(SessionId id)
    {
    }

    private void Forget(SessionId id)
    {
        _sessions.Remove(id);
        _revoked.Add(id);
    }
}

/// <summary>In-memory grant set for <c>IRightsEvaluator.HasPermission</c>; the other members are unused here.</summary>
internal sealed class FakeRightsEvaluator : IRightsEvaluator
{
    private readonly HashSet<(UserId User, string Permission)> _grants = [];

    public void Grant(UserId user, string permission) => _grants.Add((user, permission));

    public bool HasPermission(UserId user, PermissionCode permission, DateTimeOffset now) => _grants.Contains((user, permission.Value));

    public AuthorizationDecision Authorize(UserId user, PermissionCode permission, AuthorizationTarget target, DateTimeOffset now, ClientKind? client = null) =>
        throw new NotSupportedException();

    public IVisibleScope GetVisibleScope(UserId user, PermissionCode permission, DateTimeOffset now) => throw new NotSupportedException();

    public IReadOnlyList<PriorityScope> GetPriorityScopes(UserId user, PermissionCode permission, DateTimeOffset now) => throw new NotSupportedException();

    public IReadOnlyList<GrantExplanation> Explain(UserId user, PermissionCode permission, AuthorizationTarget target, DateTimeOffset now) => throw new NotSupportedException();
}

/// <summary>Records every published system event.</summary>
internal sealed class RecordingEventPublisher : ISystemEventPublisher
{
    public List<(string Kind, IReadOnlyDictionary<string, WpValue> Payload)> Published { get; } = [];

    public ValueTask PublishAsync(Guid eventId, string kind, IReadOnlyDictionary<string, WpValue> payload, Guid? relatedEntity, RecordOrigin origin, CancellationToken ct) =>
        PublishAsync(kind, payload, relatedEntity, origin, ct);

    public ValueTask PublishAsync(string kind, IReadOnlyDictionary<string, WpValue> payload, Guid? relatedEntity, RecordOrigin origin, CancellationToken ct)
    {
        Published.Add((kind, payload));
        return ValueTask.CompletedTask;
    }
}

/// <summary>Records every written audit record.</summary>
internal sealed class RecordingAuditSink : IAuditSink
{
    public List<AuditRecord> Records { get; } = [];

    public bool Fails { get; set; }

    public ValueTask WriteAsync(AuditRecord record, CancellationToken ct = default)
    {
        if (Fails)
        {
            throw new IOException("the file cannot be written");
        }

        Records.Add(record);
        return ValueTask.CompletedTask;
    }
}

/// <summary>Records calls that would tell the live hub to close or resync connections.</summary>
internal sealed class RecordingLiveHubControl : ILiveHubControl
{
    public int ConnectedSessions => 0;

    public int MaintenanceStartedCalls { get; private set; }

    public List<UserId> RightsChangedCalls { get; } = [];

    public List<SessionId> SessionRevokedCalls { get; } = [];

    public void RightsChanged(UserId user) => RightsChangedCalls.Add(user);

    public void SessionRevoked(SessionId session) => SessionRevokedCalls.Add(session);

    /// <summary>What the last call said about a session.</summary>
    public Func<SessionId, bool>? LosesAccess { get; private set; }

    public void MaintenanceStarted(Func<SessionId, bool> losesAccess)
    {
        MaintenanceStartedCalls++;
        LosesAccess = losesAccess;
    }
}
