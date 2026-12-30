using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Registry.Contracts;
using Watchpoint.Registry.Internal;
using Xunit;

namespace Watchpoint.Registry.Tests;

/// <summary>An inventory larger than one batch of the registry is reconciled in parts (spec REG §8, #872).</summary>
public sealed partial class RegistryUnitTests
{
    private static readonly TypeRef _partServer = new(TypeId.FromTrusted("generic.server"), SemVersion.Parse("1.0.0").Value);
    private static readonly TypeRef _partDoor = new(TypeId.FromTrusted("ac.door"), SemVersion.Parse("1.0.0").Value);

    [Fact]
    public async Task REG_U_094_An_inventory_above_the_batch_limit_is_imported_in_parts()
    {
        var connection = ConnectionId.New();
        var writer = new WatchedWriter(_writer);
        var reconciler = PartsReconciler(writer);

        // 5,100 children before their 5,100 parents, each child linked to the parent of the next one: far more than 10,000 changes.
        const int pairs = 5_100;
        var children = Enumerable.Range(0, pairs).Select(i => PartDevice($"child-{i}", $"parent-{i}") with { Links = [new InventoryLink("controls", $"parent-{(i + 1) % pairs}")] });
        var parents = Enumerable.Range(0, pairs).Select(i => PartDevice($"parent-{i}"));
        var report = PartReport([.. children, .. parents]);

        var result = await reconciler.ReconcileAsync(connection, report, new ReconcileOptions(true, Root.Id), Ct);

        result.IsSuccess.ShouldBeTrue(result.IsSuccess ? null : result.Error.Code.Value);
        result.Value.Imported.ShouldBe((2 * pairs) + 1);
        writer.Batches.ShouldAllBe(b => b.Changes.Count <= InventoryReconciler.DefaultPartSize);
        writer.Batches.Sum(b => b.Changes.Count).ShouldBe((3 * pairs) + 1, "nothing is written twice");
        var order = writer.Batches.SelectMany(b => b.Changes).ToList();
        order[0].ShouldBeOfType<RegistryChange.UpsertServer>();
        order.FindIndex(c => c is RegistryChange.UpsertLink).ShouldBe((2 * pairs) + 1, "the links come after all devices");
        var devices = DevicesByNativeId();
        devices.Count.ShouldBe(2 * pairs);
        devices["child-7"].ParentId.ShouldBe(devices["parent-7"].Id);
        _reader.GetLinks(devices["child-7"].Id, LinkKind.Controls, LinkDirection.Outgoing).Single().To.ShouldBe(devices["parent-8"].Id);
        (await reconciler.GetDiscoveredAsync(connection, null, Ct)).ShouldBeEmpty("everything is imported");

        // The same report again changes nothing.
        writer.Batches.Clear();
        var again = await reconciler.ReconcileAsync(connection, report, new ReconcileOptions(true, Root.Id), Ct);
        again.Value.Unchanged.ShouldBe((2 * pairs) + 1);
        writer.Batches.ShouldBeEmpty();
    }

    [Fact]
    public async Task REG_U_095_A_part_whose_record_is_too_large_for_the_log_is_made_smaller()
    {
        var connection = ConnectionId.New();
        using var limited = WriterWith(new MeasuringLimit(16 * 1024));
        var writer = new WatchedWriter(limited);
        var reconciler = PartsReconciler(writer);

        var result = await reconciler.ReconcileAsync(connection, PartReport([.. Enumerable.Range(0, 1_000).Select(i => PartDevice($"d-{i}"))]), new ReconcileOptions(true, Root.Id), Ct);

        result.IsSuccess.ShouldBeTrue(result.IsSuccess ? null : result.Error.Code.Value);
        DevicesByNativeId().Count.ShouldBe(1_000);
        writer.Batches.Count.ShouldBeLessThan(30, "the size found is kept, not looked for again in each part");
    }

    [Fact]
    public async Task REG_U_096_What_is_in_stays_when_a_later_part_fails_and_the_next_report_goes_on_from_there()
    {
        var connection = ConnectionId.New();
        var writer = new WatchedWriter(_writer);
        var reconciler = PartsReconciler(writer, partSize: 10);
        await _writer.ApplyAsync(new RegistryChangeBatch([new RegistryChange.UpsertServer(new Server(ServerId.New(), _partServer, connection, null, "srv-1", null, "Server", Root.Id, [],
            new Dictionary<string, WpValue>(), true, false, 0))]), _context, Ct);
        await reconciler.ReconcileAsync(connection, PartReport([PartDevice("gone")]), new ReconcileOptions(true, Root.Id), Ct);
        writer.Batches.Clear();

        var report = PartReport([.. Enumerable.Range(0, 45).Select(i => PartDevice($"d-{i}"))]);
        writer.Before = number => number == 3 ? RegistryErrors.WriteBusy() : null;
        var failed = await reconciler.ReconcileAsync(connection, report, new ReconcileOptions(true, Root.Id), Ct);

        failed.Error.Code.Value.ShouldBe("registry.write.busy");
        var kept = DevicesByNativeId();
        kept.Keys.Count(k => k.StartsWith("d-", StringComparison.Ordinal)).ShouldBe(20);
        kept["gone"].Orphaned.ShouldBeFalse("the report was not gone through to its end");

        // What is not in yet can be imported by hand.
        var list = await reconciler.GetDiscoveredAsync(connection, DiscoveredStatus.New, Ct);
        list.Select(d => d.NativeId).ShouldBe(Enumerable.Range(20, 25).Select(i => $"d-{i}"), ignoreOrder: true);

        writer.Before = null;
        var next = await reconciler.ReconcileAsync(connection, report, new ReconcileOptions(true, Root.Id), Ct);
        next.Value.Imported.ShouldBe(25);
        next.Value.Orphaned.ShouldBe(1);
        var all = DevicesByNativeId();
        all.Count.ShouldBe(46);
        all.Values.Where(d => d.NativeId != "gone").ShouldAllBe(d => d.Version == 1);
        kept.Where(k => k.Key != "gone").ShouldAllBe(k => all[k.Key].Id == k.Value.Id);
        all["gone"].Orphaned.ShouldBeTrue();
        (await reconciler.GetDiscoveredAsync(connection, DiscoveredStatus.New, Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task REG_U_097_A_change_that_somebody_makes_meanwhile_is_kept()
    {
        var connection = ConnectionId.New();
        var writer = new WatchedWriter(_writer);
        var reconciler = PartsReconciler(writer, partSize: 10);
        InventoryDevice[] devices = [.. Enumerable.Range(0, 40).Select(i => PartDevice($"d-{i}"))];
        await reconciler.ReconcileAsync(connection, PartReport(devices), new ReconcileOptions(true, Root.Id), Ct);
        writer.Batches.Clear();
        var before = DevicesByNativeId();

        // While the second part is on its way: one device of it gets a name, another one is deleted.
        var edited = false;
        writer.BeforeAsync = async number =>
        {
            if (number == 2 && !edited)
            {
                edited = true;
                var named = before["d-15"] with { DisplayName = LocalizedName.Of("Back door") };
                (await _writer.ApplyAsync(new RegistryChangeBatch([new RegistryChange.UpsertDevice(named, named.Version), new RegistryChange.DeleteDevice(before["d-16"].Id, DeleteChildren: false)]), _context, Ct)).IsSuccess.ShouldBeTrue();
            }
        };
        var result = await reconciler.ReconcileAsync(connection, PartReport([.. devices.Select(d => d with { VendorName = "New " + d.NativeId })]), new ReconcileOptions(false, Root.Id), Ct);

        result.IsSuccess.ShouldBeTrue(result.IsSuccess ? null : result.Error.Code.Value);
        result.Value.Updated.ShouldBe(39);
        var after = DevicesByNativeId();
        after["d-15"].DisplayName!.Default.ShouldBe("Back door");
        after.ShouldNotContainKey("d-16");
        after.Values.ShouldAllBe(d => d.VendorName == "New " + d.NativeId);
        (await reconciler.GetDiscoveredAsync(connection, DiscoveredStatus.New, Ct)).Single().NativeId.ShouldBe("d-16");
    }

    [Fact]
    public async Task REG_U_098_A_device_deleted_meanwhile_is_not_written_again()
    {
        var connection = ConnectionId.New();
        await PartsReconciler(_writer).ReconcileAsync(connection, PartReport([PartDevice("d-1")]), new ReconcileOptions(true, Root.Id), Ct);
        var device = DevicesByNativeId()["d-1"];
        var server = _reader.GetServer(device.ServerId).Value;
        await _writer.ApplyAsync(new RegistryChangeBatch([new RegistryChange.DeleteServer(server.Id, DeleteDevices: true)]), _context, Ct);

        // Both name the version they knew: there is nothing to update any more.
        (await _writer.ApplyAsync(new RegistryChangeBatch([new RegistryChange.UpsertServer(server, server.Version)]), _context, Ct)).Error.Code.Value.ShouldBe("registry.server.not_found");
        (await _writer.ApplyAsync(new RegistryChangeBatch([new RegistryChange.UpsertDevice(device, device.Version)]), _context, Ct)).Error.Code.Value.ShouldBe("registry.device.not_found");
    }

    [Fact]
    public async Task REG_U_099_A_reconciliation_ends_between_two_parts_when_it_is_stopped()
    {
        var connection = ConnectionId.New();
        var writer = new WatchedWriter(_writer);
        var reconciler = PartsReconciler(writer, partSize: 10);
        var report = PartReport([.. Enumerable.Range(0, 40).Select(i => PartDevice($"d-{i}"))]);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        writer.After = number => { if (number == 2) stop.Cancel(); };

        await Should.ThrowAsync<OperationCanceledException>(() => reconciler.ReconcileAsync(connection, report, new ReconcileOptions(true, Root.Id), stop.Token));

        writer.Batches.Count.ShouldBe(2);
        DevicesByNativeId().Count.ShouldBe(19);

        writer.After = null;
        (await reconciler.ReconcileAsync(connection, report, new ReconcileOptions(true, Root.Id), Ct)).Value.Imported.ShouldBe(21);
        DevicesByNativeId().Values.ShouldAllBe(d => d.Version == 1);
    }

    [Fact]
    public async Task REG_U_100_Devices_that_are_gone_or_back_are_marked_in_parts()
    {
        var connection = ConnectionId.New();
        var writer = new WatchedWriter(_writer);
        var reconciler = PartsReconciler(writer, partSize: 10);
        InventoryDevice[] devices = [.. Enumerable.Range(0, 35).Select(i => PartDevice($"d-{i}"))];
        var options = new ReconcileOptions(true, Root.Id);
        await reconciler.ReconcileAsync(connection, PartReport(devices), options, Ct);

        writer.Batches.Clear();
        (await reconciler.ReconcileAsync(connection, PartReport([devices[0]]), options, Ct)).Value.Orphaned.ShouldBe(34);
        writer.Batches.Count.ShouldBe(4);
        DevicesByNativeId().Values.Count(d => d.Orphaned).ShouldBe(34);

        writer.Batches.Clear();
        (await reconciler.ReconcileAsync(connection, PartReport(devices), options, Ct)).Value.Restored.ShouldBe(34);
        writer.Batches.Count.ShouldBe(4);
        DevicesByNativeId().Values.ShouldAllBe(d => !d.Orphaned);
    }

    [Fact]
    public async Task REG_U_101_Parents_that_the_report_names_in_a_circle_or_on_another_server_hold_nothing_up()
    {
        var connection = ConnectionId.New();
        var reconciler = PartsReconciler(_writer);
        var report = new InventoryReport(
            [PartServerItem("srv-1"), PartServerItem("srv-2")],
            [
                PartDevice("a", "b"), PartDevice("b", "a"),

                // The same native id on two servers: each child goes to the parent on its own server.
                PartDevice("door"), PartDevice("reader", "door"), PartDevice("door") with { ServerNativeId = "srv-2" }, PartDevice("reader", "door") with { ServerNativeId = "srv-2" },
            ],
            IsComplete: true);

        var result = await reconciler.ReconcileAsync(connection, report, new ReconcileOptions(true, Root.Id), Ct);

        result.IsSuccess.ShouldBeTrue(result.IsSuccess ? null : result.Error.Code.Value);
        var all = _reader.QueryDevices(new DeviceQuery(), new PageRequest(100)).Items;
        all.Count.ShouldBe(6);
        all.Where(d => d.NativeId == "reader").ShouldAllBe(d => all.Single(p => p.Id == d.ParentId).NativeId == "door" && all.Single(p => p.Id == d.ParentId).ServerId == d.ServerId);
        all.Count(d => d.NativeId is "a" or "b" && d.ParentId is null).ShouldBe(1, "one of the two is on top");
    }

    private InventoryReconciler PartsReconciler(IRegistryWriter writer, int partSize = InventoryReconciler.DefaultPartSize) =>
        new(_reader, writer, _types, _factory, _clock, NullLogger<InventoryReconciler>.Instance) { PartSize = partSize };

    private Dictionary<string, Device> DevicesByNativeId() =>
        _reader.QueryDevices(new DeviceQuery(), new PageRequest(int.MaxValue)).Items.ToDictionary(d => d.NativeId, StringComparer.Ordinal);

    private static InventoryServer PartServerItem(string nativeId) => new(nativeId, null, _partServer, "Server", new Dictionary<string, WpValue>());

    private static InventoryReport PartReport(IReadOnlyList<InventoryDevice> devices) => new([PartServerItem("srv-1")], devices, IsComplete: true);

    [Fact]
    public async Task REG_U_102_Who_asks_is_told_how_far_it_is_after_each_part()
    {
        var connection = ConnectionId.New();
        var writer = new WatchedWriter(_writer);
        var reconciler = PartsReconciler(writer, partSize: 10);
        var told = new Told();
        var report = PartReport([.. Enumerable.Range(0, 25).Select(i => PartDevice($"d-{i}") with { Links = i < 12 ? [new InventoryLink("controls", $"d-{i + 1}")] : [] })]);

        // The third part, with the last devices and the first links, is refused.
        writer.Before = number => number == 3 ? RegistryErrors.WriteBusy() : null;
        var options = new ReconcileOptions(true, Root.Id) { Progress = told };
        (await reconciler.ReconcileAsync(connection, report, options, Ct)).IsSuccess.ShouldBeFalse();
        told.Items.ShouldBe([new(0, 25, 0, 12), new(9, 25, 0, 12), new(19, 25, 0, 12)]);

        // What is in counts as done.
        told.Items.Clear();
        writer.Before = null;
        (await reconciler.ReconcileAsync(connection, report, options, Ct)).IsSuccess.ShouldBeTrue();
        told.Items.ShouldBe([new(0, 25, 0, 12), new(25, 25, 4, 12), new(25, 25, 12, 12)]);
    }

    private sealed class Told : IProgress<InventoryProgress>
    {
        public List<InventoryProgress> Items { get; } = [];

        public void Report(InventoryProgress value) => Items.Add(value);
    }

    private static InventoryDevice PartDevice(string nativeId, string? parent = null) =>
        new(nativeId, "srv-1", parent, _partDoor, nativeId, new Dictionary<string, WpValue>(), new HashSet<CapabilityId>(), []);

    /// <summary>The writer with something that happens before or after a batch; the batches count from 1.</summary>
    private sealed class WatchedWriter(IRegistryWriter inner) : IRegistryWriter
    {
        /// <summary>The batches that were written.</summary>
        public List<RegistryChangeBatch> Batches { get; } = [];

        /// <summary>The batches that were tried, also those that were refused.</summary>
        public int Attempts { get; set; }

        /// <summary>The answer in place of the batch, if any.</summary>
        public Func<int, Error?>? Before { get; set; }

        /// <summary>The answer in place of the batch that is looked at, if any.</summary>
        public Func<RegistryChangeBatch, Error?>? Refusing { get; set; }

        public Func<int, Task>? BeforeAsync { get; set; }

        public Action<int>? After { get; set; }

        public Func<int, Task>? AfterAsync { get; set; }

        public event EventHandler<RegistryChangedEventArgs>? Changed { add => inner.Changed += value; remove => inner.Changed -= value; }

        public async Task<Result> ApplyAsync(RegistryChangeBatch batch, ChangeContext context, CancellationToken ct = default)
        {
            var number = Batches.Count + 1;
            Attempts++;
            if ((Before?.Invoke(number) ?? Refusing?.Invoke(batch)) is { } refused)
            {
                return refused;
            }

            await (BeforeAsync?.Invoke(number) ?? Task.CompletedTask);
            var result = await inner.ApplyAsync(batch, context, ct);
            if (result.IsSuccess)
            {
                Batches.Add(batch);
                After?.Invoke(number);
                await (AfterAsync?.Invoke(number) ?? Task.CompletedTask);
            }

            return result;
        }
    }
}
