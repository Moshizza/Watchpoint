using Shouldly;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Registry.Contracts;
using Watchpoint.State.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;

namespace Watchpoint.ContractTests.State;

/// <summary>STA ↔ REG (integration matrix §2.7): the state follows the registry's changes.</summary>
[Trait("layer", "C")]
[Trait("spec", "STA")]
public sealed class StaRegContractTests(PostgresContainerFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>STA reacts within 1 s (CI ceiling: the container timeout, the machine is shared).</summary>
    private static TimeSpan Within => TimingLimits.For(TimeSpan.FromSeconds(1), TestTimeouts.Container);

    [Fact]
    public async Task X_STA_REG_C_001_Device_lifecycle_in_registry_moves_state_and_aggregates()
    {
        await using var node = await ContractNode.StartAsync(postgres, nameof(X_STA_REG_C_001_Device_lifecycle_in_registry_moves_state_and_aggregates), Ct,
            new ContractNodeOptions { Seed = false });
        var registry = node.Get<IRegistryReader>();
        var states = node.Get<IStateReader>();
        var aggregates = node.Get<IAggregateReader>();
        await node.ApplyAsync(new RegistryChange.UpdateSite(registry.Site with { Name = LocalizedName.Of("Contract"), DefaultTimezone = "UTC" }),
            new RegistryChange.UpsertLocation(new Location(LocationId.New(), null, LocalizedName.Of("Root"), LocationKind.Site, string.Empty, 0, null, null, null, 0, 0)));
        var root = registry.Root();
        var a = Builders.Location(root, "A");
        var b = Builders.Location(root, "B");
        var family = new TagFamily(TagFamilyId.New(), "zone", LocalizedName.Of("Zone"), null, TagCardinality.ZeroOrMore, 0);
        var red = new Tag(TagId.New(), family.Id, "red", LocalizedName.Of("Red"), null, 0);
        var blue = new Tag(TagId.New(), family.Id, "blue", LocalizedName.Of("Blue"), null, 0);
        var server = Builders.Server(root);
        await node.ApplyAsync(new RegistryChange.UpsertLocation(a), new RegistryChange.UpsertLocation(b), new RegistryChange.UpsertTagFamily(family),
            new RegistryChange.UpsertTag(red), new RegistryChange.UpsertTag(blue), new RegistryChange.UpsertServer(server));

        int Count(AggregateScopeKind kind, Guid id) => aggregates.Get(new AggregateScope(kind, id)).Total;

        // Created: initialised (unknown until it reports), counted where it is.
        var device = Builders.Device(server.Id, a.Id, tags: [red.Id]);
        await node.ApplyAsync(new RegistryChange.UpsertDevice(device));
        await Eventually.UntilAsync(() => states.Get(device.Id.Value).IsSuccess && Count(AggregateScopeKind.Location, a.Id.Value) == 1
            && Count(AggregateScopeKind.Tag, red.Id.Value) == 1, Within, "the created device is initialised and counted", ct: Ct);
        states.Get(device.Id.Value).Value.Kind.ShouldBe(EntityKind.Device);
        states.Get(device.Id.Value).Value.Type.ShouldBe(device.Type);

        // Moved: leaves A, counted in B; the root counts it all along (with the server: STA §6.4 counts every entity).
        await node.ApplyAsync(new RegistryChange.PatchDevice(device.Id, new DevicePatch(Location: b.Id)));
        await Eventually.UntilAsync(() => Count(AggregateScopeKind.Location, a.Id.Value) == 0 && Count(AggregateScopeKind.Location, b.Id.Value) == 1,
            Within, "the moved device is counted in its new location", ct: Ct);
        Count(AggregateScopeKind.Location, root.Value).ShouldBe(2);

        // Re-tagged: leaves red, counted in blue.
        await node.ApplyAsync(new RegistryChange.PatchDevice(device.Id, new DevicePatch(TagsSet: new Optional<IReadOnlyList<TagId>>([blue.Id]))));
        await Eventually.UntilAsync(() => Count(AggregateScopeKind.Tag, red.Id.Value) == 0 && Count(AggregateScopeKind.Tag, blue.Id.Value) == 1,
            Within, "the re-tagged device is counted in its new tag", ct: Ct);

        // Deleted: no state, counted nowhere (the site still counts the server).
        await node.ApplyAsync(new RegistryChange.DeleteDevice(device.Id, DeleteChildren: true));
        await Eventually.UntilAsync(() => !states.Get(device.Id.Value).IsSuccess && Count(AggregateScopeKind.Location, b.Id.Value) == 0
            && Count(AggregateScopeKind.Tag, blue.Id.Value) == 0 && Count(AggregateScopeKind.Site, registry.Site.Id.Value) == 1,
            Within, "the deleted device has no state and is counted nowhere", ct: Ct);
    }
}
