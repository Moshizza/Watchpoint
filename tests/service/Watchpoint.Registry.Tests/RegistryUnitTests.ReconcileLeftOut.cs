using Microsoft.Extensions.Logging;
using Shouldly;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Registry.Contracts;
using Watchpoint.Registry.Internal;
using Watchpoint.Testing.Logging;
using Xunit;

namespace Watchpoint.Registry.Tests;

/// <summary>What the registry refuses is left out of an inventory, and the rest goes on (spec REG §8, #872).</summary>
public sealed partial class RegistryUnitTests
{
    [Fact]
    public async Task REG_U_103_A_device_that_is_refused_is_left_out_with_what_hangs_on_it_and_the_rest_goes_on()
    {
        var connection = ConnectionId.New();
        var writer = new WatchedWriter(_writer);
        var reconciler = PartsReconciler(writer);
        var options = new ReconcileOptions(true, Root.Id);
        await reconciler.ReconcileAsync(connection, PartReport([PartDevice("gone")]), options, Ct);
        writer.Batches.Clear();
        writer.Attempts = 0;

        var devices = Enumerable.Range(0, 5_000).Select(i => PartDevice($"d-{i}")).ToList();
        devices[1_234] = devices[1_234] with { Type = _partServer, VendorName = "Odd one" };
        devices[4_321] = devices[4_321] with { Type = _partServer };
        devices.Add(PartDevice("child", "d-1234"));
        devices.Add(PartDevice("grandchild", "child"));
        devices[0] = devices[0] with { Links = [new InventoryLink("controls", "d-1234"), new InventoryLink("controls", "d-1")] };
        devices[1_234] = devices[1_234] with { Links = [new InventoryLink("controls", "d-1")] };
        var report = PartReport(devices);

        var result = await reconciler.ReconcileAsync(connection, report, options, Ct);

        result.IsSuccess.ShouldBeTrue(result.IsSuccess ? null : result.Error.Code.Value);
        result.Value.Imported.ShouldBe(4_998);
        result.Value.Orphaned.ShouldBe(1, "the report is complete, and it is gone through to its end");
        var left = result.Value.LeftOut.ShouldNotBeNull();
        left.Refused.ShouldBe(2);
        left.Dependent.ShouldBe(2);
        left.First.Select(r => (r.NativeId, r.Reason.Code.Value)).ShouldBe([("d-1234", "registry.type.invalid_role"), ("d-4321", "registry.type.invalid_role")]);
        left.First[0].Name.ShouldBe("Odd one");
        result.Value.Warnings.ShouldBeEmpty();
        var all = DevicesByNativeId();
        all.Count.ShouldBe(4_999);
        string[] leftOut = ["d-1234", "d-4321", "child", "grandchild"];
        leftOut.ShouldAllBe(n => !all.ContainsKey(n));
        _reader.GetLinks(all["d-0"].Id, LinkKind.Controls, LinkDirection.Outgoing).Single().To.ShouldBe(all["d-1"].Id);
        (await reconciler.GetDiscoveredAsync(connection, DiscoveredStatus.New, Ct)).Select(d => d.NativeId).ShouldBe(leftOut, ignoreOrder: true);
        writer.Attempts.ShouldBeLessThan(80, "it is looked for by halves");

        // The next report finds them again and writes nothing.
        writer.Batches.Clear();
        var again = await reconciler.ReconcileAsync(connection, report, options, Ct);
        again.Value.LeftOut!.Refused.ShouldBe(2);
        writer.Batches.ShouldBeEmpty();
    }

    [Fact]
    public async Task REG_U_104_Too_many_refused_devices_end_the_report()
    {
        var connection = ConnectionId.New();
        var writer = new WatchedWriter(_writer);
        var reconciler = PartsReconciler(writer);
        var options = new ReconcileOptions(true, Root.Id);
        await reconciler.ReconcileAsync(connection, PartReport([PartDevice("gone")]), options, Ct);
        writer.Attempts = 0;

        var devices = Enumerable.Range(0, 1_000).Select(i => PartDevice($"d-{i}") with { Type = i < 500 ? _partDoor : _partServer });
        var result = await reconciler.ReconcileAsync(connection, PartReport([.. devices]), options, Ct);

        result.Error.Code.Value.ShouldBe(RegistryErrors.ReconcileTooManyRefusedCode);
        result.Error.Args["count"].ShouldBe(InventoryPass.MaxRefused);
        var all = DevicesByNativeId();
        all.Count.ShouldBe(501);
        all["gone"].Orphaned.ShouldBeFalse();
        writer.Attempts.ShouldBeLessThan(200, "devices refused one after the other are not looked for by halves each time");
    }

    [Fact]
    public async Task REG_U_109_An_item_whose_record_alone_is_too_large_is_left_out_and_the_parts_after_it_are_large_again()
    {
        var connection = ConnectionId.New();
        var writer = new WatchedWriter(_writer)
        {
            Refusing = b => b.Changes.Any(c => c is RegistryChange.UpsertDevice { Device.NativeId: "d-100" }) ? RegistryErrors.BatchRecordTooLarge(1_000, 1_001) : null,
        };

        var result = await PartsReconciler(writer).ReconcileAsync(connection, PartReport([.. Enumerable.Range(0, 3_000).Select(i => PartDevice($"d-{i}"))]), new ReconcileOptions(true, Root.Id), Ct);

        result.IsSuccess.ShouldBeTrue(result.IsSuccess ? null : result.Error.Code.Value);
        var refused = result.Value.LeftOut!.First.Single();
        (refused.NativeId, refused.Reason.Code.Value).ShouldBe(("d-100", "registry.batch.too_large"));
        DevicesByNativeId().Count.ShouldBe(2_999);
        writer.Attempts.ShouldBeLessThan(60, "one item does not make every part after it small");
    }

    [Fact]
    public async Task REG_U_106_A_server_that_is_refused_is_left_out_with_its_devices()
    {
        var connection = ConnectionId.New();
        var report = new InventoryReport(
            [PartServerItem("srv-1"), PartServerItem("bad") with { Type = _partDoor }, PartServerItem("below") with { ParentNativeId = "bad" }],
            [PartDevice("a"), PartDevice("b") with { ServerNativeId = "bad" }, PartDevice("c") with { ServerNativeId = "below" }],
            IsComplete: true);

        var result = await PartsReconciler(_writer).ReconcileAsync(connection, report, new ReconcileOptions(true, Root.Id), Ct);

        result.IsSuccess.ShouldBeTrue(result.IsSuccess ? null : result.Error.Code.Value);
        (result.Value.LeftOut!.Refused, result.Value.LeftOut.Dependent).ShouldBe((1, 3));
        _reader.GetServersOfConnection(connection).Single().NativeId.ShouldBe("srv-1");
        DevicesByNativeId().Keys.ShouldBe(["a"]);
    }

    [Fact]
    public async Task REG_U_107_What_somebody_ignored_is_not_imported_automatically()
    {
        var connection = ConnectionId.New();
        var reconciler = PartsReconciler(_writer);
        var report = PartReport([PartDevice("a"), PartDevice("ignored"), PartDevice("child", "ignored")]);
        await reconciler.ReconcileAsync(connection, report, new ReconcileOptions(false, Root.Id), Ct);
        await reconciler.SetIgnoredAsync(connection, ["ignored"], true, Ct);

        var result = await reconciler.ReconcileAsync(connection, report, new ReconcileOptions(true, Root.Id), Ct);

        result.Value.Imported.ShouldBe(1);
        result.Value.LeftOut.ShouldBeNull("nothing was refused");
        DevicesByNativeId().Keys.ShouldBe(["a"]);
        var list = (await reconciler.GetDiscoveredAsync(connection, null, Ct)).ToDictionary(d => d.NativeId, d => d.Status);
        list["ignored"].ShouldBe(DiscoveredStatus.Ignored);
        list["child"].ShouldBe(DiscoveredStatus.New, "it would be without its parent for ever");

        await reconciler.SetIgnoredAsync(connection, ["ignored"], false, Ct);
        (await reconciler.ReconcileAsync(connection, report, new ReconcileOptions(true, Root.Id), Ct)).Value.Imported.ShouldBe(2);
        var all = DevicesByNativeId();
        all["child"].ParentId.ShouldBe(all["ignored"].Id);
    }

    [Fact]
    public async Task REG_U_108_A_link_of_an_unknown_kind_is_a_warning_and_the_others_are_written()
    {
        var connection = ConnectionId.New();
        var report = PartReport(
        [
            PartDevice("a") with { Links = [new InventoryLink("sideways", "b"), new InventoryLink("controls", "b"), new InventoryLink("7", "b")] },
            PartDevice("b") with { Links = [new InventoryLink("sideways", "a")] },
        ]);

        var result = await PartsReconciler(_writer).ReconcileAsync(connection, report, new ReconcileOptions(true, Root.Id), Ct);

        result.IsSuccess.ShouldBeTrue(result.IsSuccess ? null : result.Error.Code.Value);
        result.Value.Warnings.Select(w => (w.Code, w.NativeId, w.Args["kind"], w.Args["count"])).ShouldBe(
            [(RegistryErrors.ReconcileLinkKindUnknown, "a", "sideways", "2"), (RegistryErrors.ReconcileLinkKindUnknown, "a", "7", "1")], "once for each kind");
        var all = DevicesByNativeId();
        _reader.GetLinks(all["a"].Id, null, LinkDirection.Both).Single().Kind.ShouldBe(LinkKind.Controls);
    }

    [Fact]
    public async Task REG_U_105_What_is_left_out_is_logged_once_not_with_each_report()
    {
        var connection = ConnectionId.New();
        using var logs = new LogCollector();
        using var loggers = LoggerFactory.Create(b => b.AddProvider(logs));
        var reconciler = new InventoryReconciler(_reader, _writer, _types, _factory, _clock, loggers.CreateLogger<InventoryReconciler>());
        var options = new ReconcileOptions(true, Root.Id);
        InventoryDevice[] devices = [.. Enumerable.Range(0, 20).Select(i => PartDevice($"d-{i}") with { Type = i is 3 or 5 ? _partServer : _partDoor })];

        await reconciler.ReconcileAsync(connection, PartReport(devices), options, Ct);
        await reconciler.ReconcileAsync(connection, PartReport(devices), options, Ct);
        logs.WithEventId(1512).Count().ShouldBe(2);

        // One more: only that one. One that was accepted meanwhile and is refused again: told again.
        await reconciler.ReconcileAsync(connection, PartReport([.. devices, PartDevice("new") with { Type = _partServer }]), options, Ct);
        logs.WithEventId(1512).Count().ShouldBe(3);
        await reconciler.ReconcileAsync(connection, PartReport([PartDevice("d-3")]), options, Ct);
        await reconciler.ReconcileAsync(ConnectionId.New(), PartReport([PartDevice("d-3") with { Type = _partServer }]), options, Ct);
        logs.WithEventId(1512).Count().ShouldBe(4, "each connection has its own");

        // A value that the type does not allow: the line names it.
        var writer = new WatchedWriter(_writer)
        {
            Refusing = _ => CommonErrors.ValidationFailed([new FieldError("/changes/0/device/attributes/hysteresis", CommonErrorCodes.ValueOutOfRange, new Dictionary<string, object?> { ["min"] = 0 })]),
        };
        await new InventoryReconciler(_reader, writer, _types, _factory, _clock, loggers.CreateLogger<InventoryReconciler>())
            .ReconcileAsync(connection, PartReport([PartDevice("odd") with { VendorName = "Odd" }]), options, Ct);
        logs.WithEventId(1512).Last().RenderedMessage.ShouldContain("/device/attributes/hysteresis common.value.out_of_range min=0");
    }
}
