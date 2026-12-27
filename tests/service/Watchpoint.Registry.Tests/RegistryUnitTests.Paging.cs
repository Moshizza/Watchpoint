using Shouldly;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Registry.Contracts;
using Watchpoint.Registry.Internal;
using Xunit;

namespace Watchpoint.Registry.Tests;

public partial class RegistryUnitTests
{
    private static readonly TypeRef _door = new(TypeId.FromTrusted("ac.door"), SemVersion.Parse("1.0.0").Value);

    private Device Door(string name, ServerId server, DateTimeOffset createdAt = default, string? nativeId = null) => new(DeviceId.New(), _door, server, null, nativeId ?? name, null, name, Root.Id, [],
        new Dictionary<string, WpValue>(), new Dictionary<CustomFieldId, WpValue>(), new HashSet<CapabilityId>(), null, true, false, false, createdAt, 0);

    /// <summary>The site with exactly these devices, without a database.</summary>
    private void Hold(IEnumerable<Device> devices, params Server[] servers) => _snapshot = new RegistrySnapshot(_snapshot.Revision + 1, _snapshot.Site, _snapshot.Locations,
        _snapshot.TagFamilies, _snapshot.Tags, servers.ToDictionary(s => s.Id), devices.ToDictionary(d => d.Id), [], _snapshot.CustomFields);

    [Theory]
    [InlineData("name")]
    [InlineData("-name")]
    [InlineData("type,-createdAt")]
    [InlineData("location,name")]
    public void REG_U_088_The_pages_of_one_reading_go_on_where_the_last_one_ended(string sort)
    {
        // Two of each name: the id decides between them.
        var server = ServerId.New();
        var devices = Enumerable.Range(0, 60).Select(i => Door($"Door {i / 2:D2}", server, _clock.GetUtcNow().AddMinutes(i / 3), $"d{i}")).ToList();
        Hold(devices);
        var query = new DeviceQuery(Sort: SortSpec.Parse(sort, DeviceQuery.SortFields, DeviceQuery.DefaultSort).Value);
        var whole = _reader.QueryDevices(query, new PageRequest(1000)).Items.Select(d => d.Id).ToList();
        whole.Count.ShouldBe(60);

        // The device the first page ended with is renamed, and the one the second page ended with is deleted.
        var first = _reader.QueryDevices(query, new PageRequest(20));
        var renamed = first.Items[^1].Id;
        List<Device> now = [.. devices.Select(d => d.Id == renamed ? d with { VendorName = "Zzz" } : d)];
        Hold(now);
        var second = _reader.QueryDevices(query, new PageRequest(20, first.NextCursor));
        Hold(now.Where(d => d.Id != second.Items[^1].Id));
        var third = _reader.QueryDevices(query, new PageRequest(1000, second.NextCursor));
        third.NextCursor.ShouldBeNull();
        first.Items.Concat(second.Items).Concat(third.Items).Select(d => d.Id).Where(d => d != renamed).ShouldBe(whole.Where(d => d != renamed), "each once, in the same order");

        // A filter goes with the pages, and what is no cursor begins at the beginning.
        var few = query with { Within = whole.Where((_, i) => i % 2 == 0).ToHashSet() };
        Hold(devices);
        var half = _reader.QueryDevices(few, new PageRequest(25));
        half.Items.Select(d => d.Id).Concat(_reader.QueryDevices(few, new PageRequest(25, half.NextCursor)).Items.Select(d => d.Id)).ShouldBe(whole.Where((_, i) => i % 2 == 0));
        _reader.QueryDevices(query, new PageRequest(1, "no cursor")).Items.Single().Id.ShouldBe(whole[0]);
    }

    [Fact]
    public void REG_U_089_The_order_of_the_devices_is_kept_with_the_revision()
    {
        Hold(Enumerable.Range(0, 5).Select(i => Door($"Door {i}", ServerId.New())));
        var before = _snapshot;
        before.Ordered(DeviceQuery.DefaultSort).ShouldBeSameAs(before.Ordered(DeviceQuery.DefaultSort));
        SortSpec By(string sort) => SortSpec.Parse(sort, DeviceQuery.SortFields, DeviceQuery.DefaultSort).Value;

        // Three more at most: whoever asks chooses the fields.
        foreach (var sort in new[] { "-name", "type", "location" })
        {
            before.Ordered(By(sort)).ShouldBeSameAs(before.Ordered(By(sort)));
        }

        before.Ordered(By("createdAt")).ShouldNotBeSameAs(before.Ordered(By("createdAt")));
        Hold([]);
        _reader.QueryDevices(new DeviceQuery(), new PageRequest(10)).Items.ShouldBeEmpty();
    }

    [Fact]
    public async Task REG_U_090_Every_device_of_a_large_server_is_known_when_its_inventory_comes()
    {
        var connection = ConnectionId.New();
        var type = new TypeRef(TypeId.FromTrusted("generic.server"), SemVersion.Parse("1.0.0").Value);
        var server = new Server(ServerId.New(), type, connection, null, "srv-1", null, "Server", Root.Id, [], new Dictionary<string, WpValue>(), true, false, 0);
        Hold(Enumerable.Range(1, 10_001).Select(i => Door($"door-{i:D5}", server.Id)), server);
        var report = new InventoryReport([new InventoryServer("srv-1", null, type, "Server", new Dictionary<string, WpValue>())],
            [new InventoryDevice("door-10001", "srv-1", null, _door, "door-10001", new Dictionary<string, WpValue>(), new HashSet<CapabilityId>(), [])], IsComplete: false);
        var reconciler = CreateReconciler();

        (await reconciler.ReconcileAsync(connection, report, new ReconcileOptions(false, Root.Id), TestContext.Current.CancellationToken)).IsSuccess.ShouldBeTrue();

        (await reconciler.GetDiscoveredAsync(connection, null, TestContext.Current.CancellationToken)).ShouldBeEmpty();
    }

    [Fact]
    public void REG_U_092_Named_devices_stay_within_what_may_be_seen_and_the_other_filters()
    {
        var servers = new[] { ServerId.New(), ServerId.New() };
        var devices = Enumerable.Range(0, 40).Select(i => Door($"Door {i:D2}", servers[i % 2])).ToList();
        Hold(devices);
        IReadOnlyList<DeviceId> ids = [.. devices.Take(20).Select(d => d.Id), DeviceId.New()];
        var seen = devices.Skip(10).Select(d => d.Id).ToHashSet();

        IEnumerable<DeviceId> Read(DeviceQuery query) => _reader.QueryDevices(query, new PageRequest(1000)).Items.Select(d => d.Id);

        Read(new DeviceQuery(Ids: ids)).ShouldBe(devices.Take(20).Select(d => d.Id));
        Read(new DeviceQuery(Ids: ids, Within: seen)).ShouldBe(devices.Skip(10).Take(10).Select(d => d.Id));
        Read(new DeviceQuery(Ids: ids, Within: seen, Servers: [servers[0]])).ShouldBe(devices.Skip(10).Take(10).Where((_, i) => i % 2 == 0).Select(d => d.Id));
        Read(new DeviceQuery(Ids: ids, Within: new HashSet<DeviceId>())).ShouldBeEmpty();
    }

    [Fact]
    public async Task REG_U_093_A_link_is_found_by_its_id_as_the_last_change_left_it()
    {
        var server = new Server(ServerId.New(), new TypeRef(TypeId.FromTrusted("generic.server"), SemVersion.Parse("1.0.0").Value), ConnectionId.New(), null, "srv", null, "V", Root.Id, [],
            new Dictionary<string, WpValue>(), true, false, 0);
        Device[] doors = [Door("a", server.Id), Door("b", server.Id), Door("c", server.Id)];
        var link = new DeviceLink(LinkId.New(), LinkKind.Controls, doors[0].Id, doors[1].Id, 0);

        async Task Apply(params RegistryChange[] changes) =>
            (await _writer.ApplyAsync(new RegistryChangeBatch(changes), _context, TestContext.Current.CancellationToken)).IsSuccess.ShouldBeTrue();

        _reader.GetLink(link.Id).Error.Code.Value.ShouldBe("registry.link.not_found");
        await Apply([new RegistryChange.UpsertServer(server), .. doors.Select(d => new RegistryChange.UpsertDevice(d)), new RegistryChange.UpsertLink(link)]);
        _reader.GetLink(link.Id).Value.To.ShouldBe(doors[1].Id);

        await Apply(new RegistryChange.UpsertLink(_reader.GetLink(link.Id).Value with { To = doors[2].Id }));
        _reader.GetLink(link.Id).Value.To.ShouldBe(doors[2].Id);

        await Apply(new RegistryChange.DeleteDevice(doors[2].Id, DeleteChildren: false));
        _reader.GetLink(link.Id).IsSuccess.ShouldBeFalse("it went with its device");
    }
}
