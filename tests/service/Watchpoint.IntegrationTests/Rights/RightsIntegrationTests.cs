using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Api.Contracts;
using Watchpoint.Commands.Contracts;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Model;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Registry;
using Watchpoint.Registry.Contracts;
using Watchpoint.Rights;
using Watchpoint.Rights.Contracts;
using Watchpoint.Rights.Internal.Adapters;
using Watchpoint.Rights.Internal.Configuration;
using Watchpoint.Rights.Internal.Copy;
using Watchpoint.Rights.Internal.Evaluation;
using Watchpoint.Rights.Internal.Groups;
using Watchpoint.Rights.Internal.Storage;
using Watchpoint.Storage.Contracts;
using Watchpoint.Storage.Postgres;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;
using RegistryChangeContext = Watchpoint.Registry.Contracts.ChangeContext;

namespace Watchpoint.IntegrationTests.Rights;

/// <summary>
/// Rights with a real PostgreSQL database and the real registry (spec RGT §15). Each test starts nodes on one database; the
/// evaluator, grant store, persistence, registry and adapters are the production ones.
/// </summary>
[Trait("layer", "I")]
[Trait("spec", "RGT")]
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
public sealed class RightsIntegrationTests(PostgresContainerFixture postgres) : IAsyncDisposable
{
    private static readonly DateTimeOffset Noon = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
    private readonly List<IAsyncDisposable> _owned = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        foreach (var o in _owned)
        {
            await o.DisposeAsync();
        }
    }

    [Fact]
    public async Task RGT_I_001_Operator_with_building_A_grants_sees_only_building_A()
    {
        await using var node = await StartAsync(nameof(RGT_I_001_Operator_with_building_A_grants_sees_only_building_A));
        var site = await SeedAsync(node);
        var op = node.AddUser();
        await node.Store.ReplaceAsync(op, [Grant(op, "operate.devices.view", new GrantScope(LocationsSubtree: [site.BuildingA]))], Ct);

        var scope = node.Evaluator.GetVisibleScope(op, PermissionCode.FromTrusted("operate.devices.view"), Noon);
        scope.ContainsDevice(site.DoorA).ShouldBeTrue();
        scope.ContainsDevice(site.DoorB).ShouldBeFalse();

        // what GET /api/v1/devices does with the visible scope (REG §11)
        var current = new Principal(op, false);
        var apiScope = await node.PermissionAdapter.GetVisibleScopeAsync(current, PermissionCode.FromTrusted("operate.devices.view"), Ct);
        var listed = node.Reader.QueryDevices(new DeviceQuery(Within: apiScope.Devices), new Watchpoint.Kernel.Paging.PageRequest(100)).Items;
        listed.Select(d => d.Id).ShouldBe([site.DoorA]);
        (await node.PermissionAdapter.GetVisibleScopeAsync(new Principal(node.AddUser(admin: true), true), PermissionCode.FromTrusted("operate.devices.view"), Ct)).IsEverything.ShouldBeTrue();
    }

    [Fact]
    public async Task RGT_I_002_Rights_reduced_while_connected_publishes_rights_changed_and_denies_the_next_call()
    {
        await using var node = await StartAsync(nameof(RGT_I_002_Rights_reduced_while_connected_publishes_rights_changed_and_denies_the_next_call));
        var site = await SeedAsync(node);
        var op = node.AddUser();
        var view = PermissionCode.FromTrusted("operate.devices.view");
        await node.Store.ReplaceAsync(op, [Grant(op, "operate.devices.view")], Ct);
        (await node.PermissionAdapter.HasPermissionAsync(new Principal(op, false), view, Ct)).ShouldBeTrue();
        node.Evaluator.GetVisibleScope(op, view, Noon).ContainsDevice(site.DoorB).ShouldBeTrue(); // the connected client's live scope

        await node.Store.ReplaceAsync(op, [Grant(op, "operate.devices.view", new GrantScope(LocationsSubtree: [site.BuildingA]))], Ct);

        node.Sink.Calls.Single().ShouldBe([op]); // the API re-filters its live subscriptions on this (API §8.6)
        node.Evaluator.GetVisibleScope(op, view, Noon).ContainsDevice(site.DoorB).ShouldBeFalse();
        node.Evaluator.Authorize(op, view, new AuthorizationTarget.Device(site.DoorB), Noon).Allowed.ShouldBeFalse();

        await node.Store.ReplaceAsync(op, [], Ct);
        (await node.PermissionAdapter.HasPermissionAsync(new Principal(op, false), view, Ct)).ShouldBeFalse(); // 403 on the next REST call
    }

    [Fact]
    public async Task RGT_I_003_Command_denied_outside_schedule()
    {
        await using var node = await StartAsync(nameof(RGT_I_003_Command_denied_outside_schedule));
        var site = await SeedAsync(node);
        var op = node.AddUser();
        await node.Store.ReplaceAsync(op, [Grant(op, "commands.openable.open", schedule: "office")], Ct);
        var authorizer = new CommandAuthorizer(node.Evaluator, node.Time);
        var command = OpenCommand();
        var device = node.Reader.GetDevice(site.DoorA).Value;
        var issuer = new CommandIssuer.User(op, SessionId.New(), ClientKind.Desktop, null);

        authorizer.Authorize(issuer, device, command, Risk.Normal, new Dictionary<string, WpValue>(), Noon).Allowed.ShouldBeTrue();
        var denied = authorizer.Authorize(issuer, device, command, Risk.Normal, new Dictionary<string, WpValue>(), Noon.AddHours(9));
        denied.Allowed.ShouldBeFalse();
        denied.Denial!.Code.Value.ShouldBe("commands.outside_schedule");
    }

    [Fact]
    public async Task RGT_I_004_Four_eyes_command_via_grant_constraint()
    {
        await using var node = await StartAsync(nameof(RGT_I_004_Four_eyes_command_via_grant_constraint));
        var site = await SeedAsync(node);
        var op = node.AddUser();
        var approver = node.AddUser();
        await node.Store.ReplaceAsync(op, [Grant(op, "commands.openable.open", constraints: new GrantConstraints(RequireReason: true, RequireFourEyes: true))], Ct);
        await node.Store.ReplaceAsync(approver, [Grant(approver, "commands.approve", new GrantScope(LocationsSubtree: [site.BuildingA]))], Ct);
        var authorizer = new CommandAuthorizer(node.Evaluator, node.Time);
        var device = node.Reader.GetDevice(site.DoorA).Value;

        var decision = authorizer.Authorize(new CommandIssuer.User(op, SessionId.New(), ClientKind.Desktop, null), device, OpenCommand(), Risk.Normal, new Dictionary<string, WpValue>(), Noon);
        decision.Allowed.ShouldBeTrue();
        decision.Constraints.ApprovalRequired.ShouldBeTrue();
        decision.Constraints.ReasonRequired.ShouldBeTrue();
        node.Evaluator.Authorize(approver, PermissionCode.FromTrusted("commands.approve"), new AuthorizationTarget.Device(site.DoorA), Noon).Allowed.ShouldBeTrue();
        node.Evaluator.Authorize(approver, PermissionCode.FromTrusted("commands.approve"), new AuthorizationTarget.Device(site.DoorB), Noon).Allowed.ShouldBeFalse();
    }

    [Fact]
    public async Task RGT_I_008_Grants_and_groups_persist_across_restarts()
    {
        var name = nameof(RGT_I_008_Grants_and_groups_persist_across_restarts);
        var db = await postgres.CreateDatabaseAsync(nameof(RightsIntegrationTests) + "." + name, Ct);
        _owned.Add(db);
        var user = UserId.New();
        var other = UserId.New();
        var groupId = UserGroupId.New();
        var calendarGrant = new RightGrant(RightGrantId.New(), user, PermissionCode.FromTrusted("alarms.view"),
            new GrantScope(LocationsSubtree: [LocationId.New()], Categories: [Watchpoint.Model.Documents.Category.Video], Types: [TypeId.FromTrusted("video.camera")],
                TagsAny: [TagId.New()], TagsExclude: [TagId.New()], Devices: [DeviceId.New()]), "office",
            new GrantConstraints(Priorities: new PriorityRange(1, 4), ClientKinds: new HashSet<ClientKind> { ClientKind.Web }, MaxLookback: TimeSpan.FromMinutes(30)),
            new GrantSource.CopiedFrom(other, Guid.NewGuid(), Noon, true), Noon, other);
        var plain = Grant(user, "operate.devices.view");

        await using (var first = await StartAsync(name, db))
        {
            await first.Store.ReplaceAsync(user, [calendarGrant, plain], Ct);
            for (var version = 1; version <= 3; version++)
            {
                await first.Persistence.SaveGroupAsync(new UserGroup(groupId, new LocalizedName("Night", new Dictionary<string, string> { ["fr"] = "Nuit" }), "d", [user, other], [other], version), Ct);
            }

            await first.Store.ReplaceAsync(other, [Grant(other, "alarms.view")], Ct);
            await first.Store.ReplaceAsync(other, [], Ct);
        }

        await using var second = await StartAsync(name, db);
        var loaded = second.Store.GetGrants(user);
        loaded.Count.ShouldBe(2);
        var restored = loaded.Single(g => g.Permission.Value == "alarms.view");
        restored.Id.ShouldBe(calendarGrant.Id);
        restored.ScheduleCalendar.ShouldBe("office");
        restored.Scope.Categories.ShouldBe(calendarGrant.Scope.Categories);
        restored.Scope.Types.ShouldBe(calendarGrant.Scope.Types);
        restored.Scope.TagsExclude.ShouldBe(calendarGrant.Scope.TagsExclude);
        restored.Scope.Devices.ShouldBe(calendarGrant.Scope.Devices);
        restored.Constraints.Priorities.ShouldBe(new PriorityRange(1, 4));
        restored.Constraints.ClientKinds.ShouldBe([ClientKind.Web]);
        restored.Constraints.MaxLookback.ShouldBe(TimeSpan.FromMinutes(30));
        restored.Source.ShouldBeOfType<GrantSource.CopiedFrom>().SourceWasTemplate.ShouldBeTrue();
        second.Store.GetGrants(other).ShouldBeEmpty();

        var group = (await second.Persistence.LoadGroupsAsync(Ct)).Single();
        group.Name.Default.ShouldBe("Night");
        group.Name.Translations["fr"].ShouldBe("Nuit");
        group.Members.ShouldBe([user, other], ignoreOrder: true);
        group.Managers.ShouldBe([other]);
        group.Version.ShouldBe(3);

        // the unique (user, identity) index backs up the duplicate validation
        await using var connection = new NpgsqlConnection(db.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("SELECT COUNT(*) FROM pg_indexes WHERE schemaname = 'wp_rights' AND indexname = 'ix_grants_user_id_identity_hash'", connection);
        ((long)(await command.ExecuteScalarAsync(Ct))!).ShouldBe(1);
    }

    private static RightGrant Grant(UserId user, string permission, GrantScope? scope = null, string? schedule = null, GrantConstraints? constraints = null) =>
        new(RightGrantId.New(), user, PermissionCode.FromTrusted(permission), scope ?? GrantScope.All, schedule, constraints ?? GrantConstraints.None, new GrantSource.Manual(), Noon, user);

    private static CommandDefinition OpenCommand() => new(CommandPath.FromTrusted("openable.open"),
        new ParameterSchema(System.Text.Json.JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement.Clone()), Risk.Normal,
        new Dictionary<string, IReadOnlyDictionary<string, Risk>>(), TimeSpan.FromSeconds(5), false, false, null);

    [Fact]
    public async Task RGT_I_012_A_right_taken_away_on_one_node_no_longer_counts_on_the_other()
    {
        await using var a = await StartAsync(nameof(RGT_I_012_A_right_taken_away_on_one_node_no_longer_counts_on_the_other));
        var site = await SeedAsync(a);
        var op = a.AddUser();
        var open = PermissionCode.FromTrusted("commands.openable.open");
        await a.Store.ReplaceAsync(op, [Grant(op, "commands.openable.open")], Ct);
        await using var b = await StartAsync("b", a.Database, clustered: true);
        b.AddUser(existing: op);
        b.Evaluator.Authorize(op, open, new AuthorizationTarget.Device(site.DoorA), Noon).Allowed.ShouldBeTrue();

        await a.Store.ReplaceAsync(op, [], Ct);

        await Eventually.UntilAsync(() => !b.Evaluator.Authorize(op, open, new AuthorizationTarget.Device(site.DoorA), Noon).Allowed,
            TimeSpan.FromSeconds(10), "the other node learns that the right is gone", ct: Ct);
        // The right is gone first, and those who have something open are told right after.
        await Eventually.UntilAsync(() => b.Sink.Calls.Any(users => users.Contains(op)), TimeSpan.FromSeconds(10), "what is open on that node is closed or filtered again (API §8.6)", ct: Ct);
    }

    [Fact]
    public async Task RGT_I_018_A_right_on_alarms_covers_its_place_and_priorities_and_ends_on_every_node()
    {
        await using var a = await StartAsync(nameof(RGT_I_018_A_right_on_alarms_covers_its_place_and_priorities_and_ends_on_every_node));
        var site = await SeedAsync(a);
        var op = a.AddUser();
        await a.Store.ReplaceAsync(op,
        [
            Grant(op, "alarms.view"),
            Grant(op, "alarms.shelve", new GrantScope(LocationsSubtree: [site.BuildingA]), constraints: new GrantConstraints(MaxDuration: TimeSpan.FromHours(2), Priorities: new PriorityRange(100, 300))),
        ], Ct);
        await using var b = await StartAsync("b", a.Database, clustered: true);
        b.AddUser(existing: op);

        // What the host makes of the grants (ALM §7.3), on the node that has read them.
        var rights = new Watchpoint.Host.Modules.RightsAlarmAuthorizer(b.Evaluator, b.Groups, b.Commands, b.Time);
        rights.Unconfirmed.ShouldBeNull();
        rights.Decide(op, "alarms.shelve", AlarmOn(site.DoorA, 300)).ShouldBe(new AlarmRight(true, TimeSpan.FromHours(2)));
        rights.Decide(op, "alarms.shelve", AlarmOn(site.DoorA, 301)).Allowed.ShouldBeFalse("less urgent than the grant says");
        rights.Decide(op, "alarms.shelve", AlarmOn(site.DoorA, 99)).Allowed.ShouldBeFalse("more urgent than the grant says");
        rights.Decide(op, "alarms.shelve", AlarmOn(site.DoorB, 200)).Allowed.ShouldBeFalse("another building");
        rights.Decide(op, "alarms.shelve", AlarmOn(null, 200)).Allowed.ShouldBeFalse("an alarm without a device needs a grant for the whole site");
        rights.Decide(op, "alarms.view", AlarmOn(null, 200)).ShouldBe(new AlarmRight(true));
        rights.Decide(op, "alarms.close", AlarmOn(site.DoorA, 200)).Allowed.ShouldBeFalse();

        await a.Store.ReplaceAsync(op, [Grant(op, "alarms.view")], Ct);

        await Eventually.UntilAsync(() => !rights.Decide(op, "alarms.shelve", AlarmOn(site.DoorA, 300)).Allowed, TimeSpan.FromSeconds(10), "the other node learns that the right is gone", ct: Ct);
    }

    private static Alarm AlarmOn(DeviceId? device, int priority) => new()
    {
        Id = AlarmId.New(),
        RuleId = AlarmRuleId.New(),
        RuleVersion = 1,
        RuleKey = "forced",
        Source = new AlarmSource(device),
        Partition = 0,
        State = AlarmState.Active,
        Priority = priority,
        InitialPriority = priority,
        Title = Message.Of("alarms.title"),
        RaisedAt = Noon,
        LastOccurrenceAt = Noon,
    };

    [Fact]
    public async Task RGT_I_013_A_group_changed_on_one_node_is_changed_on_the_other()
    {
        await using var a = await StartAsync(nameof(RGT_I_013_A_group_changed_on_one_node_is_changed_on_the_other));
        var member = a.AddUser();
        var other = a.AddUser();
        var group = (await a.Groups.CreateAsync(LocalizedName.Of("Guards"), null, [member], [], a.AddUser(admin: true), Ct)).Value;
        await using var b = await StartAsync("b", a.Database, clustered: true);
        b.Groups.Get(group.Id).Value.Members.ShouldBe([member]);

        await a.Groups.SetDirectoryMembershipAsync(member, [], [group.Id], Ct);
        await a.Groups.SetDirectoryMembershipAsync(other, [group.Id], [], Ct);

        await Eventually.UntilAsync(() => b.Groups.Get(group.Id).Value.Members.SequenceEqual([other]), TimeSpan.FromSeconds(10), "the other node learns of the membership", ct: Ct);
        await Eventually.UntilAsync(() => new[] { member, other }.All(u => b.Sink.Calls.ToArray().Any(c => c.Contains(u))), TimeSpan.FromSeconds(10), "and tells who may see other alarms now (ALM §13)", ct: Ct);
    }

    [Fact]
    public async Task RGT_I_014_A_node_that_has_not_read_a_change_yet_does_not_undo_it()
    {
        await using var a = await StartAsync(nameof(RGT_I_014_A_node_that_has_not_read_a_change_yet_does_not_undo_it));
        var admin = a.AddUser(admin: true);
        var (member, late) = (a.AddUser(), a.AddUser());
        var group = (await a.Groups.CreateAsync(LocalizedName.Of("Guards"), null, [member], [], admin, Ct)).Value;
        await using var b = await StartAsync("b", a.Database, clustered: true, reads: false);
        b.AddUser(admin: true, existing: admin);

        // Taken out on A; B still has the member when it saves its own change on top of the old version.
        await a.Groups.SetDirectoryMembershipAsync(member, [], [group.Id], Ct);
        var stale = await b.Groups.UpdateAsync(group.Id, new UserGroupUpdate(Members: [member, late]), group.Version, admin, Ct);
        stale.Error.Code.ShouldBe(CommonErrorCodes.VersionConflict);
        b.Groups.Get(group.Id).Value.Members.ShouldBeEmpty();

        // At a sign-in nobody can be asked: the change is made on top of the other one.
        await a.Groups.SetDirectoryMembershipAsync(member, [group.Id], [], Ct);
        await b.Groups.SetDirectoryMembershipAsync(late, [group.Id], [], Ct);
        b.Groups.Get(group.Id).Value.Members.ShouldBe([member, late], ignoreOrder: true);
    }

    [Fact]
    public async Task RGT_I_015_A_publish_holds_the_rights_of_every_node_and_refuses_what_changed_meanwhile()
    {
        await using var a = await StartAsync(nameof(RGT_I_015_A_publish_holds_the_rights_of_every_node_and_refuses_what_changed_meanwhile));
        var (admin, op) = (a.AddUser(admin: true), a.AddUser());
        await a.Store.ReplaceAsync(op, [Grant(op, "operate.devices.view")], Ct);
        await using var b = await StartAsync("b", a.Database, clustered: true, reads: false);
        b.AddUser(admin: true, existing: admin);
        b.AddUser(existing: op);
        var entry = new DraftEntry(Guid.NewGuid(), new ConfigObjectRef(GrantsObjectType.TypeName, op.Value), EntryOperation.Update, GrantsObjectType.VersionOf(b.Store.GetGrants(op)),
            GrantsObjectType.ToContent([Grant(op, "alarms.view")]), Noon);
        await using var connection = new NpgsqlConnection(a.Database.ConnectionString);
        await connection.OpenAsync(Ct);

        await a.Store.ReplaceAsync(op, [], Ct);
        await using (var refused = await connection.BeginTransactionAsync(Ct))
        {
            var context = new ConfigApplyContext(admin, ChangeSetId.New(), 1, null);
            (await b.Applier.PrepareApplyAsync([entry], connection, refused, context, Ct)).Error.Code.Value.ShouldBe(ConfigurationErrors.PublishConflict);
        }

        b.Store.GetGrants(op).ShouldBeEmpty();
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        var publish = new ConfigApplyContext(admin, ChangeSetId.New(), 1, null);
        (await b.Applier.PrepareApplyAsync([entry], connection, transaction, publish, Ct)).Error.Code.Value
            .ShouldBe(ConfigurationErrors.PublishConflict, "it was made on top of grants that are gone, also when the node knows that by now");
        var applied = (await b.Applier.PrepareApplyAsync([entry with { Operation = EntryOperation.Create, BaseVersion = null }], connection, transaction, publish, Ct)).Value;
        var direct = a.Store.ReplaceAsync(op, [Grant(op, "alarms.view"), Grant(op, "alarms.mute")], Ct);
        await using var watch = new NpgsqlConnection(a.Database.ConnectionString);
        await watch.OpenAsync(Ct);
        await using var waiting = new NpgsqlCommand("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'", watch);
        await Eventually.UntilAsync(async () => (long)(await waiting.ExecuteScalarAsync(Ct))! == 1, TimeSpan.FromSeconds(10), "a write on another node waits for the publish", ct: Ct);
        direct.IsCompleted.ShouldBeFalse();

        await transaction.CommitAsync(Ct);
        await b.Applier.CompleteApplyAsync(applied, publish, Ct);
        await direct;
        (await b.Persistence.LoadGrantsAsync(Ct)).Count.ShouldBe(2);
    }

    [Fact]
    public async Task RGT_I_017_A_directory_mapping_does_not_bring_back_what_another_node_took_away()
    {
        await using var a = await StartAsync(nameof(RGT_I_017_A_directory_mapping_does_not_bring_back_what_another_node_took_away));
        await using var b = await StartAsync("b", a.Database, clustered: true, reads: false);
        var template = b.Directory.Add("guard", UserKind.Template);
        var user = b.Directory.Add("op");
        await a.Store.ReplaceAsync(template, [Grant(template, "operate.devices.view"), Grant(template, "alarms.mute")], Ct);
        await a.Store.ReplaceAsync(user, [Grant(user, "alarms.view")], Ct);
        await b.Sync.ReadAsync(Ct);

        // The user loses a right and the template another one; B has read neither when the user signs in there.
        await a.Store.ReplaceAsync(user, [], Ct);
        await a.Store.ReplaceAsync(template, [Grant(template, "operate.devices.view")], Ct);
        b.Store.GetGrants(user).Count.ShouldBe(1);
        (await b.Mapping.ApplyTemplateAsync(user, template, Guid.NewGuid(), "CN=Guards", true, Ct)).Value.ShouldBe(1);

        b.Store.GetGrants(user).Single().Permission.Value.ShouldBe("operate.devices.view");
        (await b.Persistence.LoadGrantsAsync(Ct)).Where(g => g.User == user).Single().Permission.Value.ShouldBe("operate.devices.view");
    }

    private async Task<Node> StartAsync(string name, PostgresDatabase? existing = null, bool clustered = false, bool reads = true)
    {
        var db = existing ?? await postgres.CreateDatabaseAsync(nameof(RightsIntegrationTests) + "." + name, Ct);
        if (existing is null)
        {
            _owned.Add(db);
        }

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
        var users = new TestUsers();
        var sink = new CollectingSink();
        var time = new FixedTime(Noon);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(time);
        services.AddWatchpointStorage(configuration, isDevelopment: true);
        services.AddPostgresStorage();
        services.AddWatchpointModel();
        services.AddWatchpointRegistry(SiteId.New());
        services.AddSingleton<IRightsUserLookup>(users);
        services.AddSingleton<IRightsChangedSink>(sink);
        services.AddSingleton<IRightsCalendars, OfficeHours>();
        services.AddSingleton<ICopyDirectory, RightsCopyIntegrationTests.TestDirectory>();
        services.AddSingleton<IUserBulkActions, RightsCopyIntegrationTests.NoBulkActions>();
        if (clustered)
        {
            services.AddSingleton<IWorkOwnership, Clustered>();
        }

        services.AddWatchpointRights();
        var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IStorageStartup>().MigrateAsync(Ct);
        await RegistryModule.LoadAsync(provider, Ct);
        await provider.GetRequiredService<RightsSync>().ReadAsync(Ct);
        var refresher = provider.GetServices<IHostedService>().OfType<RightsRefresher>().Single();
        if (reads)
        {
            await refresher.StartAsync(Ct);
        }

        return new Node(provider, users, sink, time, db, refresher);
    }

    private static async Task<Site3> SeedAsync(Node node)
    {
        var siteId = SiteId.New();
        var root = LocationId.New();
        var a = LocationId.New();
        var b = LocationId.New();
        var server = ServerId.New();
        var doorA = DeviceId.New();
        var doorB = DeviceId.New();
        static LocalizedName N(string s) => new(s, new Dictionary<string, string>());
        TypeRef door = new(TypeId.FromTrusted("ac.door"), SemVersion.Parse("1.0.0").Value);
        Device Door(DeviceId id, LocationId at, string native) => new(id, door, server, null, native, null, "v", at, [], new Dictionary<string, WpValue>(),
            new Dictionary<CustomFieldId, WpValue>(), new HashSet<CapabilityId>(), null, true, false, false, default, 0);
        var batch = new RegistryChangeBatch([
            new RegistryChange.UpdateSite(new Site(siteId, N("Site"), "UTC", 0)),
            new RegistryChange.UpsertLocation(new Location(root, null, N("Root"), LocationKind.Site, "", 0, null, null, null, 0, 0)),
            new RegistryChange.UpsertLocation(new Location(a, root, N("A"), LocationKind.Building, "", 0, null, null, null, 0, 0)),
            new RegistryChange.UpsertLocation(new Location(b, root, N("B"), LocationKind.Building, "", 0, null, null, null, 1, 0)),
            new RegistryChange.UpsertServer(new Server(server, new TypeRef(TypeId.FromTrusted("generic.server"), SemVersion.Parse("1.0.0").Value), ConnectionId.New(), null, "srv", null, "v", a, [],
                new Dictionary<string, WpValue>(), true, false, 0)),
            new RegistryChange.UpsertDevice(Door(doorA, a, "door-a")),
            new RegistryChange.UpsertDevice(Door(doorB, b, "door-b")),
        ]);
        (await node.Writer.ApplyAsync(batch, new RegistryChangeContext(UserId.New(), "test", null, "seed"), Ct)).IsSuccess.ShouldBeTrue();
        return new Site3(a, b, doorA, doorB);
    }

    private sealed record Site3(LocationId BuildingA, LocationId BuildingB, DeviceId DoorA, DeviceId DoorB);

    private sealed class Node(ServiceProvider provider, TestUsers users, CollectingSink sink, FixedTime time, PostgresDatabase database, RightsRefresher refresher) : IAsyncDisposable
    {
        public CollectingSink Sink => sink;

        public PostgresDatabase Database => database;

        public RightsConfigApplier Applier => provider.GetServices<IConfigApplier>().OfType<RightsConfigApplier>().Single();

        public FixedTime Time => time;

        public IRegistryWriter Writer => provider.GetRequiredService<IRegistryWriter>();

        public IRegistryReader Reader => provider.GetRequiredService<IRegistryReader>();

        public IRightsEvaluator Evaluator => provider.GetRequiredService<IRightsEvaluator>();

        public IGrantStore Store => provider.GetRequiredService<IGrantStore>();

        internal RightsSync Sync => provider.GetRequiredService<RightsSync>();

        internal IDirectoryRightsMapping Mapping => provider.GetRequiredService<IDirectoryRightsMapping>();

        internal RightsCopyIntegrationTests.TestDirectory Directory => (RightsCopyIntegrationTests.TestDirectory)provider.GetRequiredService<ICopyDirectory>();

        internal IRightsPersistence Persistence => provider.GetRequiredService<IRightsPersistence>();

        public ICommandAuthorizer Commands => provider.GetRequiredService<ICommandAuthorizer>();

        public IPermissionEvaluator PermissionAdapter => provider.GetRequiredService<IPermissionEvaluator>();

        public UserGroupService Groups => provider.GetRequiredService<UserGroupService>();

        public UserId AddUser(bool admin = false, UserId? existing = null)
        {
            var id = existing ?? UserId.New();
            users.Users[id] = new RightsUser(UserKind.Person, true, admin, null, null);
            return id;
        }

        public async ValueTask DisposeAsync()
        {
            await refresher.StopAsync(CancellationToken.None);
            await provider.DisposeAsync();
        }
    }

    private sealed class TestUsers : IRightsUserLookup
    {
        public Dictionary<UserId, RightsUser> Users { get; } = [];

        public event EventHandler<UserId>? UserChanged
        {
            add { }
            remove { }
        }

        public RightsUser? Find(UserId id) => Users.GetValueOrDefault(id);
    }

    private sealed class CollectingSink : IRightsChangedSink
    {
        public System.Collections.Concurrent.ConcurrentQueue<IReadOnlyCollection<UserId>> Calls { get; } = [];

        public void RightsChanged(IReadOnlyCollection<UserId> users) => Calls.Enqueue(users);
    }

    internal sealed class Clustered : IWorkOwnership
    {
        public event Action<WorkOwnershipChange>? Changed
        {
            add { }
            remove { }
        }

        public bool IsClustered => true;

        public bool OwnsPartition(int partition) => true;

        public ulong? PartitionFence(int partition) => null;

        public bool OwnsConnection(ConnectionId connection) => true;

        public ulong? ConnectionFence(ConnectionId connection) => null;

        public void DeclareConnections(IReadOnlyCollection<ConnectionId> connections)
        {
        }

        public void ReportFencedOut(int partition)
        {
        }
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class OfficeHours : IRightsCalendars
    {
        public event EventHandler? Changed
        {
            add { }
            remove { }
        }

        public bool Exists(string calendarKey) => true;

        public bool IsActive(string calendarKey, DateTimeOffset instant) => instant.Hour is >= 8 and < 18;

        public DateTimeOffset? NextTransition(string calendarKey, DateTimeOffset after) =>
            after.Hour < 8 ? after.Date.AddHours(8) : after.Hour < 18 ? after.Date.AddHours(18) : after.Date.AddDays(1).AddHours(8);
    }

    private sealed class Principal(UserId id, bool admin) : ICurrentUser
    {
        public bool IsAuthenticated => true;

        public UserId UserId => id;

        public SessionId SessionId => default;

        public ClientKind ClientKind => ClientKind.Desktop;

        public bool IsAdministrator => admin;

        public string Language => "en";

        public ValueTask<bool> HasPermissionAsync(PermissionCode permission, CancellationToken ct) => throw new NotSupportedException();

        public ValueTask<Watchpoint.Api.Contracts.IVisibleScope> GetVisibleScopeAsync(PermissionCode permission, CancellationToken ct) => throw new NotSupportedException();
    }
}
