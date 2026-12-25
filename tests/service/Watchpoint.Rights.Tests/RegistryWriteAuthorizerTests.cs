using Shouldly;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Model.Documents;
using Watchpoint.Registry.Contracts;
using Watchpoint.Rights.Contracts;
using Watchpoint.Rights.Internal.Adapters;
using Xunit;

namespace Watchpoint.Rights.Tests;

/// <summary>Where somebody may write directly to the registry (spec RGT §6.2).</summary>
[Trait("layer", "U")]
[Trait("spec", "RGT")]
public sealed class RegistryWriteAuthorizerTests : IDisposable
{
    private readonly Harness _h = new();
    private readonly RegistryWriteAuthorizer _authorizer;

    public RegistryWriteAuthorizerTests() => _authorizer = new RegistryWriteAuthorizer(_h.Evaluator, _h.Registry, _h.Time);

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task RGT_U_126_A_direct_write_needs_a_grant_for_the_place_before_and_after()
    {
        var link = new DeviceLink(LinkId.New(), LinkKind.CameraViews, _h.CameraA, _h.DoorB, 1);
        _h.Registry.Links.Add(link);
        var user = await UserAsync(new GrantScope(LocationsSubtree: [_h.BuildingA]));
        var doorA = _h.Registry.GetDevice(_h.DoorA1).Value;
        var doorB = _h.Registry.GetDevice(_h.DoorB).Value;

        // In the own building.
        RegistryChange[] allowed =
        [
            new RegistryChange.PatchDevice(_h.DoorA1, new DevicePatch(Enabled: new Optional<bool>(false))),
            new RegistryChange.PatchDevice(_h.DoorA1, new DevicePatch(Location: new Optional<LocationId>(_h.BuildingA), TagsAdd: [_h.TagRear])),
            new RegistryChange.UpsertDevice(doorA with { Maintenance = true }),
            new RegistryChange.UpsertDevice(doorA with { Id = TestIds.Device(90) }),
            new RegistryChange.DeleteDevice(_h.DoorA1, false),
            new RegistryChange.UpsertLocation(Location(_h.BuildingA, _h.Root)),
            new RegistryChange.UpsertLocation(Location(LocationId.New(), _h.Floor1)),
            new RegistryChange.DeleteLocation(_h.Floor1, _h.BuildingA),
            new RegistryChange.UpsertLink(link with { Id = LinkId.New(), To = _h.DoorA1 }),
            new RegistryChange.UpsertServer(Server(TestIds.Server(9), _h.BuildingA)),
        ];
        allowed.ShouldAllBe(c => May(user, c));

        // Elsewhere, out of it, into it, and what has no place.
        RegistryChange[] refused =
        [
            new RegistryChange.PatchDevice(_h.DoorB, new DevicePatch(Enabled: new Optional<bool>(false))),
            new RegistryChange.PatchDevice(_h.DoorB, new DevicePatch(Location: new Optional<LocationId>(_h.BuildingA))),
            new RegistryChange.PatchDevice(_h.DoorA1, new DevicePatch(Location: new Optional<LocationId>(_h.BuildingB))),
            new RegistryChange.PatchDevice(TestIds.Device(90), new DevicePatch(Enabled: new Optional<bool>(false))),
            new RegistryChange.UpsertDevice(doorA with { LocationId = _h.BuildingB }),
            new RegistryChange.UpsertDevice(doorB with { LocationId = _h.BuildingA }),
            new RegistryChange.UpsertDevice(doorB with { Id = TestIds.Device(90) }),
            new RegistryChange.DeleteDevice(_h.DoorB, false),
            new RegistryChange.DeleteDevice(TestIds.Device(90), false),
            new RegistryChange.UpsertLocation(Location(_h.Floor1, _h.BuildingB)),
            new RegistryChange.UpsertLocation(Location(_h.Root, null)),
            new RegistryChange.UpsertLocation(Location(LocationId.New(), null)),
            new RegistryChange.DeleteLocation(_h.BuildingB),
            new RegistryChange.DeleteLocation(_h.Floor1, _h.BuildingB),
            new RegistryChange.UpsertLink(link with { Id = LinkId.New() }),
            new RegistryChange.UpsertLink(link with { To = _h.DoorA1 }),
            new RegistryChange.DeleteLink(link.Id),
            new RegistryChange.DeleteLink(LinkId.New()),
            new RegistryChange.UpsertServer(Server(_h.Server1, _h.BuildingA)),
            new RegistryChange.DeleteServer(_h.Server1, true),
            new RegistryChange.DeleteTag(_h.TagFront),
            new RegistryChange.UpdateSite(_h.Registry.Site),
            new RegistryChange.DeleteCustomField(CustomFieldId.New()),
        ];
        foreach (var change in refused)
        {
            May(user, change).ShouldBeFalse(change.ToString());
        }

        // One refused change refuses the batch; a site-wide grant and an administrator may do all of it.
        May(user, allowed[0], refused[0]).ShouldBeFalse();
        May(await UserAsync(GrantScope.All), [.. allowed, .. refused]).ShouldBeTrue();
        May(_h.NewUser(admin: true), [.. allowed, .. refused]).ShouldBeTrue();
        May(_h.NewUser(), allowed[0]).ShouldBeFalse();
        _authorizer.MayWriteAt(user, _h.Floor1).ShouldBeTrue();
        _authorizer.MayWriteAt(user, _h.BuildingB).ShouldBeFalse();
        _authorizer.MayWriteAt(user, null).ShouldBeFalse();
    }

    [Fact]
    public async Task RGT_U_127_What_goes_with_a_change_and_what_the_batch_creates_count_too()
    {
        var user = await UserAsync(new GrantScope(LocationsSubtree: [_h.BuildingA]));

        // A child in the other building goes with its parent.
        May(user, new RegistryChange.DeleteDevice(_h.DoorA1, true)).ShouldBeTrue();
        _h.Registry.Attach(_h.CameraA, _h.DoorA1);
        _h.Registry.Attach(_h.DoorB, _h.CameraA);
        May(user, new RegistryChange.DeleteDevice(_h.DoorA1, true)).ShouldBeFalse();

        // A location the batch creates is where its parent is, whatever the order; a loop is nowhere.
        LocationId wing = LocationId.New(), room = LocationId.New(), loop = LocationId.New();
        var device = _h.Registry.GetDevice(_h.DoorA1).Value with { Id = TestIds.Device(90), LocationId = room };
        May(user, new RegistryChange.UpsertDevice(device), new RegistryChange.UpsertLocation(Location(room, wing)), new RegistryChange.UpsertLocation(Location(wing, _h.BuildingA))).ShouldBeTrue();
        May(user, new RegistryChange.UpsertDevice(device), new RegistryChange.UpsertLocation(Location(room, wing)), new RegistryChange.UpsertLocation(Location(wing, _h.BuildingB))).ShouldBeFalse();
        May(user, new RegistryChange.UpsertLocation(Location(loop, loop))).ShouldBeFalse();

        // A grant for one device changes that device, and nothing by which it could leave the grant.
        var one = await UserAsync(new GrantScope(Devices: [_h.DoorA1]));
        var door = _h.Registry.GetDevice(_h.DoorA1).Value;
        May(one, new RegistryChange.PatchDevice(_h.DoorA1, new DevicePatch(Maintenance: new Optional<bool>(true)))).ShouldBeTrue();
        May(one, new RegistryChange.PatchDevice(_h.DoorA1, new DevicePatch(TagsRemove: [_h.TagFront]))).ShouldBeFalse();
        May(one, new RegistryChange.UpsertDevice(door with { ServerId = _h.Server2 })).ShouldBeFalse();
        May(one, new RegistryChange.UpsertDevice(door with { Id = TestIds.Device(90) })).ShouldBeFalse();
        May(one, new RegistryChange.UpsertLocation(Location(_h.Floor1, _h.BuildingA))).ShouldBeFalse();
    }

    private static Location Location(LocationId id, LocationId? parent) => new(id, parent, LocalizedName.Of("L"), LocationKind.Zone, "", 0, null, null, null, 0, 0);

    private static Server Server(ServerId id, LocationId at) => new(id, new TypeRef(TypeId.FromTrusted("srv.test"), new SemVersion(1, 0, 0)), ConnectionId.New(), null, "n", null,
        "v", at, [], new Dictionary<string, WpValue>(), true, false, 1);

    private bool May(UserId user, params RegistryChange[] changes) => _authorizer.MayApply(user, new RegistryChangeBatch(changes));

    private async Task<UserId> UserAsync(GrantScope scope)
    {
        var user = _h.NewUser();
        await _h.Give(user, Harness.Grant(user, RegistryEndpoints.EditPermission, scope));
        return user;
    }
}
