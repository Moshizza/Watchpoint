using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Registry.Contracts;
using Watchpoint.Registry.Internal;
using Watchpoint.Testing.Logging;
using Xunit;

namespace Watchpoint.Registry.Tests;

/// <summary>An import of discovered devices by hand goes the way of a reconciliation: in parts, with what is refused left out (spec REG §8, #885).</summary>
public sealed partial class RegistryUnitTests
{
    [Fact]
    public async Task REG_U_110_An_import_by_hand_above_the_batch_limit_is_written_in_parts()
    {
        var connection = ConnectionId.New();
        var room = await RoomAsync();
        var writer = new WatchedWriter(_writer);
        var reconciler = PartsReconciler(writer);

        // Children before their parents, far more than one batch takes.
        const int pairs = 5_100;
        List<InventoryDevice> devices = [.. Enumerable.Range(0, pairs).Select(i => PartDevice($"child-{i}", $"parent-{i}")), .. Enumerable.Range(0, pairs).Select(i => PartDevice($"parent-{i}"))];
        await DiscoverAsync(reconciler, connection, devices);
        writer.Batches.Clear();
        List<int> counted = [];
        writer.BeforeAsync = async _ => counted.Add((await reconciler.CountDiscoveredAsync(connection, Ct)).GetValueOrDefault(DiscoveredStatus.Imported));
        var publish = new Publish();
        var user = _context with { Actor = UserId.New() };
        var name = new LocalizedName("Main door", new Dictionary<string, string>());

        var result = await reconciler.ImportAsync(connection, new ImportRequest([.. devices.Select(d => d.NativeId)],
            new Dictionary<string, ImportOverrides> { ["parent-7"] = new(name, room) }), user, publish, Ct);

        result.IsSuccess.ShouldBeTrue(result.IsSuccess ? null : result.Error.Code.Value);
        result.Value.ShouldBe(new ImportOutcome(2 * pairs, null));
        writer.Batches.Count.ShouldBe(6);
        writer.Batches.ShouldAllBe(b => b.Changes.Count <= InventoryReconciler.DefaultPartSize);
        publish.Batches.SelectMany(b => b.Changes).Count().ShouldBe(2 * pairs, "each part is recorded as a change of the person who asked");
        publish.Recorded.ShouldAllBe(u => u == user.Actor!.Value);
        counted.ShouldBe([0, 2_000, 4_000, 6_000, 8_000, 10_000], "how far it is can be read by anybody at any time");
        var all = DevicesByNativeId();
        all.Count.ShouldBe(2 * pairs);
        all["child-3"].ParentId.ShouldBe(all["parent-3"].Id);
        (all["parent-7"].DisplayName, all["parent-7"].LocationId, all["child-7"].LocationId).ShouldBe((name, room, room));
    }

    [Fact]
    public async Task REG_U_111_An_import_by_hand_leaves_out_what_is_refused_and_says_why()
    {
        var connection = ConnectionId.New();
        using var logs = new LogCollector();
        using var loggers = LoggerFactory.Create(b => b.AddProvider(logs));
        var writer = new WatchedWriter(_writer);
        var reconciler = new InventoryReconciler(_reader, writer, _types, _factory, _clock, loggers.CreateLogger<InventoryReconciler>());
        InventoryDevice[] devices = [.. Enumerable.Range(0, 300).Select(i => PartDevice($"d-{i}")), PartDevice("child", "d-123")];
        devices[123] = devices[123] with { Type = _partServer, VendorName = "Odd one" };
        await DiscoverAsync(reconciler, connection, devices);

        var result = await reconciler.ImportAsync(connection, new ImportRequest([.. devices.Select(d => d.NativeId)]), _context, null, Ct);

        result.IsSuccess.ShouldBeTrue(result.IsSuccess ? null : result.Error.Code.Value);
        result.Value.Imported.ShouldBe(299);
        var left = result.Value.LeftOut.ShouldNotBeNull();
        (left.Refused, left.Dependent).ShouldBe((1, 1));
        left.First.Select(r => (r.NativeId, r.Name, r.Reason.Code.Value)).ShouldBe([("d-123", "Odd one", "registry.type.invalid_role")]);
        logs.WithEventId(1512).Count().ShouldBe(1);
        (await reconciler.GetDiscoveredAsync(connection, DiscoveredStatus.New, Ct)).Select(d => d.NativeId).ShouldBe(["d-123", "child"], ignoreOrder: true);
    }

    [Fact]
    public async Task REG_U_116_An_import_of_a_connection_that_is_gone_ends_with_one_line_and_leaves_nothing()
    {
        var connection = ConnectionId.New();
        using var logs = new LogCollector();
        using var loggers = LoggerFactory.Create(b => b.AddProvider(logs));
        var check = new ConnectionCheck();
        using var checking = new RegistryWriter(_factory, _types, _values, _outbox, _clock, loggers.CreateLogger<RegistryWriter>(), s => _snapshot = s, () => _snapshot, _enrichmentCache, _feed, connections: check);
        var reconciler = new InventoryReconciler(_reader, checking, _types, _factory, _clock, loggers.CreateLogger<InventoryReconciler>());
        InventoryDevice[] devices = [.. Enumerable.Range(0, 10).Select(i => PartDevice($"d-{i}"))];
        await DiscoverAsync(reconciler, connection, devices);
        check.Asked.ShouldBe([connection], "the server is new");
        var (revision, before) = (_reader.Revision, logs.Entries.Count);

        // By hand, and with a report whose server is new again.
        check.Gone = true;
        (await reconciler.ImportAsync(connection, new ImportRequest([.. devices.Select(d => d.NativeId)]), _context, null, Ct)).Error.Code.Value.ShouldBe("registry.connection.not_found");
        var other = ConnectionId.New();
        var report = new InventoryReport([new InventoryServer("srv", null, _partServer, "Server", new Dictionary<string, WpValue>())], devices, IsComplete: true);
        (await reconciler.ReconcileAsync(other, report, new ReconcileOptions(AutoImportNew: true, Root.Id), Ct)).Error.Code.Value.ShouldBe("registry.connection.not_found");

        check.Asked.ShouldBe([connection, connection, other], "no part is tried again or in halves");
        _reader.Revision.ShouldBe(revision);
        DevicesByNativeId().ShouldBeEmpty();
        (await reconciler.GetDiscoveredAsync(other, null, Ct)).ShouldBeEmpty();
        logs.Entries.Skip(before).Select(e => e.EventId).ShouldBe([1513, 1513]);

        // What is there already can still be changed: only what is new needs its connection.
        var server = _reader.GetServersOfConnection(connection).ShouldHaveSingleItem();
        (await checking.ApplyAsync(new RegistryChangeBatch([new RegistryChange.UpsertServer(server with { Maintenance = true }, server.Version)]), _context, Ct)).IsSuccess.ShouldBeTrue();
    }

    [Theory]
    [InlineData("api")]
    [InlineData("publish:0197")]
    [InlineData("import:0197")]
    [InlineData("integration:0197")]
    public async Task REG_U_117_Whoever_creates_a_server_or_a_device_needs_a_stored_connection(string origin)
    {
        var check = new ConnectionCheck();
        using var checking = new RegistryWriter(_factory, _types, _values, _outbox, _clock, NullLogger<RegistryWriter>.Instance, s => _snapshot = s, () => _snapshot, _enrichmentCache, _feed, connections: check);
        var connection = ConnectionId.New();
        await DiscoverAsync(new InventoryReconciler(_reader, checking, _types, _factory, _clock, NullLogger<InventoryReconciler>.Instance), connection, [PartDevice("d-1")]);
        var server = _reader.GetServersOfConnection(connection).ShouldHaveSingleItem();
        check.Gone = true;

        var created = await checking.ApplyAsync(new RegistryChangeBatch([new RegistryChange.UpsertServer(server with { Id = ServerId.New(), NativeId = "second", Version = 0 })]),
            new ChangeContext(null, origin), Ct);

        created.Error.Code.Value.ShouldBe("registry.connection.not_found");
        _reader.GetServersOfConnection(connection).Count.ShouldBe(1);
    }

    private sealed class ConnectionCheck : IRegistryConnectionCheck
    {
        public bool Gone { get; set; }

        public List<ConnectionId> Asked { get; } = [];

        public Task<ConnectionId?> FindMissingAsync(IReadOnlyCollection<ConnectionId> ids, DbConnection connection, DbTransaction transaction, CancellationToken ct)
        {
            Asked.AddRange(ids);
            return Task.FromResult<ConnectionId?>(Gone ? ids.First() : null);
        }
    }

    [Fact]
    public async Task REG_U_112_An_import_by_hand_that_ends_early_goes_on_with_the_same_request()
    {
        var connection = ConnectionId.New();
        var writer = new WatchedWriter(_writer);
        var reconciler = PartsReconciler(writer, partSize: 10);
        InventoryDevice[] devices = [.. Enumerable.Range(0, 35).Select(i => PartDevice($"d-{i:00}"))];
        await DiscoverAsync(reconciler, connection, devices);
        writer.Batches.Clear();
        var request = new ImportRequest([.. devices.Select(d => d.NativeId)]);
        writer.Before = number => number == 3 ? RegistryErrors.WriteBusy() : null;

        (await reconciler.ImportAsync(connection, request, _context, null, Ct)).Error.Code.Value.ShouldBe("registry.write.busy");

        var first = DevicesByNativeId();
        first.Count.ShouldBe(20);
        (await reconciler.CountDiscoveredAsync(connection, Ct)).ShouldBe(new Dictionary<DiscoveredStatus, int> { [DiscoveredStatus.Imported] = 20, [DiscoveredStatus.New] = 15 }, ignoreOrder: true);

        // Somebody closes the page during the next one: that part is in.
        writer.Before = null;
        using var closed = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        writer.After = _ => closed.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => reconciler.ImportAsync(connection, request, _context, null, closed.Token));
        (await reconciler.CountDiscoveredAsync(connection, Ct))[DiscoveredStatus.Imported].ShouldBe(30);

        writer.After = null;
        (await reconciler.ImportAsync(connection, request, _context, null, Ct)).Value.ShouldBe(new ImportOutcome(5, null));
        var all = DevicesByNativeId();
        all.Count.ShouldBe(35);
        first.ShouldAllBe(d => all[d.Key] == d.Value, "what is there already is not touched");
    }

    [Fact]
    public async Task REG_U_135_The_place_a_system_suggests_is_told_and_puts_nothing_there()
    {
        var connection = ConnectionId.New();
        var room = await RoomAsync();
        var reconciler = new InventoryReconciler(_reader, _writer, _types, _factory, _clock, NullLogger<InventoryReconciler>.Instance);
        var reported = PartDevice("d-1") with
        {
            VendorAttributes = new Dictionary<string, WpValue> { ["suggestedLocation"] = WpValue.String("Room"), ["ip"] = WpValue.String("10.0.0.1") },
        };
        await DiscoverAsync(reconciler, connection, [reported]);
        (await reconciler.GetDiscoveredAsync(connection, null, Ct)).Single(d => d.NativeId == "d-1").VendorAttributes["suggestedLocation"].ShouldBe(WpValue.String("Room"));

        (await reconciler.ImportAsync(connection, new ImportRequest(["d-1"]), _context, null, Ct)).IsSuccess.ShouldBeTrue();
        Check();

        // Reported again: still no attribute of the device.
        await DiscoverAsync(reconciler, connection, [reported with { VendorName = "Renamed" }]);
        DevicesByNativeId()["d-1"].VendorName.ShouldBe("Renamed");
        Check();

        void Check()
        {
            var device = DevicesByNativeId()["d-1"];
            device.Attributes.Keys.ShouldBe(["ip"]);
            device.LocationId.ShouldNotBe(room);
        }
    }

    [Fact]
    public async Task REG_U_113_Who_may_not_import_all_of_it_imports_nothing()
    {
        var connection = ConnectionId.New();
        var room = await RoomAsync();
        var reconciler = new InventoryReconciler(_reader, _writer, _types, _factory, _clock, LoggerFactory.Create(_ => { }).CreateLogger<InventoryReconciler>(), new OnlyAt(room)) { PartSize = 10 };
        InventoryDevice[] devices = [.. Enumerable.Range(0, 35).Select(i => PartDevice($"d-{i:00}"))];
        await DiscoverAsync(reconciler, connection, devices);

        // Only the last one, which would be in the last part, goes elsewhere.
        var refused = await reconciler.ImportAsync(connection, new ImportRequest([.. devices.Select(d => d.NativeId)],
            new Dictionary<string, ImportOverrides> { ["d-34"] = new(LocationId: Root.Id) }, room), _context with { Actor = UserId.New() }, null, Ct);

        refused.Error.Code.Value.ShouldBe("common.forbidden");
        DevicesByNativeId().ShouldBeEmpty();
        (await reconciler.CountDiscoveredAsync(connection, Ct)).ShouldBe(new Dictionary<DiscoveredStatus, int> { [DiscoveredStatus.New] = 35 });
    }

    [Fact]
    public async Task REG_U_115_A_parent_that_moves_during_an_import_takes_no_device_where_the_person_may_not_write()
    {
        var connection = ConnectionId.New();
        var room = await RoomAsync();
        var writer = new WatchedWriter(_writer);
        var reconciler = new InventoryReconciler(_reader, writer, _types, _factory, _clock, LoggerFactory.Create(_ => { }).CreateLogger<InventoryReconciler>(), new OnlyAt(room)) { PartSize = 10 };
        InventoryDevice[] devices = [PartDevice("parent"), .. Enumerable.Range(0, 24).Select(i => PartDevice($"d-{i:00}", "parent"))];
        await DiscoverAsync(reconciler, connection, devices);
        writer.Batches.Clear();
        var request = new ImportRequest([.. devices.Select(d => d.NativeId)], new Dictionary<string, ImportOverrides> { ["parent"] = new(LocationId: room) });

        // Somebody else moves the parent once the first part is in.
        async Task MoveAsync(LocationId to) => (await _writer.ApplyAsync(new RegistryChangeBatch(
            [new RegistryChange.UpsertDevice(DevicesByNativeId()["parent"] with { LocationId = to })]), _context, Ct)).IsSuccess.ShouldBeTrue();
        var user = _context with { Actor = UserId.New() };
        writer.AfterAsync = number => number == 1 ? MoveAsync(Root.Id) : Task.CompletedTask;

        (await reconciler.ImportAsync(connection, request, user, null, Ct)).Error.Code.Value.ShouldBe("common.forbidden");

        DevicesByNativeId().Values.Where(d => d.NativeId != "parent").ShouldAllBe(d => d.LocationId == room);
        DevicesByNativeId().Count.ShouldBe(10, "what was written before stays");
        (await reconciler.CountDiscoveredAsync(connection, Ct)).ShouldBe(new Dictionary<DiscoveredStatus, int> { [DiscoveredStatus.Imported] = 10, [DiscoveredStatus.New] = 15 }, ignoreOrder: true);

        await MoveAsync(room);
        writer.AfterAsync = null;
        (await reconciler.ImportAsync(connection, request, user, null, Ct)).Value.ShouldBe(new ImportOutcome(15, null));
    }

    [Fact]
    public async Task REG_U_114_An_item_taken_off_the_list_during_an_import_holds_up_no_other()
    {
        var connection = ConnectionId.New();
        var writer = new WatchedWriter(_writer);
        var reconciler = PartsReconciler(writer, partSize: 10);
        InventoryDevice[] devices = [.. Enumerable.Range(0, 25).Select(i => PartDevice($"d-{i:00}"))];
        await DiscoverAsync(reconciler, connection, devices);
        writer.Batches.Clear();
        writer.BeforeAsync = async number =>
        {
            if (number == 1)
            {
                await using var db = await _factory.CreateDbContextAsync(Ct);
                db.DiscoveredItems.Remove(await db.DiscoveredItems.SingleAsync(d => d.NativeId == "d-04", Ct));
                await db.SaveChangesAsync(Ct);
            }
        };

        (await reconciler.ImportAsync(connection, new ImportRequest([.. devices.Select(d => d.NativeId)]), _context, null, Ct)).Value.Imported.ShouldBe(25);

        (await reconciler.CountDiscoveredAsync(connection, Ct)).ShouldBe(new Dictionary<DiscoveredStatus, int> { [DiscoveredStatus.Imported] = 24 });
    }

    private async Task<LocationId> RoomAsync()
    {
        var room = LocationId.New();
        (await _writer.ApplyAsync(new RegistryChangeBatch([new RegistryChange.UpsertLocation(
            new Location(room, Root.Id, new LocalizedName("Room", new Dictionary<string, string>()), LocationKind.Room, "", 0, null, null, null, 1, 0))]), _context, Ct)).IsSuccess.ShouldBeTrue();
        return room;
    }

    private async Task DiscoverAsync(InventoryReconciler reconciler, ConnectionId connection, IReadOnlyList<InventoryDevice> devices) =>
        (await reconciler.ReconcileAsync(connection, PartReport(devices), new ReconcileOptions(false, Root.Id), Ct)).IsSuccess.ShouldBeTrue();
}
