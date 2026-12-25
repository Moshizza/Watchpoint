using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Host.Modules;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Integrations.Testing;
using Watchpoint.IntegrationTests.Integrations;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Registry.Contracts;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.IntegrationTests.Cluster;

/// <summary>What the placement learns from the real integrations and registry (spec CLU §9).</summary>
[Trait("layer", "I")]
[Trait("spec", "CLU")]

public sealed class PlacementSourceTests(PostgresContainerFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CLU_I_023_The_placement_knows_the_devices_and_the_platforms_of_a_connection()
    {
        await using var node = await ConnectionNode.StartAsync(postgres, "clu-i023", new NodeOptions([], new Dictionary<string, string?>(), _ => { }), Ct);
        var source = new PlacementSource(node.Services);
        source.LinkedHosts.ShouldBeEmpty();
        source.Find(ConnectionId.New()).ShouldBeNull();
        var connection = (await node.Connections.CreateAsync(new NewConnection(
            LocalizedName.Of("Simulator"), PackageId.FromTrusted(SimulatorPackage.Id), null, "sim.server",
            JsonSerializer.SerializeToElement(new { profile = "office", doors = 2, areas = 1, zonesPerArea = 1, seed = 3, commandLatency = "PT0S" }),
            new Dictionary<string, string>(), node.Root, AutoImport: false, StartNow: false), new ChangeContext(null, "test"), Ct)).Value;

        var empty = source.Find(connection)!;
        (empty.Devices, empty.RemoteHost).ShouldBe((0, null));
        empty.Platforms.ShouldNotBeNull().ShouldContain("linux-x64");

        // Devices of this connection count, those of another do not, and a change is seen.
        ServerId mine = ServerId.New(), other = ServerId.New();
        await ApplyAsync(node, new RegistryChange.UpsertServer(Server(mine, connection, node.Root)), new RegistryChange.UpsertServer(Server(other, ConnectionId.New(), node.Root)),
            new RegistryChange.UpsertDevice(Door(mine, "d1", node.Root)), new RegistryChange.UpsertDevice(Door(mine, "d2", node.Root)), new RegistryChange.UpsertDevice(Door(other, "d1", node.Root)));
        source.Find(connection)!.Devices.ShouldBe(2);
        await ApplyAsync(node, new RegistryChange.UpsertDevice(Door(mine, "d3", node.Root)));
        source.Find(connection)!.Devices.ShouldBe(3);
    }

    private static async Task ApplyAsync(ConnectionNode node, params RegistryChange[] changes) =>
        (await node.Services.GetRequiredService<IRegistryWriter>().ApplyAsync(new RegistryChangeBatch(changes), new ChangeContext(null, "test"), Ct)).IsSuccess.ShouldBeTrue();

    private static TypeRef Type(string id) => new(TypeId.FromTrusted(id), SemVersion.Parse("1.0.0").Value);

    private static Server Server(ServerId id, ConnectionId connection, LocationId at) =>
        new(id, Type("generic.server"), connection, null, "srv", null, "Server", at, [], new Dictionary<string, WpValue>(), true, false, 0);

    private static Device Door(ServerId server, string native, LocationId at) => new(DeviceId.New(), Type("ac.door"), server, null, native, null, native, at, [], new Dictionary<string, WpValue>(),
        new Dictionary<CustomFieldId, WpValue>(), new HashSet<CapabilityId>(), null, true, false, false, default, 0);
}
