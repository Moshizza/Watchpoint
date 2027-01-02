using System.Net;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Audit.Contracts;
using Watchpoint.Events.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Maintenance.Contracts;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Channels;
using Watchpoint.Notifications.Internal;
using Watchpoint.Notifications.Internal.Channels;
using Watchpoint.Notifications.Internal.Channels.Push;
using Watchpoint.Notifications.Internal.Channels.Sms.Modem;
using Watchpoint.Notifications.Internal.Contacts;
using Watchpoint.Notifications.Internal.Outbox;
using Watchpoint.Notifications.Internal.Rosters;
using Watchpoint.Notifications.Internal.Routing;
using Watchpoint.Notifications.Internal.Storage;
using Watchpoint.Notifications.Internal.Templates;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Rights.Contracts;
using Watchpoint.Secrets.Contracts;
using Watchpoint.Storage.Contracts;
using Watchpoint.Testing.Time;
using Xunit;
using IdentityChangeContext = Watchpoint.Identity.Contracts.ChangeContext;

namespace Watchpoint.Notifications.Tests;

/// <summary>The notifications module wired by hand over SQLite, with fakes for identity, rights, maintenance, calendars, channels and the log.</summary>
internal sealed class NotificationsHarness : IDisposable
{
    private readonly RelayClient _client;
    private readonly SqliteConnection _connection = new("DataSource=:memory:");

    public NotificationsHarness(Action<NotificationsOptions>? configure = null)
    {
        _connection.Open();
        Clock = new TestClock(new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero));
        Factory = new SqliteFactory(_connection, Clock, Interceptor, OtherNode);
        using (var db = Factory.CreateDbContext())
        {
            db.Database.EnsureCreated();
        }

        var o = new NotificationsOptions { PublicWebUrl = "https://wp.example.com" };
        configure?.Invoke(o);
        Options = Microsoft.Extensions.Options.Options.Create(o);
        Config = new NotificationConfigStore(Factory);
        Outbox = new OutboxStore(Factory);
        Defaults = new DefaultTemplates();
        Schemas = new ModelSchemas();
        Renderer = new TemplateRenderer(new TemplateValidator(Schemas), Metrics);
        Catalog = new TemplateCatalog(Defaults);
        Messages = new MessageFactory(Catalog, Renderer, Options, () => "Main site", new RecipientNames(
            id => Users.Get(id).TryGetValue(out var user, out _) ? user.DisplayName : null,
            id => Groups.Get(id).TryGetValue(out var group, out _) ? group.Name : null,
            id => Locations.GetValueOrDefault(id) ?? [], Rights, Defaults, Clock));
        Verified = new VerifiedAddresses(Factory);
        Resolver = new RecipientResolver(Users, Groups, "Europe/Paris");
        Duty = new RosterDuty(Config, Calendar, () => "Europe/Paris");
        Timeline = new AlarmTimeline(Log, LogRegistry, Clock, NullLogger<AlarmTimeline>.Instance);
        Unreached = new UnreachedReport(Timeline, Events, Clock, NullLogger<UnreachedReport>.Instance);
        Router = new NotificationRouter(Outbox, Config, Resolver, new SubscriptionMatcher(Ancestors), new AlarmVisibility(Rights), new QuietHours(Calendar),
            Messages, Verified, Signal, Rights, Options, Clock, NullLogger<NotificationRouter>.Instance, Unreached, Maintenance, Duty);
        Calls = new RosterCalls(Outbox, Router, Unreached, Clock, NullLogger<RosterCalls>.Instance, Alarms);
        Rosters = new RosterService(Config, Duty, Resolver, Verified, Users, Audit, Clock, Calendars, NotifyActions);
        Channels = new ChannelRegistry([new FakeChannelFactory(this, ChannelKind.Email), new FakeChannelFactory(this, ChannelKind.Webhook), new FakeChannelFactory(this, ChannelKind.Sms), new LatePushFactory(this)], Config);
        Fallback = new FallbackRouter(Outbox, Config, Resolver, Verified, Messages, Signal, Clock, NullLogger<FallbackRouter>.Instance);
        Gate = new QuotaGate(Factory, Config, Options, Clock, NullLogger<QuotaGate>.Instance, Events);
        Summaries = new FloodSummaries(Factory, Config, Messages, Gate, Timeline, Clock, NullLogger<FloodSummaries>.Instance);
        var failures = new FinalFailures(Outbox, Timeline, Unreached);
        Reports = new DeliveryReports(Outbox, Config, Timeline, Fallback, failures, Options, Clock, NullLogger<DeliveryReports>.Instance, Vault);
        Modems = Desk("server-1");
        Worker = new DeliveryWorker(Outbox, Channels, new RetryPolicy([.. o.RetryDelays], o.CriticalFallbackAfter), Fallback, Gate, Summaries, Timeline, failures, Metrics, Options, Clock,
            NullLogger<DeliveryWorker>.Instance, Modems);
        Admin = new NotificationAdmin(Outbox, Channels, Config, Signal, Audit, Clock, Modems);
        Verification = new ContactVerification(Factory, Users, Router, Options, Clock);
        Contacts = new ContactService(Config, Outbox, Audit, Clock);
        _client = new RelayClient(Options, Clock, Relay, Relay);
        Site = new PushSite(Factory, _client, Config, Audit, Clock, NullLogger<PushSite>.Instance);
        Phones = new PushPhones(Factory, Site, Users, Clock, Vault);
        Sender = new PushSender(Factory, Site, Phones, Outbox, Timeline, () => "Main site", new QuietHours(Calendar), Clock, Alarms);
        Keeper = new PushKeeper(Site, Phones, Sender, Users, new NotificationsReady(), Clock, NullLogger<PushKeeper>.Instance);
    }

    public FakePushRelay Relay { get; } = new();

    public PushSite Site { get; }

    public PushPhones Phones { get; }

    public PushSender Sender { get; }

    public PushKeeper Keeper { get; }

    /// <summary>Gets who looks after the modems on this node, <c>server-1</c>.</summary>
    public ModemDesk Modems { get; }

    /// <summary>Another node, or this one after a restart.</summary>
    public ModemDesk Desk(string node, ChannelRegistry? channels = null) =>
        new(Factory, Config, channels ?? Channels, Gate, Clock, NullLogger<ModemDesk>.Instance, new ModemNode(node, null), Events);

    public TestClock Clock { get; }

    public FailingInterceptor Interceptor { get; } = new();

    public CountingNode OtherNode { get; } = new();

    public IDbContextFactory<NotificationsDbContext> Factory { get; }

    public IOptions<NotificationsOptions> Options { get; }

    public NotificationsMetrics Metrics { get; } = new();

    public FakeUsers Users { get; } = new();

    /// <summary>Gets the locations, each after its ancestors.</summary>
    public Dictionary<LocationId, IReadOnlyList<(LocationId Id, LocalizedName Name)>> Locations { get; } = [];

    public FakeGroups Groups { get; } = new();

    public FakeNotifyActions NotifyActions { get; } = new();

    public RosterDuty Duty { get; }

    public RosterService Rosters { get; }

    public RosterCalls Calls { get; }

    public FakeAlarmQuery Alarms { get; } = new();

    /// <summary>Gets the calendars that exist.</summary>
    public Watchpoint.Testing.Scheduling.FakeCalendarUsage Calendars { get; } = new("night", "holidays");

    public FakeRights Rights { get; } = new();

    public FakeMaintenance Maintenance { get; } = new();

    public FakeCalendar Calendar { get; } = new();

    public FakeVault Vault { get; } = new();

    public RecordingLog Log { get; } = new();

    public FakeRecordRegistry LogRegistry { get; } = new();

    public RecordingAudit Audit { get; } = new();

    public OutboxSignal Signal { get; } = new();

    public NotificationConfigStore Config { get; }

    public OutboxStore Outbox { get; }

    public DefaultTemplates Defaults { get; }

    public ModelSchemas Schemas { get; }

    public TemplateRenderer Renderer { get; }

    public TemplateCatalog Catalog { get; }

    public MessageFactory Messages { get; }

    public VerifiedAddresses Verified { get; }

    public RecipientResolver Resolver { get; }

    public NotificationRouter Router { get; }

    public ChannelRegistry Channels { get; }

    public AlarmTimeline Timeline { get; }

    public UnreachedReport Unreached { get; }

    public RecordingPublisher Events { get; } = new();

    public FallbackRouter Fallback { get; }

    public QuotaGate Gate { get; }

    public FloodSummaries Summaries { get; }

    public DeliveryWorker Worker { get; }

    public DeliveryReports Reports { get; }

    public NotificationAdmin Admin { get; }

    public ContactVerification Verification { get; }

    public ContactService Contacts { get; }

    /// <summary>What the fake channels do with each message (default: sent).</summary>
    public Func<string, ChannelMessage, DeliveryResult> Outcome { get; set; } = (_, _) => DeliveryResult.Sent("provider-1");

    /// <summary>Every message the fake channels received, with the instance.</summary>
    public List<(string Instance, ChannelMessage Message)> Delivered { get; } = [];

    /// <summary>What happens while a fake channel sends a message.</summary>
    public Func<ChannelMessage, Task>? WhileSending { get; set; }

    /// <summary>Gets the token the fake channel got with its last message.</summary>
    public CancellationToken Sending { get; private set; }

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public IEnumerable<LocationId> Ancestors(LocationId location) => [location, .. Parents.GetValueOrDefault(location) ?? []];

    public Dictionary<LocationId, List<LocationId>> Parents { get; } = [];

    /// <summary>Adds the default e-mail instance and a webhook endpoint.</summary>
    public async Task AddChannelsAsync()
    {
        await Config.SaveChannelAsync(Guid.CreateVersion7(), new ChannelDocument("email-default", ChannelKind.Email, Email: new EmailSettings("smtp.example.com", "wp@example.com")), Ct);
        await Config.SaveChannelAsync(Guid.CreateVersion7(), new ChannelDocument("ops-hook", ChannelKind.Webhook, Webhook: new WebhookSettings("https://hooks.example.com/x")), Ct);
    }

    /// <summary>A user with a verified e-mail address.</summary>
    public async Task<UserId> VerifiedUserAsync(string name, string language = "en", string? timeZone = null)
    {
        var id = Users.Add(name, email: name.ToLowerInvariant() + "@example.com", language: language, timeZone: timeZone);
        await VerifyAsync(id, ChannelKind.Email, name.ToLowerInvariant() + "@example.com");
        return id;
    }

    public async Task VerifyAsync(UserId user, ChannelKind channel, string address)
    {
        await using var db = await Factory.CreateDbContextAsync(Ct);
        var row = await db.Verifications.AsTracking().FirstOrDefaultAsync(v => v.UserId == user.Value && v.Channel == (short)channel, Ct);
        if (row is null)
        {
            row = new VerificationRecord { UserId = user.Value, Channel = (short)channel };
            db.Verifications.Add(row);
        }

        (row.Address, row.VerifiedAt, row.CodeHash) = (address, Clock.GetUtcNow(), null);
        await db.SaveChangesAsync(Ct);
    }

    public async Task<List<MessageRecord>> MessagesAsync()
    {
        await using var db = await Factory.CreateDbContextAsync(Ct);
        return await db.Messages.AsNoTracking().ToListAsync(Ct);
    }

    public async Task<List<RequestRecord>> RequestsAsync()
    {
        await using var db = await Factory.CreateDbContextAsync(Ct);
        return await db.Requests.AsNoTracking().ToListAsync(Ct);
    }

    public async Task<List<RosterCallRecord>> CallsAsync()
    {
        await using var db = await Factory.CreateDbContextAsync(Ct);
        return await db.RosterCalls.AsNoTracking().ToListAsync(Ct);
    }

    public static JsonElement JsonOf(string json) => JsonDocument.Parse(json).RootElement.Clone();

    public static NotificationRequest Request(NotificationKind kind, IReadOnlyList<RecipientRef> recipients, NotificationPriority priority = NotificationPriority.Normal,
        string model = "{}", IReadOnlyList<ChannelKind>? channels = null, NotificationContext? context = null, string? dedup = null) =>
        new(kind, recipients, channels, null, JsonOf(model), priority, context ?? new NotificationContext(Guid.NewGuid(), new NotificationIssuer("Tests")), DeduplicationKey: dedup);

    public static string AlarmModelJson(string title = "Door forced", int priority = 50) =>
        "{\"alarm\":{\"id\":\"a1\",\"title\":\"" + JsonEncodedText.Encode(title) + "\",\"priority\":" + priority.ToString(System.Globalization.CultureInfo.InvariantCulture)
        + ",\"priorityBand\":\"critical\",\"raisedAt\":\"2026-12-17T08:30:00Z\",\"procedure\":[]},\"source\":{\"name\":\"Door 1\",\"locationPath\":\"HQ / Lobby\"}}";

    public void Dispose()
    {
        Keeper.Dispose();
        _client.Dispose();
        Metrics.Dispose();
        Config.Dispose();
        _connection.Dispose();
    }

    private sealed class SqliteFactory(SqliteConnection connection, TimeProvider clock, params Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor[] interceptors) : IDbContextFactory<NotificationsDbContext>
    {
        public NotificationsDbContext CreateDbContext() =>
            new(new DbContextOptionsBuilder().UseSqlite(connection).UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking).AddInterceptors(interceptors).Options,
                new StorageContextInfo(NotificationsDbContext.ModuleName, StorageNaming.TablePrefixes, clock));
    }

    private sealed class FakeChannelFactory(NotificationsHarness harness, ChannelKind kind) : IChannelFactory
    {
        public ChannelKind Kind => kind;

        public INotificationChannel Create(StoredChannel channel) =>
            ModemDesk.IsModem(channel.Document) ? new GsmModemChannel(channel, harness.Modems, harness.Clock, harness.Vault) : new FakeChannel(harness, kind, channel.Document.InstanceId);
    }

    /// <summary>The real channel of mobile push; only the relay is a stand-in.</summary>
    private sealed class LatePushFactory(NotificationsHarness harness) : IChannelFactory
    {
        public ChannelKind Kind => ChannelKind.Push;

        public INotificationChannel Create(StoredChannel channel) => new PushChannelFactory(harness.Sender).Create(channel);
    }

    private sealed class FakeChannel(NotificationsHarness harness, ChannelKind kind, string instance) : INotificationChannel
    {
        public ChannelKind Kind => kind;

        public string InstanceId => instance;

        public async ValueTask<DeliveryResult> SendAsync(ChannelMessage message, CancellationToken ct)
        {
            harness.Delivered.Add((instance, message));
            harness.Sending = ct;
            if (harness.WhileSending is { } meanwhile)
            {
                await meanwhile(message);
            }

            return harness.Outcome(instance, message);
        }

        public ValueTask<ChannelTestResult> TestAsync(string address, CancellationToken ct) => ValueTask.FromResult(new ChannelTestResult(true, "250 OK " + address));
    }
}

/// <summary>Fails the next SaveChanges when armed (transaction tests).</summary>
internal sealed class FailingInterceptor : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
{
    public bool Armed { get; set; }

    /// <summary>Gets or sets when the database refuses to save.</summary>
    public Func<Microsoft.EntityFrameworkCore.DbContext, bool>? FailWhen { get; set; }

    /// <summary>Gets or sets which requests the database refuses.</summary>
    public Func<RequestRecord, bool> Refuses { get; set; } = _ => false;

    public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
        Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        if (Armed && eventData.Context?.ChangeTracker.Entries<MessageRecord>().Any() == true)
        {
            Armed = false;
            throw new DbUpdateException("injected failure");
        }

        if (eventData.Context is { } context && FailWhen?.Invoke(context) == true)
        {
            throw new DbUpdateException("refused");
        }

        if (eventData.Context?.ChangeTracker.Entries<RequestRecord>().Any(e => Refuses(e.Entity)) == true)
        {
            throw new DbUpdateException("refused");
        }

        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }
}

/// <summary>Another node that begins each counter right after this one found that there is none yet.</summary>
internal sealed class CountingNode : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
{
    private readonly HashSet<string> _begun = [];

    public bool Armed { get; set; }

    /// <summary>Gets the counters it began.</summary>
    public IReadOnlyCollection<string> Begun => _begun;

    public override async ValueTask<int> NonQueryExecutedAsync(System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandExecutedEventData eventData, int result,
        CancellationToken cancellationToken = default)
    {
        if (Armed && result == 0 && command.CommandText.StartsWith("UPDATE", StringComparison.Ordinal) && command.CommandText.Contains("quota_counters", StringComparison.Ordinal) && _begun.Add((string)command.Parameters["@scope"].Value!))
        {
            await using var insert = command.Connection!.CreateCommand();
            insert.Transaction = command.Transaction;
            insert.CommandText = $"INSERT INTO \"{command.CommandText.Split('"')[1]}\" (scope, window_start, count) VALUES (@scope, @start, 1)";
            foreach (var name in new[] { "@scope", "@start" })
            {
                var parameter = insert.CreateParameter();
                (parameter.ParameterName, parameter.Value) = (name, command.Parameters[name].Value);
                insert.Parameters.Add(parameter);
            }

            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        return result;
    }
}

internal sealed class FakeUsers : IUserDirectory
{
    private readonly Dictionary<UserId, User> _users = [];

    public event EventHandler<UserChangedEventArgs>? Changed;

    public UserId Add(string name, string? email = null, string? phone = null, string language = "en", string? timeZone = null, UserKind kind = UserKind.Person, bool enabled = true)
    {
        var id = UserId.New();
        _users[id] = new User(id, name.ToLowerInvariant(), name, email, phone, language, timeZone, kind, enabled, false, AuthSource.Local, null, null, null, null,
            new HashSet<ClientKind>(), [], SessionPolicy.Default, MfaPolicy.Inherit, null, false, null, null, 1);
        return id;
    }

    /// <summary>Changes a user, or deletes it with <see langword="null"/>.</summary>
    public void Change(UserId id, Func<User, User?> change)
    {
        var after = change(_users[id]);
        _users.Remove(id);
        if (after is not null)
        {
            _users[id] = after;
        }

        Changed?.Invoke(this, new UserChangedEventArgs(id, after is null ? "Deleted" : "Updated"));
    }

    public void SetEmail(UserId id, string email) => _users[id] = _users[id] with { Email = email };

    public Result<User> Get(UserId id) => _users.TryGetValue(id, out var u) ? u : Error.NotFound("identity.user.not_found", ("id", id));

    public Result<User> FindByLogin(string login) => Error.NotFound("identity.user.not_found", ("login", login));

    public Page<User> Query(UserQuery query, PageRequest page) => new([.. _users.Values], null);

    public Task<Result<UserId>> CreateAsync(NewUser user, string? initialPassword, IdentityChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> UpdateAsync(UserId id, UserUpdate update, long expectedVersion, IdentityChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> DeleteAsync(UserId id, IdentityChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> SetPasswordAsync(UserId id, string newPassword, bool mustChange, IdentityChangeContext ctx, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> ChangeOwnPasswordAsync(UserId id, string current, string newPassword, SessionId? currentSession, CancellationToken ct) => throw new NotSupportedException();
}

internal sealed class FakeGroups : IUserGroupService
{
    private readonly Dictionary<UserGroupId, UserGroup> _groups = [];

    public UserGroupId Add(params UserId[] members)
    {
        var id = UserGroupId.New();
        _groups[id] = new UserGroup(id, LocalizedName.Of("Group"), null, members, [], 1);
        return id;
    }

    public Result<UserGroup> Get(UserGroupId id) => _groups.TryGetValue(id, out var g) ? g : Error.NotFound("rights.group.not_found", ("id", id));

    public IReadOnlyList<UserGroup> List() => [.. _groups.Values];

    public Task<Result<UserGroup>> CreateAsync(LocalizedName name, string? description, IReadOnlyList<UserId> members, IReadOnlyList<UserId> managers, UserId actor, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<Result<UserGroup>> UpdateAsync(UserGroupId id, UserGroupUpdate update, long expectedVersion, UserId actor, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> DeleteAsync(UserGroupId id, UserId actor, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result<IReadOnlyList<UserId>>> BulkAsync(UserGroupId id, GroupBulkAction action, DateTimeOffset? parameter, UserId actor, CancellationToken ct) =>
        throw new NotSupportedException();
}

internal sealed class FakeRights : IRightsEvaluator
{
    private readonly HashSet<(UserId, string)> _grants = [];

    /// <summary>Gets the alarm scope per user: devices, or <see langword="null"/> for everything (default).</summary>
    public Dictionary<UserId, HashSet<DeviceId>?> Scopes { get; } = [];

    /// <summary>Gets the range of priorities per user; everybody else has all.</summary>
    public Dictionary<UserId, PriorityRange> Priorities { get; } = [];

    /// <summary>Gets the visible locations per user; everybody else sees every one.</summary>
    public Dictionary<UserId, HashSet<LocationId>> VisibleLocations { get; } = [];

    public void Grant(UserId user, string permission) => _grants.Add((user, permission));

    public bool HasPermission(UserId user, PermissionCode permission, DateTimeOffset now) => _grants.Contains((user, permission.Value));

    public AuthorizationDecision Authorize(UserId user, PermissionCode permission, AuthorizationTarget target, DateTimeOffset now, ClientKind? client = null)
    {
        var scope = GetVisibleScope(user, permission, now);
        var allowed = target switch
        {
            AuthorizationTarget.Device d => scope.ContainsDevice(d.Id),
            AuthorizationTarget.Location l => scope.ContainsLocation(l.Id),
            _ => scope.Everything,
        };
        return new AuthorizationDecision(allowed, new GrantConstraints(Priorities: Priorities.GetValueOrDefault(user)), null);
    }

    public IVisibleScope GetVisibleScope(UserId user, PermissionCode permission, DateTimeOffset now) =>
        new Scope(Scopes.TryGetValue(user, out var devices) ? devices : null, VisibleLocations.GetValueOrDefault(user));

    public IReadOnlyList<PriorityScope> GetPriorityScopes(UserId user, PermissionCode permission, DateTimeOffset now) => throw new NotSupportedException();

    public IReadOnlyList<GrantExplanation> Explain(UserId user, PermissionCode permission, AuthorizationTarget target, DateTimeOffset now) => throw new NotSupportedException();

    private sealed class Scope(HashSet<DeviceId>? devices, HashSet<LocationId>? locations) : IVisibleScope
    {
        public bool Everything => devices is null && locations is null;

        public IReadOnlySet<DeviceId>? Devices => devices;

        public IReadOnlySet<LocationId>? Locations => null;

        public DateTimeOffset ValidUntil => DateTimeOffset.MaxValue;

        public bool ContainsDevice(DeviceId id) => devices?.Contains(id) ?? true;

        public bool ContainsLocation(LocationId id) => locations?.Contains(id) ?? devices is null;
    }
}

internal sealed class FakeMaintenance : IMaintenanceStatus
{
    private readonly List<MaintenancePeriod> _active = [];

    public event Action<MaintenanceChange>? Changed;

    public IReadOnlyList<MaintenancePeriod> Active => _active;

    public bool IsSiteWide => _active.Any(p => p.Scope.WholeSite);

    public bool IsLocationSuspended(LocationId location) => _active.Any(p => p.Scope.WholeSite || p.Scope.Locations?.Contains(location) == true);

    public bool IsDeviceSuspended(DeviceId device) => IsSiteWide;

    public MaintenancePeriod Start(MaintenanceNotificationMode mode, UserGroupId? notifyGroup = null, UserId? startedBy = null, MaintenanceScope? scope = null)
    {
        var period = new MaintenancePeriod(Guid.NewGuid(), scope ?? MaintenanceScope.Site, "Upgrade", startedBy ?? UserId.New(), DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddHours(2),
            true, mode, false, notifyGroup, null, null, null, 1);
        _active.Add(period);
        Changed?.Invoke(new MaintenanceChange(period));
        return period;
    }

    public void End(MaintenancePeriod period)
    {
        _active.Remove(period);
        Changed?.Invoke(new MaintenanceChange(period with { EndedAt = DateTimeOffset.UnixEpoch.AddHours(1), EndReason = MaintenanceEndReason.Manual }));
    }
}

internal sealed class FakeCalendar : IQuietHoursCalendar
{
    public Dictionary<string, (DateTimeOffset From, DateTimeOffset To)> Periods { get; } = new(StringComparer.Ordinal);

    public bool IsActive(string calendarKey, DateTimeOffset instant) =>
        Periods.TryGetValue(calendarKey, out var p) && instant >= p.From && instant < p.To;

    public DateTimeOffset? NextTransition(string calendarKey, DateTimeOffset after) =>
        Periods.TryGetValue(calendarKey, out var p) ? (after < p.From ? p.From : after < p.To ? p.To : null) : null;
}

internal sealed class FakeVault : ISecretVault
{
    public Dictionary<SecretId, byte[]> Secrets { get; } = [];

    /// <summary>Gets or sets with which code it reads nothing.</summary>
    public string? Refuses { get; set; }

    public SecretId Add(string value)
    {
        var id = SecretId.New();
        Secrets[id] = System.Text.Encoding.UTF8.GetBytes(value);
        return id;
    }

    public Task<Result<SecretId>> CreateAsync(string name, SecretKind kind, SecretOwner owner, ReadOnlyMemory<byte> value, DateTimeOffset? expiresAt, CancellationToken ct) =>
        Task.FromResult<Result<SecretId>>(Add(System.Text.Encoding.UTF8.GetString(value.Span)));

    public Task<Result> ReplaceAsync(SecretId id, SecretOwner caller, ReadOnlyMemory<byte> value, DateTimeOffset? expiresAt, CancellationToken ct)
    {
        Secrets[id] = value.ToArray();
        return Task.FromResult(Result.Success());
    }

    public Task<Result<SecretValue>> ReadAsync(SecretId id, SecretOwner caller, string purpose, CancellationToken ct) =>
        Task.FromResult(Refuses is { } code ? Error.Unavailable(code) : Secrets.TryGetValue(id, out var v) ? (Result<SecretValue>)SecretValue.Copy(v) : SecretsErrors.NotFound(id.ToString()));

    public Task<Result> DeleteAsync(SecretId id, SecretOwner caller, CancellationToken ct)
    {
        Secrets.Remove(id);
        return Task.FromResult(Result.Success());
    }

    public Task<Result<SecretMetadata>> GetMetadataAsync(SecretId id, CancellationToken ct) =>
        Task.FromResult(Secrets.ContainsKey(id)
            ? (Result<SecretMetadata>)new SecretMetadata(id, "test", SecretKind.Password, new SecretOwner("Notifications", null), DateTimeOffset.UnixEpoch,
                DateTimeOffset.UnixEpoch, null, null, 1)
            : Error.NotFound("secrets.secret.not_found", ("id", id)));

    public Task<IReadOnlyList<SecretMetadata>> ListAsync(SecretOwner? owner, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result<int>> RewrapAllAsync(CancellationToken ct) => throw new NotSupportedException();
}

internal sealed class RecordingLog : IEventLogWriter
{
    public List<(LogStream? Stream, LogEnvelope Envelope)> Records { get; } = [];

    /// <summary>Gets or sets what happens while the log takes a record.</summary>
    public Func<Task>? Meanwhile { get; set; }

    public async ValueTask<IReadOnlyList<long>> AppendAsync(IReadOnlyList<LogEnvelope> records, CancellationToken ct)
    {
        await (Meanwhile?.Invoke() ?? Task.CompletedTask);
        ct.ThrowIfCancellationRequested();
        Records.AddRange(records.Select(r => ((LogStream?)null, r)));
        return [.. records.Select((_, i) => (long)i)];
    }

    public async ValueTask<long> AppendGlobalAsync(LogStream stream, LogEnvelope record, CancellationToken ct)
    {
        await (Meanwhile?.Invoke() ?? Task.CompletedTask);
        ct.ThrowIfCancellationRequested();
        Records.Add((stream, record));
        return 1L;
    }
}

internal sealed class FakeRecordRegistry : ILogRecordTypeRegistry
{
    public void Register<TBody>(string kind, int schemaVersion, System.Text.Json.Serialization.Metadata.JsonTypeInfo<TBody> typeInfo)
    {
    }

    public bool TryGetSchemaVersion(string kind, out int schemaVersion)
    {
        schemaVersion = 1;
        return true;
    }

    public bool CanRead(LogRecord record) => true;

    public JsonElement SerializeBody<TBody>(string kind, TBody body) => JsonSerializer.SerializeToElement(body, JsonSerializerOptions.Web);

    public TBody DeserializeBody<TBody>(string kind, JsonElement body) => body.Deserialize<TBody>(JsonSerializerOptions.Web)!;
}

internal sealed class RecordingAudit : IAuditSink
{
    public List<AuditRecord> Records { get; } = [];

    /// <summary>Gets or sets whether nothing can be written.</summary>
    public bool Fails { get; set; }

    public ValueTask WriteAsync(AuditRecord record, CancellationToken ct = default)
    {
        if (Fails)
        {
            throw new InvalidOperationException("No audit.");
        }

        Records.Add(record);
        return ValueTask.CompletedTask;
    }
}

/// <summary>An HTTP handler answering with fixed statuses and recording requests.</summary>
internal sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    public List<(HttpRequestMessage Request, string Body)> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add((request, body));
        return respond(request);
    }

    public static HttpResponseMessage Status(HttpStatusCode code, string body = "{}") => new(code) { Content = new StringContent(body) };
}

/// <summary>Records the system events published.</summary>
internal sealed class RecordingPublisher : ISystemEventPublisher
{
    public List<string> Kinds { get; } = [];

    public List<Guid> Ids { get; } = [];

    public List<IReadOnlyDictionary<string, WpValue>> Payloads { get; } = [];

    public ValueTask PublishAsync(Guid eventId, string kind, IReadOnlyDictionary<string, WpValue> payload, Guid? relatedEntity, RecordOrigin origin, CancellationToken ct)
    {
        Ids.Add(eventId);
        return PublishAsync(kind, payload, relatedEntity, origin, ct);
    }

    public ValueTask PublishAsync(string kind, IReadOnlyDictionary<string, WpValue> payload, Guid? relatedEntity, RecordOrigin origin, CancellationToken ct)
    {
        Kinds.Add(kind);
        Payloads.Add(payload);
        return ValueTask.CompletedTask;
    }
}

internal sealed class FakeNotifyActions : IAlarmNotifyActions
{
    public IReadOnlyList<AlarmNotifyAction> Live { get; set; } = [];

    /// <summary>What a draft leaves of them; <see langword="null"/>: the same.</summary>
    public IReadOnlyList<AlarmNotifyAction>? WithDraft { get; set; }

    public IReadOnlyList<AlarmNotifyAction> List(IReadOnlyCollection<Watchpoint.Configuration.Contracts.DraftEntry> draft) => draft.Count == 0 ? Live : WithDraft ?? Live;
}
