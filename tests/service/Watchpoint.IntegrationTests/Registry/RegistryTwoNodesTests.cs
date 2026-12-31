using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Shouldly;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Model;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Registry;
using Watchpoint.Registry.Contracts;
using Watchpoint.Registry.Internal;
using Watchpoint.Storage.Contracts;
using Watchpoint.Storage.Postgres;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Watchpoint.Testing.Logging;
using Watchpoint.Testing.Time;
using Xunit;

namespace Watchpoint.IntegrationTests.Registry;

/// <summary>Two nodes on one database (spec REG §6 step 0, §7.1; T9.02n): what one writes the other knows, and never overwrites.</summary>
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
[Trait("layer", "I")]
public sealed class RegistryTwoNodesTests(PostgresContainerFixture postgres) : IAsyncDisposable
{
    private static readonly ChangeContext _context = new(UserId.New(), "api");
    private readonly List<IAsyncDisposable> _owned = [];
    private readonly LocationId _root = LocationId.New();
    private readonly LocationId _hall = LocationId.New();
    private readonly LocationId _store = LocationId.New();
    private readonly ServerId _server = ServerId.New();
    private readonly DeviceId _door = DeviceId.New();
    private readonly DeviceId _reader = DeviceId.New();
    private readonly CustomFieldId _owner = CustomFieldId.New();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        foreach (var owned in Enumerable.Reverse(_owned))
        {
            await owned.DisposeAsync();
        }
    }

    [Fact]
    public async Task REG_I_022_A_write_of_a_node_that_is_behind_undoes_nothing()
    {
        var (first, second) = await TwoNodesAsync(nameof(REG_I_022_A_write_of_a_node_that_is_behind_undoes_nothing));
        var told = second.Listen();

        // The first node renames the hall and the door; the second, which was not told, moves the hall's neighbour and the reader.
        await first.WriteAsync(
            new RegistryChange.UpsertLocation(first.Reader.GetLocation(_hall).Value with { Name = Text("Entrance") }),
            new RegistryChange.PatchDevice(_door, new DevicePatch { Name = new Optional<LocalizedName?>(Text("Front door")) }));
        second.Reader.GetLocation(_hall).Value.Name.Default.ShouldBe("Hall");
        await second.WriteAsync(
            new RegistryChange.UpsertLocation(Place(LocationId.New(), _hall, "Desk")),
            new RegistryChange.PatchDevice(_door, new DevicePatch { Maintenance = new Optional<bool>(true) }));

        // Both changes count, in memory and in the database.
        var door = second.Reader.GetDevice(_door).Value;
        door.DisplayName!.Default.ShouldBe("Front door");
        door.Maintenance.ShouldBeTrue();
        second.Reader.GetLocationTree().Single(l => l.Name.Default == "Desk").Path.ShouldBe("/Site/Entrance/Desk");
        second.Reader.Revision.ShouldBe(3);
        told.ShouldContain(c => c is RegistryChange.UpsertDevice && ((RegistryChange.UpsertDevice)c).Device.Id == _door);
        await first.CatchUpAsync();
        await SameAsync(first, second);

        // A change on top of a version that is no longer the newest is a conflict, not a success.
        var stale = first.Reader.GetDevice(_reader).Value;
        await second.WriteAsync(new RegistryChange.PatchDevice(_reader, new DevicePatch { Enabled = new Optional<bool>(false) }));
        var refused = await first.Writer.ApplyAsync(new RegistryChangeBatch([new RegistryChange.UpsertDevice(stale with { VendorName = "x" }, stale.Version)]), _context, Ct);
        refused.Error.Code.Value.ShouldBe("common.version.conflict");
        first.Reader.GetDevice(_reader).Value.Enabled.ShouldBeFalse();
        await SameAsync(first, second);
    }

    [Fact]
    public async Task REG_I_023_Every_kind_of_change_and_what_follows_from_it_reaches_the_other_node()
    {
        var (first, second) = await TwoNodesAsync(nameof(REG_I_023_Every_kind_of_change_and_what_follows_from_it_reaches_the_other_node));
        var told = second.Listen();
        var (family, tag, link) = (TagFamilyId.New(), TagId.New(), LinkId.New());

        async Task FollowsAsync(params RegistryChange[] changes)
        {
            told.Clear();
            await first.WriteAsync(changes);
            await second.CatchUpAsync();
            await SameAsync(first, second);
            second.LastCatchUp().ShouldContain("everything read: False");
        }

        second.Reader.GetEnrichment(_door).LocationPath.ShouldBe("/Site/Hall");
        await FollowsAsync(new RegistryChange.UpdateSite(first.Reader.Site with { DefaultTimezone = "Europe/Paris" }));
        await FollowsAsync(
            new RegistryChange.UpsertTagFamily(new TagFamily(family, "area", Text("Area"), null, TagCardinality.ZeroOrMore, 0)),
            new RegistryChange.UpsertTag(new Tag(tag, family, "public", Text("Public"), null, 0)),
            new RegistryChange.UpsertLink(new DeviceLink(link, LinkKind.Controls, _reader, _door, 0)));
        await FollowsAsync(new RegistryChange.UpsertCustomField(new CustomFieldDefinition(_owner, CustomFieldTarget.Device, "owner", Text("Owner"), CustomFieldKind.String, false, [], 0)));
        await FollowsAsync(new RegistryChange.PatchDevice(_door, new DevicePatch
        {
            CustomFieldsMerge = new Optional<IReadOnlyDictionary<string, WpValue>>(new Dictionary<string, WpValue> { ["owner"] = WpValue.String("Facility") }),
        }));
        second.Reader.GetDevice(_door).Value.CustomFields.ShouldHaveSingleItem();

        // Named: the hall alone. What follows: the path of the desk below it, and the enrichment of the door in it.
        await FollowsAsync(new RegistryChange.UpsertLocation(Place(LocationId.New(), _hall, "Desk")));
        await FollowsAsync(new RegistryChange.UpsertLocation(first.Reader.GetLocation(_hall).Value with { Name = Text("Entrance") }));
        second.Reader.GetLocationTree().ShouldContain(l => l.Path == "/Site/Entrance/Desk");
        second.Reader.GetEnrichment(_door).LocationPath.ShouldBe("/Site/Entrance");

        // The definition goes, and with it the value of the door.
        await FollowsAsync(new RegistryChange.DeleteCustomField(_owner));
        second.Reader.GetDevice(_door).Value.CustomFields.ShouldBeEmpty();

        // The hall goes: the desk, the server and the devices move to the store.
        await FollowsAsync(new RegistryChange.DeleteLocation(_hall, ReassignTo: _store));
        second.Reader.GetDevice(_door).Value.LocationId.ShouldBe(_store);
        told.OfType<RegistryChange.UpsertDevice>().Select(c => c.Device.Id).ShouldBe([_door, _reader], ignoreOrder: true);

        // The server goes with its devices, and they with their link: each one is named to the listeners.
        await FollowsAsync(new RegistryChange.DeleteServer(_server, DeleteDevices: true));
        second.Reader.GetDevice(_door).IsSuccess.ShouldBeFalse();
        told.OfType<RegistryChange.DeleteDevice>().Select(c => c.Id).ShouldBe([_door, _reader], ignoreOrder: true);
        told.OfType<RegistryChange.DeleteLink>().Select(c => c.Id).ShouldBe([link]);
        await FollowsAsync(new RegistryChange.DeleteTag(tag), new RegistryChange.DeleteTagFamily(family));
    }

    [Theory]
    [InlineData("DELETE FROM wp_registry.outbox WHERE revision = 2")]
    [InlineData("UPDATE wp_registry.outbox SET touched = NULL WHERE revision = 2")]
    public async Task REG_I_024_A_journal_that_does_not_reach_back_or_comes_from_an_older_version_makes_the_node_read_everything(string gap)
    {
        var (first, second) = await TwoNodesAsync("REG_I_024_" + gap[..6]);
        var told = second.Listen();
        await first.WriteAsync(new RegistryChange.PatchDevice(_door, new DevicePatch { Enabled = new Optional<bool>(false) }));
        await first.WriteAsync(new RegistryChange.DeleteDevice(_reader, DeleteChildren: true));
        await ExecuteAsync(first.ConnectionString, gap);

        await second.CatchUpAsync();
        second.LastCatchUp().ShouldContain("everything read: True");
        await SameAsync(first, second);

        // Only what is different is told.
        told.Count.ShouldBe(2);
        told[0].ShouldBeOfType<RegistryChange.UpsertDevice>().Device.Id.ShouldBe(_door);
        told[1].ShouldBeOfType<RegistryChange.DeleteDevice>().Id.ShouldBe(_reader);
    }

    [Fact]
    public async Task REG_I_025_The_follower_of_a_cluster_reads_the_changes_every_2_s_and_goes_on_after_an_outage()
    {
        var (first, second) = await TwoNodesAsync(nameof(REG_I_025_The_follower_of_a_cluster_reads_the_changes_every_2_s_and_goes_on_after_an_outage));
        var follower = second.Services.GetServices<IHostedService>().OfType<RegistryFollower>().Single();
        await follower.StartAsync(Ct);
        try
        {
            await first.WriteAsync(new RegistryChange.PatchDevice(_door, new DevicePatch { Enabled = new Optional<bool>(false) }));
            await FollowAsync(second, () => !second.Reader.GetDevice(_door).Value.Enabled);

            // Unreadable: what was in force stays, and it is said once.
            await ExecuteAsync(first.ConnectionString, "ALTER TABLE wp_registry.revision RENAME TO revision_away");
            await FollowAsync(second, () => second.Logs.WithEventId(1507).Any());
            second.Reader.GetDevice(_door).IsSuccess.ShouldBeTrue();

            await ExecuteAsync(first.ConnectionString, "ALTER TABLE wp_registry.revision_away RENAME TO revision");
            await first.WriteAsync(new RegistryChange.PatchDevice(_door, new DevicePatch { Enabled = new Optional<bool>(true) }));
            await FollowAsync(second, () => second.Reader.GetDevice(_door).Value.Enabled && second.Logs.WithEventId(1508).Any());
            second.Logs.WithEventId(1507).Count().ShouldBe(1);
            second.Logs.WithEventId(1508).Count().ShouldBe(1);
        }
        finally
        {
            await follower.StopAsync(Ct);
        }
    }

    [Fact]
    public async Task REG_I_028_Whoever_meets_an_unknown_device_gets_it_without_waiting_for_the_next_comparison()
    {
        var (first, second) = await TwoNodesAsync(nameof(REG_I_028_Whoever_meets_an_unknown_device_gets_it_without_waiting_for_the_next_comparison));
        var window = DeviceId.New();
        await first.WriteAsync(new RegistryChange.UpsertDevice(Device(window, "window")));
        second.Reader.GetDevice(window).IsSuccess.ShouldBeFalse();

        var catchUp = second.Services.GetRequiredService<IRegistryCatchUp>();
        catchUp.HasOtherNodes.ShouldBeTrue();
        await catchUp.CatchUpAsync(Ct);
        second.Reader.GetDevice(window).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task REG_I_026_A_write_waits_for_the_write_of_another_node_and_is_a_conflict_when_that_takes_too_long()
    {
        var (first, second) = await TwoNodesAsync(nameof(REG_I_026_A_write_waits_for_the_write_of_another_node_and_is_a_conflict_when_that_takes_too_long));
        await using var connection = new NpgsqlConnection(first.ConnectionString);
        await connection.OpenAsync(Ct);
        await using (var transaction = await connection.BeginTransactionAsync(Ct))
        {
            await using var hold = new NpgsqlCommand("SELECT value FROM wp_registry.revision FOR UPDATE", connection, transaction);
            await hold.ExecuteScalarAsync(Ct);

            var refused = await second.Writer.ApplyAsync(
                new RegistryChangeBatch([new RegistryChange.PatchDevice(_door, new DevicePatch { Enabled = new Optional<bool>(false) })]), _context, Ct);
            refused.Error.Code.Value.ShouldBe("registry.write.busy");
            refused.Error.Kind.ShouldBe(ErrorKind.Conflict);
        }

        await second.WriteAsync(new RegistryChange.PatchDevice(_door, new DevicePatch { Enabled = new Optional<bool>(false) }));
        second.Reader.GetDevice(_door).Value.Enabled.ShouldBeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task REG_I_032_A_write_that_the_database_ended_in_the_middle_is_a_conflict_with_nothing_written(bool publish)
    {
        var (first, second) = await TwoNodesAsync($"REG_I_032_{publish}");
        var told = second.Listen();
        var change = new RegistryChangeBatch([new RegistryChange.PatchDevice(_door, new DevicePatch { Enabled = new Optional<bool>(false) })]);
        await using var connection = new NpgsqlConnection(first.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var other = await connection.BeginTransactionAsync(Ct);

        // This one survives: the write is the one that finds out that both wait.
        await using (var hold = new NpgsqlCommand($"SET LOCAL deadlock_timeout = '1min'; SELECT id FROM wp_registry.devices WHERE id = '{_door.Value}' FOR UPDATE", connection, other))
        {
            await hold.ExecuteNonQueryAsync(Ct);
        }

        // It has the revision and waits for the device; the other has the device and waits for the revision.
        var writing = publish ? PrepareAsync(second, change) : second.Writer.ApplyAsync(change, _context, Ct);
        await using (var waits = new NpgsqlConnection(first.ConnectionString))
        {
            await waits.OpenAsync(Ct);
            await using var question = new NpgsqlCommand("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'", waits);
            await Eventually.UntilAsync(async () => (long)(await question.ExecuteScalarAsync(Ct))! == 1, TimeSpan.FromSeconds(20), "the write waits for the device", ct: Ct);
        }

        await using (var revision = new NpgsqlCommand("SELECT value FROM wp_registry.revision FOR UPDATE", connection, other))
        {
            (await revision.ExecuteScalarAsync(Ct)).ShouldBe(1L, "nothing of the write is there");
        }

        var refused = await writing;
        (refused.Error.Code.Value, refused.Error.Kind).ShouldBe(("registry.write.busy", ErrorKind.Conflict));
        second.Reader.GetDevice(_door).Value.Enabled.ShouldBeTrue();
        told.ShouldBeEmpty();
        await other.RollbackAsync(Ct);

        // The same again goes through, once.
        (await second.Writer.ApplyAsync(change, _context, Ct)).IsSuccess.ShouldBeTrue();
        told.Count.ShouldBe(1);
        await using var records = new NpgsqlCommand("SELECT count(*) FROM wp_registry.outbox", connection);
        (await records.ExecuteScalarAsync(Ct)).ShouldBe(2L, "the first write of the site and this one");
        await first.CatchUpAsync();
        await SameAsync(first, second);
    }

    /// <summary>The write as a part of a publish, in the transaction of that.</summary>
    private static async Task<Result> PrepareAsync(Node node, RegistryChangeBatch change)
    {
        await using var connection = new NpgsqlConnection(node.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        var prepared = await node.Services.GetRequiredService<RegistryWriter>().PrepareAsync(change, _context, connection, transaction, Ct);
        return prepared.IsSuccess ? Result.Success() : prepared.Error;
    }

    [Fact]
    public async Task REG_I_027_Two_nodes_that_write_at_the_same_time_lose_nothing()
    {
        var (first, second) = await TwoNodesAsync(nameof(REG_I_027_Two_nodes_that_write_at_the_same_time_lose_nothing));

        async Task PlacesAsync(Node node, string name)
        {
            for (var i = 0; i < 25; i++)
            {
                await node.WriteAsync(new RegistryChange.UpsertLocation(Place(LocationId.New(), _hall, $"{name} {i}")));
            }
        }

        await Task.WhenAll(PlacesAsync(first, "A"), PlacesAsync(second, "B"));
        await first.CatchUpAsync();
        await second.CatchUpAsync();
        first.Reader.Revision.ShouldBe(51);
        first.Reader.GetLocationTree().Count.ShouldBe(53);
        await SameAsync(first, second);
    }

    /// <summary>Lets the clock of the node run until the condition holds.</summary>
    private static Task FollowAsync(Node node, Func<bool> condition) => Eventually.UntilAsync(
        () =>
        {
            node.Clock.Advance(RegistryFollower.Interval);
            return condition();
        },
        TimeSpan.FromSeconds(20));

    private static LocalizedName Text(string text) => new(text, new Dictionary<string, string>());

    private static Location Place(LocationId id, LocationId? parent, string name) =>
        new(id, parent, Text(name), parent is null ? LocationKind.Site : LocationKind.Room, "", 0, null, null, null, 0, 0);

    /// <summary>Both nodes have in memory what a node that starts now reads from the database.</summary>
    private static async Task SameAsync(Node first, Node second)
    {
        await using var fresh = await NodeAsync(first.ConnectionString);
        var expected = Shown(fresh);
        Shown(first).ShouldBe(expected);
        Shown(second).ShouldBe(expected);
    }

    private static string Shown(Node node)
    {
        var s = node.Services.GetRequiredService<RegistrySnapshotStore>().Current;
        return System.Text.Json.JsonSerializer.Serialize(new
        {
            s.Revision,
            Site = s.Site.Version == 0 ? null : s.Site,
            Locations = s.Locations.Values.OrderBy(l => l.Id.Value).Select(l => new { Location = l, Fields = l.CustomFields!.Select(f => $"{f.Key.Value}={f.Value}") }),
            Families = s.TagFamilies.Values.OrderBy(l => l.Id.Value),
            Tags = s.Tags.Values.OrderBy(l => l.Id.Value),
            Servers = s.Servers.Values.OrderBy(l => l.Id.Value),
            Devices = s.Devices.Values.OrderBy(l => l.Id.Value).Select(d => new
            {
                d.Id, d.DisplayName, d.VendorName, d.LocationId, d.Enabled, d.Maintenance, d.Orphaned, d.Version, d.ParentId, d.ServerId, d.NativeId,
                Fields = d.CustomFields.Select(f => $"{f.Key.Value}={f.Value}"),
            }),
            Links = s.Links.OrderBy(l => l.Id.Value),
            Fields = s.CustomFields.Values.OrderBy(l => l.Id.Value),
        });
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    /// <summary>A site with a hall and a store; a server with a door and a reader in the hall. Both nodes know it, revision 1.</summary>
    [Fact]
    public async Task REG_I_029_A_type_another_node_installed_is_known_when_its_devices_are()
    {
        var (first, second) = await TwoNodesAsync(nameof(REG_I_029_A_type_another_node_installed_is_known_when_its_devices_are));
        var type = TypeOf("vendor.test.door");
        var later = TypeOf("vendor.test.lock");
        await first.RegisterAsync("vendor.test", type, later);
        var door = DeviceId.New();
        await first.WriteAsync(new RegistryChange.UpsertDevice(Device(door, "new") with { Type = type }));
        var types = second.Services.GetRequiredService<ITypeCatalog>();
        var known = new List<bool>();
        second.Reader.Changed += (_, _) => known.Add(types.Get(type).IsSuccess);

        await second.CatchUpAsync();

        known.ShouldBe([true], "the type was there before anything was told of the device");

        // A write of this node that names a type it has not seen is not refused.
        await second.WriteAsync(new RegistryChange.UpsertDevice(Device(DeviceId.New(), "second") with { Type = later }));
    }

    private async Task<(Node First, Node Second)> TwoNodesAsync(string name)
    {
        var database = await postgres.CreateDatabaseAsync(name, Ct);
        _owned.Add(database);
        var first = await NodeAsync(database.ConnectionString);
        _owned.Add(first);
        await first.WriteAsync(
            new RegistryChange.UpdateSite(new Site(SiteId.New(), Text("Site"), "UTC", 0)),
            new RegistryChange.UpsertLocation(Place(_root, null, "Site")),
            new RegistryChange.UpsertLocation(Place(_hall, _root, "Hall")),
            new RegistryChange.UpsertLocation(Place(_store, _root, "Store")),
            new RegistryChange.UpsertServer(new Server(_server, TypeOf("generic.server"), ConnectionId.New(), null, "srv", null, "Server", _hall, [], new Dictionary<string, WpValue>(), true, false, 0)),
            new RegistryChange.UpsertDevice(Device(_door, "door")),
            new RegistryChange.UpsertDevice(Device(_reader, "reader")));
        var second = await NodeAsync(database.ConnectionString);
        _owned.Add(second);
        return (first, second);
    }

    private Device Device(DeviceId id, string native) => new(id, TypeOf("ac.door"), _server, null, native, null, native, _hall, [], new Dictionary<string, WpValue>(),
        new Dictionary<CustomFieldId, WpValue>(), new HashSet<CapabilityId>(), null, true, false, false, DateTimeOffset.UnixEpoch, 0);

    private static TypeRef TypeOf(string id) => new(TypeId.FromTrusted(id), SemVersion.Parse("1.0.0").Value);

    private static async Task<Node> NodeAsync(string connectionString)
    {
        var cs = new NpgsqlConnectionStringBuilder(connectionString);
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
        var logs = new LogCollector();
        var clock = new TestClock();
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Debug));
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<IWorkOwnership>(new TestWorkOwnership());
        services.AddWatchpointStorage(configuration, isDevelopment: true);
        services.AddPostgresStorage();
        services.AddWatchpointModel();
        services.AddWatchpointRegistry(SiteId.New());
        var node = new Node(services.BuildServiceProvider(), logs, clock, connectionString);
        await node.Services.GetRequiredService<IStorageStartup>().MigrateAsync(Ct);
        await RegistryModule.LoadAsync(node.Services, Ct);
        return node;
    }

    private sealed record Node(ServiceProvider Services, LogCollector Logs, TestClock Clock, string ConnectionString) : IAsyncDisposable
    {
        public IRegistryReader Reader => Services.GetRequiredService<IRegistryReader>();

        public IRegistryWriter Writer => Services.GetRequiredService<IRegistryWriter>();

        public Task CatchUpAsync() => Services.GetRequiredService<RegistryWriter>().CatchUpAsync(Ct);

        public async Task WriteAsync(params RegistryChange[] changes)
        {
            var result = await Writer.ApplyAsync(new RegistryChangeBatch(changes), _context, Ct);
            result.IsSuccess.ShouldBeTrue(result.IsSuccess ? null : $"{result.Error.Code.Value} {result.Error.DeveloperDetail}");
        }

        /// <summary>The changes told to the listeners of this node from now on.</summary>
        public List<RegistryChange> Listen()
        {
            var told = new List<RegistryChange>();
            Reader.Changed += (_, e) => told.AddRange(e.Batch.Changes);
            return told;
        }

        public async Task RegisterAsync(string package, params TypeRef[] types)
        {
            var documents = types.Select(t => new DeviceTypeDocument(t.Id, t.Version, TypeRole.Device, Category.AccessControl, null,
                [new CapabilityUse(CapabilityId.FromTrusted("health"), SemVersionRange.Parse("^1.0").Value)], null, [], LicenceClass.Free,
                new TypeDisplay("icon", "symbol", "health.connectivity"), null, null, null)).ToList();
            var registered = await Services.GetRequiredService<ITypeCatalog>().RegisterPackageAsync(PackageId.FromTrusted(package), types[0].Version,
                new PackageTypeDocuments([], documents, new Dictionary<string, System.Text.Json.JsonDocument>(), new Dictionary<string, ReadOnlyMemory<byte>>()), Ct);
            registered.IsSuccess.ShouldBeTrue(registered.IsSuccess ? null : registered.Error.Code.Value);
        }

        public string LastCatchUp() => Logs.WithEventId(1506).Last().RenderedMessage;

        public async ValueTask DisposeAsync()
        {
            await Services.DisposeAsync();
            Logs.Dispose();
        }
    }
}
