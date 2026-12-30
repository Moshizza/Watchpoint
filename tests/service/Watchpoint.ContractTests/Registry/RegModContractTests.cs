using System.Text.Json;
using Shouldly;
using Watchpoint.ContractTests.Integrations;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Internal.Storage;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Registry.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.ContractTests.Registry;

/// <summary>REG ↔ MOD (integration matrix §2.3): the registry resolves and validates device types through the real model.</summary>
[Trait("layer", "C")]
[Trait("spec", "REG")]
public sealed class RegModContractTests(PostgresContainerFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task X_REG_MOD_C_001_Device_with_standard_type_or_package_type_registered_through_IRT_is_accepted()
    {
        await using var node = await StartAsync(nameof(X_REG_MOD_C_001_Device_with_standard_type_or_package_type_registered_through_IRT_is_accepted));
        var registry = node.Get<IRegistryReader>();
        var server = Builders.Server(registry.Root());
        await node.ApplyAsync(new RegistryChange.UpsertServer(server));

        // Not registered yet: MOD does not know the type, REG refuses the device.
        var early = await node.TryApplyAsync(new RegistryChange.UpsertDevice(Builders.Device(server.Id, registry.Root(), MeterPackage.SensorType)));
        early.IsSuccess.ShouldBeFalse();
        early.Error.Code.Value.ShouldStartWith("model.type.");

        await MeterPackage.InstallAsync(node, MeterPackage.Package("1.0.0", "1.0.0"));
        await WaitTypeAsync(node, MeterPackage.SensorType, "1.0.0");

        var door = Builders.Device(server.Id, registry.Root(), "ac.door");
        var sensor = Builders.Device(server.Id, registry.Root(), MeterPackage.SensorType);
        await node.ApplyAsync(new RegistryChange.UpsertDevice(door), new RegistryChange.UpsertDevice(sensor));
        registry.GetDevice(door.Id).Value.Type.ShouldBe(door.Type);
        registry.GetDevice(sensor.Id).Value.Type.ShouldBe(sensor.Type);

        // MOD's role check: a server type is no device type.
        var wrongRole = await node.TryApplyAsync(new RegistryChange.UpsertDevice(Builders.Device(server.Id, registry.Root(), "generic.server")));
        wrongRole.IsSuccess.ShouldBeFalse();
        wrongRole.Error.Code.Value.ShouldBe("registry.type.invalid_role");
    }

    [Fact]
    public async Task X_REG_MOD_C_002_Attribute_validation_errors_from_MOD_surface_with_REG_paths()
    {
        await using var node = await StartAsync(nameof(X_REG_MOD_C_002_Attribute_validation_errors_from_MOD_surface_with_REG_paths));
        var registry = node.Get<IRegistryReader>();
        var server = Builders.Server(registry.Root());
        await node.ApplyAsync(new RegistryChange.UpsertServer(server));

        // ac.door heldOpenAfter: at most PT1H (MOD validates, REG places the error at the change's path).
        var valid = Builders.Device(server.Id, registry.Root(), "ac.door", attributes: new Dictionary<string, WpValue> { ["heldOpenAfter"] = WpValue.Duration(TimeSpan.FromSeconds(60)) });
        var invalid = Builders.Device(server.Id, registry.Root(), "ac.door", attributes: new Dictionary<string, WpValue> { ["heldOpenAfter"] = WpValue.Duration(TimeSpan.FromHours(2)) });
        var refused = await node.TryApplyAsync(new RegistryChange.UpsertDevice(valid), new RegistryChange.UpsertDevice(invalid));
        refused.IsSuccess.ShouldBeFalse();
        refused.Error.FieldErrors.Select(f => f.Path).ShouldBe(["/changes/1/device/attributes/heldOpenAfter"]);
        refused.Error.FieldErrors[0].Code.Value.ShouldStartWith("model.value.");
        registry.GetDevice(valid.Id).IsSuccess.ShouldBeFalse("the batch is atomic");

        await node.ApplyAsync(new RegistryChange.UpsertDevice(valid));
        var patched = await node.TryApplyAsync(new RegistryChange.PatchDevice(valid.Id,
            new DevicePatch(AttributesMerge: new Dictionary<string, WpValue> { ["heldOpenAfter"] = WpValue.Duration(TimeSpan.FromHours(2)) })));
        patched.IsSuccess.ShouldBeFalse();
        patched.Error.FieldErrors.Select(f => f.Path).ShouldBe(["/changes/0/device/attributes/heldOpenAfter"]);
    }

    [Fact]
    public async Task X_REG_MOD_C_003_Type_minor_upgrade_by_reconcile_accepted_and_attributes_revalidated()
    {
        await using var node = await StartAsync(nameof(X_REG_MOD_C_003_Type_minor_upgrade_by_reconcile_accepted_and_attributes_revalidated));
        var registry = node.Get<IRegistryReader>();
        var reconciler = node.Get<IInventoryReconciler>();
        await MeterPackage.InstallAsync(node, MeterPackage.Package("1.0.0", "1.0.0"));
        await MeterPackage.InstallAsync(node, MeterPackage.Package("1.1.0", "1.1.0"));
        await WaitTypeAsync(node, MeterPackage.SensorType, "1.1.0");
        var connection = ConnectionId.New();
        await node.Get<IConnectionRepository>().InsertAsync(new Connection(connection, LocalizedName.Of("Stored"), PackageId.FromTrusted("vendor.none"), new SemVersion(1, 0, 0), "vendor.none.server",
            JsonDocument.Parse("{}").RootElement, new Dictionary<string, SecretId>(), registry.Root(), HostMode.InProcess, null, Enabled: false, AutoImport: false, TimeSpan.FromHours(1), null, 1), Ct);
        var options = new ReconcileOptions(AutoImportNew: true, registry.Root());

        InventoryReport Report(string sensorVersion, IReadOnlyDictionary<string, WpValue>? vendorAttributes = null) => new(
            [new InventoryServer("root", null, Builders.Type("generic.server"), "Meter", new Dictionary<string, WpValue>())],
            [new InventoryDevice("s-1", "root", null, Builders.Type(MeterPackage.SensorType, sensorVersion), "Sensor 1",
                vendorAttributes ?? new Dictionary<string, WpValue>(), new HashSet<CapabilityId>(), [])],
            true);

        var first = await reconciler.ReconcileAsync(connection, Report("1.0.0"), options, Ct);
        first.IsSuccess.ShouldBeTrue(first.IsSuccess ? null : first.Error.Code.Value);
        first.Value.Imported.ShouldBe(2); // the server and its device
        var server = registry.GetServersOfConnection(connection).Single();
        var device = registry.FindDeviceByNativeId(server.Id, "s-1").Value;
        device.Type.Version.ToString().ShouldBe("1.0.0");

        // Minor upgrade: accepted, the device now resolves the 1.1.0 definition in MOD.
        var upgraded = await reconciler.ReconcileAsync(connection, Report("1.1.0"), options, Ct);
        upgraded.IsSuccess.ShouldBeTrue(upgraded.IsSuccess ? null : upgraded.Error.Code.Value);
        upgraded.Value.Updated.ShouldBe(1);
        device = registry.FindDeviceByNativeId(server.Id, "s-1").Value;
        device.Type.Version.ToString().ShouldBe("1.1.0");
        node.Get<ITypeCatalog>().Get(device.Type).IsSuccess.ShouldBeTrue();

        // Attributes are revalidated against the type: an out-of-schema vendor value is refused, the device is left out and unchanged (REG §8, #872).
        var invalid = await reconciler.ReconcileAsync(connection, Report("1.1.0", new Dictionary<string, WpValue> { ["hysteresis"] = WpValue.Decimal(-1m) }), options, Ct);
        invalid.IsSuccess.ShouldBeTrue(invalid.IsSuccess ? null : invalid.Error.Code.Value);
        invalid.Value.Updated.ShouldBe(0);
        var refused = invalid.Value.LeftOut.ShouldNotBeNull("hysteresis has minimum 0 in generic.analog-input").First.ShouldHaveSingleItem();
        refused.NativeId.ShouldBe("s-1");
        refused.Reason.FieldErrors.ShouldContain(f => f.Path.EndsWith("/attributes/hysteresis", StringComparison.Ordinal));
        registry.FindDeviceByNativeId(server.Id, "s-1").Value.Attributes.ShouldNotContainKey("hysteresis");

        // A major change is not applied (REG §8 step 2): warning, type unchanged.
        var major = await reconciler.ReconcileAsync(connection, Report("2.0.0"), options, Ct);
        major.IsSuccess.ShouldBeTrue(major.IsSuccess ? null : major.Error.Code.Value);
        major.Value.Warnings.ShouldContain(w => w.Code == "registry.reconcile.type_major_change");
        registry.FindDeviceByNativeId(server.Id, "s-1").Value.Type.Version.ToString().ShouldBe("1.1.0");
    }

    [Fact]
    public async Task X_REG_MOD_C_004_Devices_on_a_removed_package_version_keep_resolving_their_type()
    {
        await using var node = await StartAsync(nameof(X_REG_MOD_C_004_Devices_on_a_removed_package_version_keep_resolving_their_type));
        var installed = await MeterPackage.InstallAsync(node, MeterPackage.Package("1.0.0", "1.0.0"));
        await WaitTypeAsync(node, MeterPackage.SensorType, "1.0.0");
        var root = node.Get<IRegistryReader>().Root();
        var server = Builders.Server(root);
        var sensor = Builders.Device(server.Id, root, MeterPackage.SensorType);
        await node.ApplyAsync(new RegistryChange.UpsertServer(server), new RegistryChange.UpsertDevice(sensor));

        // The version is removed (IRT §4.6): no connection uses it. Its types are not registered again at start (MOD §5.1 step 2) — MOD
        // resolves them from its persisted copy.
        (await node.Get<Watchpoint.Integrations.Internal.Packages.PackageCatalog>().RemoveAsync(installed.Id, installed.Version, UserId.New(), Ct))
            .IsSuccess.ShouldBeTrue();
        await node.StopForMaintenanceAsync(Ct);
        await node.StartAgainAsync(Ct);

        var registry = node.Get<IRegistryReader>();
        var device = registry.GetDevice(sensor.Id);
        device.IsSuccess.ShouldBeTrue("REG loads the device at start");
        var type = node.Get<ITypeCatalog>().Get(device.Value.Type);
        type.IsSuccess.ShouldBeTrue(type.IsSuccess ? null : type.Error.Code.Value);
        type.Value.Source.ShouldContain("removed");
        type.Value.Properties.Keys.Select(k => k.ToString()).ShouldContain("measurement.value");
        node.Get<Watchpoint.Integrations.Contracts.IPackageCatalog>().List()
            .Where(p => p.Id == MeterPackage.PackageId).Select(p => p.State)
            .ShouldAllBe(s => s == Watchpoint.Integrations.Contracts.PackageState.Removed);

        // The device keeps working: a patch is validated against the persisted type.
        await node.ApplyAsync(new RegistryChange.PatchDevice(sensor.Id, new DevicePatch(Name: LocalizedName.Of("Renamed"))));
    }


    private Task<ContractNode> StartAsync(string name) => ContractNode.StartAsync(postgres, name, Ct, new ContractNodeOptions { Seed = false });

    internal static Task WaitTypeAsync(ContractNode node, string id, string version) =>
        Eventually.UntilAsync(() => node.Get<ITypeCatalog>().Get(Builders.Type(id, version)).IsSuccess, TestTimeouts.Container,
            $"MOD has {id} {version}", ct: Ct);
}
