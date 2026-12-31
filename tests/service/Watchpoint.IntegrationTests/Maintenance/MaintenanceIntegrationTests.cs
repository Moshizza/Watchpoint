using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Shouldly;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Audit.Contracts;
using Watchpoint.Events.Contracts;
using Watchpoint.Events.Internal;
using Watchpoint.Identity.Contracts;
using Watchpoint.Identity.Internal.Passwords;
using Watchpoint.IntegrationTests.Integrations;
using Watchpoint.IntegrationTests.Pipeline;
using Watchpoint.IntegrationTests.Rights;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Maintenance;
using Watchpoint.Maintenance.Contracts;
using Watchpoint.Model;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry;
using Watchpoint.Registry.Contracts;
using Watchpoint.Rights;
using Watchpoint.Rights.Contracts;
using Watchpoint.Rights.Internal.Evaluation;
using Watchpoint.Storage.Contracts;
using Watchpoint.Storage.Postgres;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;
using IdentityChangeContext = Watchpoint.Identity.Contracts.ChangeContext;
using RegistryChangeContext = Watchpoint.Registry.Contracts.ChangeContext;

namespace Watchpoint.IntegrationTests.Maintenance;

/// <summary>
/// Maintenance mode with a real PostgreSQL database and the real identity, rights and registry modules (spec MNT §15).
/// The live hub (API's WebSocket push) and audit sink are recording fakes: the real <c>Closing("maintenance")</c> delivery
/// and audit persistence are API's and AUD's own integration tests, not MNT's.
/// </summary>
[Trait("layer", "I")]
[Trait("spec", "MNT")]
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
public sealed class MaintenanceIntegrationTests(PostgresContainerFixture postgres, NatsContainerFixture nats) : IAsyncDisposable
{
    private const string Password = "SecureUserSecret1!";
    private static readonly DateTimeOffset Noon = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
    private static readonly RegistryChangeContext SeedContext = new(UserId.New(), "test", null, "seed");
    private static readonly IdentityChangeContext SystemCtx = new(null, "integration");

    private readonly List<IAsyncDisposable> _owned = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        foreach (var owned in Enumerable.Reverse(_owned))
        {
            await owned.DisposeAsync();
        }
    }

    [Fact]
    public async Task MNT_I_001_Sitewide_start_closes_operation_sessions_refuses_signin_end_restores_signin()
    {
        await using var node = await StartAsync(nameof(MNT_I_001_Sitewide_start_closes_operation_sessions_refuses_signin_end_restores_signin));
        var actor = await node.CreateUserAsync("mnt.admin.001", administrator: true);
        await node.CreateUserAsync("mnt.operator.001", administrator: false);

        var desktopSignIn = await node.SignInAsync("mnt.operator.001", new ClientContext(ClientKind.Desktop, "desk-1", Side: SessionSide.Operation));
        var webSignIn = await node.SignInAsync("mnt.operator.001", new ClientContext(ClientKind.Web, "web-1"));

        var preview = (await node.Maintenance.PreviewImpactAsync(MaintenanceScope.Site, actor, Ct)).Value;
        var started = (await node.Maintenance.StartAsync(
            new StartMaintenanceRequest(MaintenanceScope.Site, "Scheduled firmware upgrade", Noon.AddHours(2), ImpactConfirmationToken: preview.ConfirmationToken),
            actor, Ct)).Value;
        started.ShouldNotBeNull();

        // Both the desktop-operation and the web session are operation-side: both are revoked (spec MNT §5.1 point 5), and
        // the live hub is told once to Closing("maintenance") every connected client (the actual WebSocket push is API's own).
        node.Sessions.IsRevoked(desktopSignIn.Session).ShouldBeTrue();
        node.Sessions.IsRevoked(webSignIn.Session).ShouldBeTrue();
        node.Live.MaintenanceStartedCalls.ShouldBe(1);

        var refused = await node.Auth.SignInLocalAsync(new SignInRequest("mnt.operator.001", Password, new ClientContext(ClientKind.Web, "web-2")), Ct);
        refused.IsSuccess.ShouldBeFalse();
        refused.Error.Code.Value.ShouldBe("maintenance.active");

        await node.Maintenance.EndAsync(started.Id, actor, Ct);

        var allowed = await node.Auth.SignInLocalAsync(new SignInRequest("mnt.operator.001", Password, new ClientContext(ClientKind.Web, "web-3")), Ct);
        allowed.IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task MNT_I_002_Configuration_side_session_and_signin_unaffected_by_sitewide_maintenance()
    {
        await using var node = await StartAsync(nameof(MNT_I_002_Configuration_side_session_and_signin_unaffected_by_sitewide_maintenance));
        var actor = await node.CreateUserAsync("mnt.admin.002", administrator: true);
        await node.CreateUserAsync("mnt.operator.002", administrator: false);
        await node.CreateUserAsync("mnt.configurator.002", administrator: false);

        var operatorSignIn = await node.SignInAsync("mnt.operator.002", new ClientContext(ClientKind.Desktop, "desk-op", Side: SessionSide.Operation));
        var configuratorSignIn = await node.SignInAsync("mnt.configurator.002", new ClientContext(ClientKind.Desktop, "desk-cfg", Side: SessionSide.Configuration));

        var preview = (await node.Maintenance.PreviewImpactAsync(MaintenanceScope.Site, actor, Ct)).Value;
        await node.Maintenance.StartAsync(
            new StartMaintenanceRequest(MaintenanceScope.Site, "Scheduled firmware upgrade", Noon.AddHours(2), ImpactConfirmationToken: preview.ConfirmationToken),
            actor, Ct);

        // Configuration-side sessions are never closed (spec MNT §5.1 point 5), unlike the operation-side one.
        node.Sessions.IsRevoked(operatorSignIn.Session).ShouldBeTrue();
        node.Sessions.IsRevoked(configuratorSignIn.Session).ShouldBeFalse();

        // Admission only gates the effective operation side (spec MNT §5.2); a new configuration-side sign-in and its
        // refresh both keep working, i.e. the configurator can keep using the configuration UI ("publish" and the rest of
        // what it does once signed in belongs to the Configuration module's own integration tests, not MNT's).
        var newConfigSignIn = await node.Auth.SignInLocalAsync(
            new SignInRequest("mnt.configurator.002", Password, new ClientContext(ClientKind.Desktop, "desk-cfg-2", Side: SessionSide.Configuration)), Ct);
        newConfigSignIn.IsSuccess.ShouldBeTrue();
        var signed = (SignInOutcome.Signed)newConfigSignIn.Value;
        var refreshed = await node.Auth.RefreshAsync(signed.Tokens.RefreshToken, new ClientContext(ClientKind.Desktop, "desk-cfg-2", Side: SessionSide.Configuration), Ct);
        refreshed.IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task MNT_I_003_Other_system_events_keep_flowing_on_the_real_log_during_maintenance()
    {
        await using var node = await StartWithEventsAsync(nameof(MNT_I_003_Other_system_events_keep_flowing_on_the_real_log_during_maintenance));
        var actor = await node.CreateUserAsync("mnt.admin.003", administrator: true);

        var preview = (await node.Maintenance.PreviewImpactAsync(MaintenanceScope.Site, actor, Ct)).Value;
        await node.Maintenance.StartAsync(
            new StartMaintenanceRequest(MaintenanceScope.Site, "Scheduled firmware upgrade", Noon.AddHours(2), ImpactConfirmationToken: preview.ConfirmationToken),
            actor, Ct);

        // The service's own "maintenance.started" went through the real publisher onto the real WP_SYS stream (PIP §14) --
        // confirming maintenance is not somehow gating the event pipeline it itself depends on, rather than re-testing EVT's
        // own journal/export machinery (that's Watchpoint.IntegrationTests.Events's job). A second, unrelated kind published
        // while the period is still active (simulating e.g. an alarm module's own system event) lands too: nothing in MNT
        // intercepts or pauses WP_SYS -- event/state processing and history are explicitly unaffected (spec MNT §5.3).
        await node.Events.PublishAsync(
            "identity.signInFailed", new Dictionary<string, WpValue> { ["user"] = WpValue.String("someone") },
            null, RecordOrigin.System, Ct);

        var kinds = await node.ReadSysEventKindsAsync(2, Ct);
        kinds.ShouldContain("maintenance.started");
        kinds.ShouldContain("identity.signInFailed");
    }

    [Fact]
    public async Task MNT_I_004_Location_maintenance_on_building_C_excludes_only_its_subtree()
    {
        await using var node = await StartAsync(nameof(MNT_I_004_Location_maintenance_on_building_C_excludes_only_its_subtree));
        var site = await SeedAsync(node);
        var actor = await node.CreateUserAsync("mnt.admin.004", administrator: true);
        var operatorId = await node.CreateUserAsync("mnt.operator.004", administrator: false);
        var view = PermissionCode.FromTrusted("operate.devices.view");
        await node.Store.ReplaceAsync(operatorId, [Grant(operatorId, "operate.devices.view")], Ct);
        node.Rights.GetVisibleScope(operatorId, view, Noon).ContainsDevice(site.DoorC).ShouldBeTrue();
        node.Rights.GetVisibleScope(operatorId, view, Noon).ContainsDevice(site.DoorA).ShouldBeTrue();

        var operatorSignIn = await node.SignInAsync("mnt.operator.004", new ClientContext(ClientKind.Desktop, "desk-op", Side: SessionSide.Operation));

        var scope = MaintenanceScope.OfLocations([site.BuildingC]);
        var preview = (await node.Maintenance.PreviewImpactAsync(scope, actor, Ct)).Value;
        await node.Maintenance.StartAsync(
            new StartMaintenanceRequest(scope, "Building C rewiring", Noon.AddHours(2), ImpactConfirmationToken: preview.ConfirmationToken), actor, Ct);

        // Location mode never closes sessions (spec MNT §5.1 point 5) -- only the visible scope shrinks.
        node.Sessions.IsRevoked(operatorSignIn.Session).ShouldBeFalse();
        node.Rights.GetVisibleScope(operatorId, view, Noon).ContainsDevice(site.DoorC).ShouldBeFalse();
        node.Rights.GetVisibleScope(operatorId, view, Noon).ContainsDevice(site.DoorA).ShouldBeTrue(); // rest unaffected

        // MaintenanceScopeFilter re-raises RGT's Changed as rights.changed, triggering the API's live resync (RGT §6, MNT §5.1).
        // ALM's own reaction (losing live alarms for Building C) is ALM's integration test's concern, not MNT's: ALM has no
        // dependency on MNT today (spec MNT §2 lists it only as a future "used by", via NOT in M5).
        node.Sink.Calls.ShouldContain(c => c.Contains(operatorId));
    }

    [Fact]
    public async Task MNT_I_005_Two_nodes_know_the_same_periods_and_start_only_one()
    {
        var events = new RecordingEventPublisher();
        await using var a = await ConnectionNode.StartAsync(postgres, "mnt-i005", new NodeOptions(
            [new Watchpoint.Host.Modules.StateModule(), new Watchpoint.Host.Modules.HistoryModule(), new Watchpoint.Host.Modules.EventsModule(), new Watchpoint.Host.Modules.IdentityModule(), new Watchpoint.Host.Modules.RightsModule(), new Watchpoint.Host.Modules.MaintenanceModule()],
            new Dictionary<string, string?>(), services => services.AddSingleton<IWorkOwnership, RightsIntegrationTests.Clustered>(),
            services =>
            {
                services.AddSingleton<ISystemEventPublisher>(events);

                // Not the stand-ins of the test API: these nodes sign users in and end their sessions.
                services.AddSingleton<ISessionRegistry>(sp => sp.GetRequiredService<Watchpoint.Identity.Internal.Sessions.SessionRegistry>());
                services.AddSingleton<ITokenService, Watchpoint.Identity.Internal.Tokens.JwtTokenService>();
            }), Ct);
        T On<T>(ConnectionNode node)
            where T : notnull => node.Services.GetRequiredService<T>();
        var admin = (await On<IUserDirectory>(a).CreateAsync(new NewUser("chief", "chief", Administrator: true), Password, SystemCtx, Ct)).Value;
        (await On<IUserDirectory>(a).CreateAsync(new NewUser("guard", "guard"), Password, SystemCtx, Ct)).IsSuccess.ShouldBeTrue();
        await using var b = await a.StartAnotherAsync(Ct);
        var client = new ClientContext(ClientKind.Web, "guard", Side: SessionSide.Operation);
        Task<Result<SignInOutcome>> SignInOnBAsync() => On<IAuthenticationService>(b).SignInLocalAsync(new SignInRequest("guard", Password, client), Ct);
        async Task<Result<MaintenancePeriod>> StartOnAsync(ConnectionNode node, MaintenanceScope scope)
        {
            var end = On<TimeProvider>(node).GetUtcNow().AddHours(1);
            var preview = (await On<IMaintenanceService>(node).PreviewImpactAsync(scope, admin, Ct)).Value;
            return await On<IMaintenanceService>(node).StartAsync(new StartMaintenanceRequest(scope, "Core switch", end, ImpactConfirmationToken: preview.ConfirmationToken), admin, Ct);
        }

        async Task KnownAsync(ConnectionNode node, Func<IMaintenanceStatus, bool> known, string what) =>
            await Eventually.UntilAsync(() => known(On<IMaintenanceStatus>(node)), TimeSpan.FromSeconds(30), what, ct: Ct);
        var session = ((SignInOutcome.Signed)(await SignInOnBAsync()).Value).Tokens.Session;

        // Started on A: B refuses who may not operate now, and the session it gave is over.
        var site = (await StartOnAsync(a, MaintenanceScope.Site)).Value;
        await KnownAsync(b, s => s.IsSiteWide, "the period on B: " + b.Problems());
        (await SignInOnBAsync()).Error.Code.Value.ShouldBe("maintenance.active");
        await Eventually.UntilAsync(() => On<ISessionRegistry>(b).IsRevoked(session), TimeSpan.FromSeconds(30), "the session on B", ct: Ct);

        // Extended and ended on B: A follows.
        var extended = (await On<IMaintenanceService>(b).ExtendAsync(site.Id, site.ExpectedEnd.AddHours(1), null, admin, site.Version, Ct)).Value;
        await KnownAsync(a, s => s.Active.Single().Version == extended.Version, "the new end on A");
        (await On<IMaintenanceService>(b).EndAsync(site.Id, admin, Ct)).IsSuccess.ShouldBeTrue();
        await KnownAsync(a, s => s.Active.Count == 0, "the end on A");
        (await SignInOnBAsync()).IsSuccess.ShouldBeTrue();

        // Both at once: one of them, every time.
        for (var round = 0; round < 5; round++)
        {
            var results = await Task.WhenAll(new[] { a, b }.Select(n => StartOnAsync(n, MaintenanceScope.Site)));
            results.Count(r => r.IsSuccess).ShouldBe(1);
            results.Single(r => !r.IsSuccess).Error.Code.Value.ShouldBe("maintenance.already_active");
            var started = results.Single(r => r.IsSuccess).Value;
            var ends = await Task.WhenAll(new[] { a, b }.Select(n => On<IMaintenanceService>(n).EndAsync(started.Id, admin, Ct)));
            ends.Count(e => e.IsSuccess).ShouldBe(1);
        }

        // Sent once, though both nodes hold the timers (the lease has its own tests), and no reason to read the periods again.
        var last = (await StartOnAsync(a, MaintenanceScope.Site)).Value;

        // The new one comes into force before the ended one goes (§5.1): for a moment B may have both.
        await KnownAsync(b, s => s.Active.Select(p => p.Id).SequenceEqual([last.Id]), "only the last period on B");
        var revision = await RevisionAsync();
        var soon = last with { ExpectedEnd = On<TimeProvider>(a).GetUtcNow().AddMinutes(4) };
        await Task.WhenAll(Enumerable.Range(0, 8).Select(i => On<Watchpoint.Maintenance.Internal.MaintenanceService>(i % 2 == 0 ? a : b).HandleTimeAsync(soon, Ct)));
        events.Kinds.Count(k => k == "maintenance.reminder").ShouldBe(1);
        events.Kinds.Count(k => k == "maintenance.ended").ShouldBe(6);
        (await RevisionAsync()).ShouldBe(revision);
        On<IConfigurationRevisions>(b).Behind.ShouldBeEmpty();

        Task<long> RevisionAsync() => a.ScalarAsync<long>("SELECT revision FROM wp_config.module_revisions WHERE module = 'Maintenance'", Ct);
    }

    private static RightGrant Grant(UserId user, string permission, GrantScope? scope = null) =>
        new(RightGrantId.New(), user, PermissionCode.FromTrusted(permission), scope ?? GrantScope.All, null, GrantConstraints.None, new GrantSource.Manual(), Noon, user);

    private static async Task<Site3> SeedAsync(Node node)
    {
        var siteId = SiteId.New();
        var root = LocationId.New();
        var a = LocationId.New();
        var c = LocationId.New();
        var serverA = ServerId.New();
        var serverC = ServerId.New();
        var doorA = DeviceId.New();
        var doorC = DeviceId.New();
        static LocalizedName N(string s) => new(s, new Dictionary<string, string>());
        TypeRef door = new(TypeId.FromTrusted("ac.door"), SemVersion.Parse("1.0.0").Value);
        Device Door(DeviceId id, LocationId at, ServerId server, string native) => new(
            id, door, server, null, native, null, "v", at, [], new Dictionary<string, WpValue>(), new Dictionary<CustomFieldId, WpValue>(),
            new HashSet<CapabilityId>(), null, true, false, false, default, 0);
        TypeRef genericServer = new(TypeId.FromTrusted("generic.server"), SemVersion.Parse("1.0.0").Value);
        Server Srv(ServerId id, LocationId at, string native) => new(
            id, genericServer, ConnectionId.New(), null, native, null, "v", at, [], new Dictionary<string, WpValue>(), true, false, 0);

        var batch = new RegistryChangeBatch([
            new RegistryChange.UpdateSite(new Site(siteId, N("Site"), "UTC", 0)),
            new RegistryChange.UpsertLocation(new Location(root, null, N("Root"), LocationKind.Site, "", 0, null, null, null, 0, 0)),
            new RegistryChange.UpsertLocation(new Location(a, root, N("Building A"), LocationKind.Building, "", 0, null, null, null, 0, 0)),
            new RegistryChange.UpsertLocation(new Location(c, root, N("Building C"), LocationKind.Building, "", 0, null, null, null, 1, 0)),
            new RegistryChange.UpsertServer(Srv(serverA, a, "srv-a")),
            new RegistryChange.UpsertServer(Srv(serverC, c, "srv-c")),
            new RegistryChange.UpsertDevice(Door(doorA, a, serverA, "door-a")),
            new RegistryChange.UpsertDevice(Door(doorC, c, serverC, "door-c")),
        ]);
        (await node.Writer.ApplyAsync(batch, SeedContext, Ct)).IsSuccess.ShouldBeTrue();
        return new Site3(a, c, doorA, doorC);
    }

    private sealed record Site3(LocationId BuildingA, LocationId BuildingC, DeviceId DoorA, DeviceId DoorC);

    private async Task<Node> StartAsync(string name)
    {
        var db = await postgres.CreateDatabaseAsync(nameof(MaintenanceIntegrationTests) + "." + name, Ct);
        _owned.Add(db);

        var services = BaseServices(db);
        var live = new RecordingLiveHubControl();
        var events = new RecordingEventPublisher();
        var sink = new CollectingSink();
        services.AddSingleton<ILiveHubControl>(live);
        services.AddSingleton<ISystemEventPublisher>(events);
        services.AddSingleton<IRightsChangedSink>(sink);

        var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IStorageStartup>().MigrateAsync(Ct);
        await provider.LoadIdentityAsync(Ct);
        await RegistryModule.LoadAsync(provider, Ct);
        return new Node(provider, live, events, sink);
    }

    private async Task<Node> StartWithEventsAsync(string name)
    {
        await nats.StartAsync(Ct);
        var db = await postgres.CreateDatabaseAsync(nameof(MaintenanceIntegrationTests) + "." + name, Ct);
        _owned.Add(db);
        var pipeline = await PipelineNode.StartAsync(nats.Url, PipelineNode.OptionsFor(nats.CreateScope(name)), Ct);
        _owned.Add(pipeline);
        Watchpoint.History.Internal.HistoryJson.RegisterKinds(pipeline.Registry);

        var catalogue = new SystemEventCatalogue();
        InitialCatalogue.Register(catalogue);
        var publisher = new SystemEventPublisher(catalogue, pipeline.Writer, pipeline.Registry, TimeProvider.System);

        var services = BaseServices(db);
        var live = new RecordingLiveHubControl();
        var sink = new CollectingSink();
        services.AddSingleton<ISystemEventCatalogue>(catalogue);
        services.AddSingleton<ILiveHubControl>(live);
        services.AddSingleton<ISystemEventPublisher>(publisher);
        services.AddSingleton<IRightsChangedSink>(sink);

        var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IStorageStartup>().MigrateAsync(Ct);
        await provider.LoadIdentityAsync(Ct);
        await RegistryModule.LoadAsync(provider, Ct);

        // The catalogue of this test is built by hand: it takes the events the module declares, as EVT's own does.
        foreach (var definition in provider.GetServices<SystemEventDefinition>())
        {
            catalogue.Register(definition);
        }

        await Watchpoint.Maintenance.MaintenanceModule.LoadAsync(provider, Ct);

        return new Node(provider, live, publisher, sink, pipeline);
    }

    private static ServiceCollection BaseServices(PostgresDatabase db)
    {
        var cs = new NpgsqlConnectionStringBuilder(db.ConnectionString);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:Databases:default:Host"] = cs.Host,
            ["Database:Databases:default:Port"] = cs.Port.ToString(CultureInfo.InvariantCulture),
            ["Database:Databases:default:Name"] = cs.Database,
            ["Database:Databases:default:Username"] = cs.Username,
            ["Database:Databases:default:PasswordDev"] = cs.Password,
            ["Database:Databases:default:Tls"] = "Disable",
            ["Database:AllowInsecureRemote"] = "true",
        }).Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(new FixedTime(Noon));
        services.AddWatchpointStorage(configuration, isDevelopment: true);
        services.AddPostgresStorage();
        services.AddWatchpointModel();
        services.AddWatchpointRegistry(SiteId.New());
        services.AddSingleton<IRightsUserLookup>(sp => new MirroringRightsUsers((IUserDirectory)sp.GetRequiredService<IUserDirectory>()));
        services.AddSingleton<IRightsCalendars, AlwaysActiveCalendar>();
        services.AddWatchpointRights();
        services.AddIdentityModule(b => b.UseArgon2Parameters(Argon2PasswordHasher.TestParameters));
        services.AddSingleton<IAuditSink, NoAudit>();
        services.AddWatchpointMaintenance();
        return services;
    }

    private sealed class Node(ServiceProvider provider, RecordingLiveHubControl live, ISystemEventPublisher events, CollectingSink sink, PipelineNode? pipeline = null) : IAsyncDisposable
    {
        public IAuthenticationService Auth => provider.GetRequiredService<IAuthenticationService>();

        public IUserDirectory Dir => provider.GetRequiredService<IUserDirectory>();

        public ISessionRegistry Sessions => provider.GetRequiredService<ISessionRegistry>();

        public IMaintenanceService Maintenance => provider.GetRequiredService<IMaintenanceService>();

        public IRightsEvaluator Rights => provider.GetRequiredService<IRightsEvaluator>();

        public IGrantStore Store => provider.GetRequiredService<IGrantStore>();

        public IRegistryWriter Writer => provider.GetRequiredService<IRegistryWriter>();

        public RecordingLiveHubControl Live => live;

        public ISystemEventPublisher Events => events;

        public CollectingSink Sink => sink;

        public async Task<UserId> CreateUserAsync(string login, bool administrator)
        {
            var created = await Dir.CreateAsync(new NewUser(login, login, Administrator: administrator), Password, SystemCtx, Ct);
            created.IsSuccess.ShouldBeTrue();
            await Store.ReplaceAsync(created.Value, [], Ct);
            return created.Value;
        }

        public async Task<TokenPair> SignInAsync(string login, ClientContext client)
        {
            var result = await Auth.SignInLocalAsync(new SignInRequest(login, Password, client), Ct);
            result.IsSuccess.ShouldBeTrue();
            return ((SignInOutcome.Signed)result.Value).Tokens;
        }

        /// <summary>Reads at most <paramref name="expected"/> distinct <c>sysEvent</c> kinds off the real WP_SYS stream (MNT-I-003 only).</summary>
        public async Task<HashSet<string>> ReadSysEventKindsAsync(int expected, CancellationToken ct)
        {
            var found = new HashSet<string>();
            await using var consumer = pipeline!.Consumers.CreateDurable("mnt-i-003", LogStream.Sys, [Watchpoint.History.Contracts.HistoryRecordKinds.SysEvent], new LogConsumerOptions(100, TimeSpan.FromMilliseconds(100)));

            // LogConsumer.ReadBatchesAsync only ever yields a batch once one has messages: an idle stream never hands
            // control back on its own. A linked, timed cancellation is the only way to bound the wait cooperatively.
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TestTimeouts.Container);
            try
            {
                await foreach (var batch in consumer.ReadBatchesAsync(cts.Token))
                {
                    foreach (var record in batch.Records)
                    {
                        found.Add(record.Envelope.Kind == Watchpoint.History.Contracts.HistoryRecordKinds.SysEvent
                            ? pipeline.Registry.DeserializeBody<Watchpoint.History.Contracts.SysEventBody>(Watchpoint.History.Contracts.HistoryRecordKinds.SysEvent, record.Envelope.Body).Kind
                            : record.Envelope.Kind);
                    }

                    await batch.AckAsync(cts.Token);
                    if (found.Count >= expected)
                    {
                        break;
                    }
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Timed out waiting for the expected count; return what arrived so far and let the assertion report it.
            }

            return found;
        }

        public async ValueTask DisposeAsync() => await provider.DisposeAsync();
    }

    private sealed class NoAudit : IAuditSink
    {
        public ValueTask WriteAsync(AuditRecord record, CancellationToken ct = default) => ValueTask.CompletedTask;
    }

    private sealed class CollectingSink : IRightsChangedSink
    {
        public List<IReadOnlyCollection<UserId>> Calls { get; } = [];

        public void RightsChanged(IReadOnlyCollection<UserId> users) => Calls.Add(users);
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class AlwaysActiveCalendar : IRightsCalendars
    {
        public event EventHandler? Changed
        {
            add { }
            remove { }
        }

        public bool Exists(string calendarKey) => true;

        public bool IsActive(string calendarKey, DateTimeOffset instant) => true;

        public DateTimeOffset? NextTransition(string calendarKey, DateTimeOffset after) => null;
    }

    /// <summary>Mirrors the real <see cref="IUserDirectory"/> for RGT's lighter-weight lookup, so both modules agree on who is an administrator.</summary>
    private sealed class MirroringRightsUsers(IUserDirectory users) : IRightsUserLookup
    {
        public event EventHandler<UserId>? UserChanged
        {
            add { }
            remove { }
        }

        public RightsUser? Find(UserId id) => users.Get(id).TryGetValue(out var user, out _)
            ? new RightsUser(UserKind.Person, true, user.Administrator, null, null)
            : null;
    }

    private sealed class RecordingLiveHubControl : ILiveHubControl
    {
        public int ConnectedSessions => 0;

        public int MaintenanceStartedCalls { get; private set; }

        public void RightsChanged(UserId user)
        {
        }

        public void SessionRevoked(SessionId session)
        {
        }

        public void MaintenanceStarted(Func<SessionId, bool> losesAccess) => MaintenanceStartedCalls++;
    }

    private sealed class RecordingEventPublisher : ISystemEventPublisher
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _kinds = new();

        public IReadOnlyList<string> Kinds => [.. _kinds];

        public ValueTask PublishAsync(Guid eventId, string kind, IReadOnlyDictionary<string, WpValue> payload, Guid? relatedEntity, RecordOrigin origin, CancellationToken ct) =>
            PublishAsync(kind, payload, relatedEntity, origin, ct);

        public ValueTask PublishAsync(string kind, IReadOnlyDictionary<string, WpValue> payload, Guid? relatedEntity, RecordOrigin origin, CancellationToken ct)
        {
            _kinds.Enqueue(kind);
            return ValueTask.CompletedTask;
        }
    }
}
