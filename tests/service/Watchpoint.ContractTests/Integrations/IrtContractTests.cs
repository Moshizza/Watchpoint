using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Internal.Context;
using Watchpoint.Integrations.Testing;
using Watchpoint.Kernel.Paging;
using Watchpoint.Kernel.Ids;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Secrets.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.ContractTests.Integrations;

/// <summary>IRT ↔ SEC, MOD, REG (integration matrix §2.8), with an in-process probe connector.</summary>
[Trait("layer", "C")]
[Trait("spec", "IRT")]
public sealed class IrtContractTests(PostgresContainerFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task X_IRT_SEC_C_001_Connection_secrets_are_owned_by_their_connection()
    {
        await using var node = await StartAsync(nameof(X_IRT_SEC_C_001_Connection_secrets_are_owned_by_their_connection));
        var (a, contextA) = await ProbePackage.ConnectAsync(node, ProbePackage.Inventory(0), password: "password-of-a");
        var (b, contextB) = await ProbePackage.ConnectAsync(node, ProbePackage.Inventory(0), install: false, password: "password-of-b");
        var manager = node.Get<IConnectionManager>();
        var vault = node.Get<ISecretVault>();
        var secretA = manager.Get(a).Value.Secrets["password"];

        // Stored with owner (Integrations, connectionId).
        var metadata = (await vault.GetMetadataAsync(secretA, Ct)).Value;
        metadata.Owner.ShouldBe(new SecretOwner("Integrations", a.Value));

        // Each connector reads its own secret through its context.
        Text(await contextA.Secrets.GetAsync("password", Ct)).ShouldBe("password-of-a");
        Text(await contextB.Secrets.GetAsync("password", Ct)).ShouldBe("password-of-b");

        // B's context, even handed A's secret id, cannot read it: the vault checks the owner.
        var forged = new SecretAccessor(b, new Dictionary<string, SecretId> { ["password"] = secretA }, vault,
            new Watchpoint.Integrations.Loading.SecretRedaction(["password"]), NullLogger.Instance);
        (await forged.GetAsync("password", Ct)).ShouldBeNull();
        (await vault.ReadAsync(secretA, SecretAccessor.OwnerOf(b), SecretAccessor.Purpose, Ct)).IsSuccess.ShouldBeFalse();
    }

    [Fact]
    public async Task X_IRT_MOD_C_001_Activation_registers_types_and_an_invalid_package_registers_nothing()
    {
        await using var node = await StartAsync(nameof(X_IRT_MOD_C_001_Activation_registers_types_and_an_invalid_package_registers_nothing));
        var types = node.Get<ITypeCatalog>();

        var meter = await MeterPackage.InstallAsync(node, MeterPackage.Package("1.0.0", "1.0.0"));
        meter.State.ShouldBe(PackageState.Active);
        await Eventually.UntilAsync(() => types.Get(Builders.Type(MeterPackage.SensorType)).IsSuccess && types.Get(Builders.Type("vendor.meter.server")).IsSuccess,
            TestTimeouts.Container, "the active package's types are registered", ct: Ct);

        // One invalid type (unknown base type) invalidates the package: none of its types is registered, the valid one included.
        var broken = new TestPackage("vendor.broken").WithConnector()
            .WithFile("types/vendor.broken.sensor.json", MeterPackage.SensorDocument("1.0.0")
                .Replace(MeterPackage.SensorType, "vendor.broken.sensor", StringComparison.Ordinal)
                .Replace("generic.analog-input", "vendor.nowhere", StringComparison.Ordinal))
            .WithManifest(m => m["types"]!.AsArray().Add((System.Text.Json.Nodes.JsonNode)"types/vendor.broken.sensor.json"));
        var installed = await MeterPackage.TryInstallAsync(node, broken);
        var info = installed.IsSuccess ? installed.Value : node.Get<IPackageCatalog>().Get(PackageId.FromTrusted("vendor.broken"), MeterPackage.Version("1.0.0")).Value;
        info.State.ShouldBe(PackageState.Invalid);
        info.Problems.ShouldNotBeEmpty();
        await Task.Delay(TimeSpan.FromMilliseconds(500), TimeProvider.System, Ct);
        types.Get(Builders.Type("vendor.broken.sensor")).IsSuccess.ShouldBeFalse();
        types.Get(Builders.Type("vendor.broken.server")).IsSuccess.ShouldBeFalse();
    }

    [Fact]
    public async Task X_IRT_MOD_C_002_Two_package_versions_register_two_type_versions_and_devices_stay_pinned()
    {
        await using var node = await StartAsync(nameof(X_IRT_MOD_C_002_Two_package_versions_register_two_type_versions_and_devices_stay_pinned));
        var types = node.Get<ITypeCatalog>();
        await MeterPackage.InstallAsync(node, MeterPackage.Package("1.0.0", "1.0.0"));
        await Eventually.UntilAsync(() => types.Get(Builders.Type(MeterPackage.SensorType, "1.0.0")).IsSuccess, TestTimeouts.Container, "1.0.0 registered", ct: Ct);
        var root = node.Get<IRegistryReader>().Root();
        var server = Builders.Server(root);
        var old = Builders.Device(server.Id, root, MeterPackage.SensorType, "old", typeVersion: "1.0.0");
        await node.ApplyAsync(new RegistryChange.UpsertServer(server), new RegistryChange.UpsertDevice(old));

        await MeterPackage.InstallAsync(node, MeterPackage.Package("2.0.0", "2.0.0"));
        await Eventually.UntilAsync(() => types.Get(Builders.Type(MeterPackage.SensorType, "2.0.0")).IsSuccess, TestTimeouts.Container, "2.0.0 registered", ct: Ct);
        types.Get(Builders.Type(MeterPackage.SensorType, "1.0.0")).IsSuccess.ShouldBeTrue("both versions stay registered");
        var current = Builders.Device(server.Id, root, MeterPackage.SensorType, "new", typeVersion: "2.0.0");
        await node.ApplyAsync(new RegistryChange.UpsertDevice(current));

        var registry = node.Get<IRegistryReader>();
        registry.GetDevice(old.Id).Value.Type.ShouldBe(Builders.Type(MeterPackage.SensorType, "1.0.0"));
        registry.GetDevice(current.Id).Value.Type.ShouldBe(Builders.Type(MeterPackage.SensorType, "2.0.0"));
        types.Get(registry.GetDevice(old.Id).Value.Type).Value.Ref.ShouldBe(Builders.Type(MeterPackage.SensorType, "1.0.0"));
        types.Get(registry.GetDevice(current.Id).Value.Type).Value.Ref.ShouldBe(Builders.Type(MeterPackage.SensorType, "2.0.0"));
    }

    [Fact]
    public async Task X_IRT_REG_C_001_Describe_and_reconcile_creates_devices_with_the_integration_origin_once()
    {
        await using var node = await StartAsync(nameof(X_IRT_REG_C_001_Describe_and_reconcile_creates_devices_with_the_integration_origin_once));
        var (connection, _) = await ProbePackage.ConnectAsync(node, ProbePackage.Inventory(3));
        var manager = node.Get<IConnectionManager>();
        var registry = node.Get<IRegistryReader>();

        var first = await manager.DescribeAndReconcileAsync(connection, Ct);
        first.IsSuccess.ShouldBeTrue(first.IsSuccess ? null : $"{first.Error.Code.Value} {first.Error.DeveloperDetail} {node.Problems()}");
        var server = registry.GetServersOfConnection(connection).ShouldHaveSingleItem($"{first.Value} {node.Problems()}");
        var devices = Enumerable.Range(0, 3).Select(i => registry.FindDeviceByNativeId(server.Id, "door-" + i)).ToList();
        devices.ShouldAllBe(d => d.IsSuccess);

        var origin = $"integration:{connection.Value}";
        var changes = await RegistryChangesAsync(node);
        var created = changes.Where(c => c.Body.Context.Reason == origin).SelectMany(c => c.Body.Changes).Select(c => c.Id).ToHashSet();
        devices.ShouldAllBe(d => created.Contains(d.Value.Id.Value), "the devices were created by a batch with the integration origin");

        // A second describe changes nothing: no new device, no new registry revision.
        var revisions = changes.Count;
        var second = await manager.DescribeAndReconcileAsync(connection, Ct);
        second.IsSuccess.ShouldBeTrue();
        second.Value.Imported.ShouldBe(0);
        second.Value.Updated.ShouldBe(0);
        second.Value.NewDiscovered.ShouldBe(0);
        registry.QueryDevices(new DeviceQuery(Servers: [server.Id]), new PageRequest(100)).Items.Count.ShouldBe(3);
        (await RegistryChangesAsync(node)).Count.ShouldBe(revisions);
    }

    [Fact]
    public async Task X_IRT_REG_C_002_Device_map_changes_reach_the_running_connector_without_restart()
    {
        await using var node = await StartAsync(nameof(X_IRT_REG_C_002_Device_map_changes_reach_the_running_connector_without_restart));
        var (connection, context) = await ProbePackage.ConnectAsync(node, ProbePackage.Inventory(2));
        var manager = node.Get<IConnectionManager>();
        await manager.DescribeAndReconcileAsync(connection, Ct);
        await Eventually.UntilAsync(() => context.Devices.All.Count == 2, TestTimeouts.Container, "the imported devices in the map", ct: Ct);

        var added = new System.Collections.Concurrent.ConcurrentBag<string>();
        var removed = new System.Collections.Concurrent.ConcurrentBag<string>();
        context.Devices.Changed += (_, e) =>
        {
            foreach (var handle in e.Added)
            {
                added.Add(handle.Key.NativeId);
            }

            foreach (var key in e.Removed)
            {
                removed.Add(key.NativeId);
            }
        };

        // Import: a third door appears in the inventory.
        ProbePackage.SetInventory(connection, ProbePackage.Inventory(3));
        await manager.DescribeAndReconcileAsync(connection, Ct);
        await Eventually.UntilAsync(() => context.Devices.TryGet(ProbePackage.Door(2), out _), TestTimeouts.Container, "the imported door in the map", ct: Ct);

        // Disable: the device leaves the map.
        var registry = node.Get<IRegistryReader>();
        var server = registry.GetServersOfConnection(connection).Single();
        var door0 = registry.FindDeviceByNativeId(server.Id, "door-0").Value;
        await node.ApplyAsync(new RegistryChange.UpsertDevice(door0 with { Enabled = false }, door0.Version));
        await Eventually.UntilAsync(() => !context.Devices.TryGet(ProbePackage.Door(0), out _), TestTimeouts.Container, "the disabled door left the map", ct: Ct);

        await Eventually.UntilAsync(() => added.Contains("door-2") && removed.Contains("door-0"), TestTimeouts.Container,
            "the connector was told about the import and the disabled device", ct: Ct);
        (await ProbePackage.ContextAsync(connection, 1)).ShouldBeSameAs(context, "the connector was not restarted");
    }

    private Task<ContractNode> StartAsync(string name) =>
        ContractNode.StartAsync(postgres, name, Ct, new ContractNodeOptions { Seed = false });

    private static string? Text(Watchpoint.Integration.Abstractions.Context.ConnectorSecret? secret) => secret?.UseAsString(s => s);

    private static Task<List<(LogRecord Record, RegistryChangedBody Body)>> RegistryChangesAsync(ContractNode node) =>
        Registry.RegPipContractTests.WaitForRevisionAsync(node, node.Get<IRegistryReader>().Revision);
}
