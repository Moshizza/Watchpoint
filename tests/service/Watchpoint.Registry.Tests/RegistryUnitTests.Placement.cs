using Microsoft.EntityFrameworkCore;
using Shouldly;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Registry.Contracts;
using Watchpoint.Registry.Internal.Storage;
using Xunit;

namespace Watchpoint.Registry.Tests;

/// <summary>After a batch the path and the depth of every location follow from its parents, whatever the order of the changes in it (#919).</summary>
public sealed partial class RegistryUnitTests
{
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task REG_U_121_Locations_that_pass_their_names_on_in_a_circle_keep_what_is_in_them(int count)
    {
        var buildings = Enumerable.Range(0, count).Select(i => Place($"Building {i}", Root.Id)).ToList();
        var floors = buildings.Select((b, i) => Place($"Floor of {i}", b.Id)).ToList();
        var rooms = floors.Select((f, i) => Place($"Room of {i}", f.Id)).ToList();
        (await ApplyAsync([.. buildings.Concat(floors).Concat(rooms).Select(l => new RegistryChange.UpsertLocation(l))])).IsSuccess.ShouldBeTrue();

        (await ApplyAsync([.. buildings.Select((b, i) => new RegistryChange.UpsertLocation(b with { Name = buildings[(i + 1) % count].Name }, 1))])).IsSuccess.ShouldBeTrue();

        for (var i = 0; i < count; i++)
        {
            _reader.GetLocation(rooms[i].Id).Value.Path.ShouldBe($"/Campus/Building {(i + 1) % count}/Floor of {i}/Room of {i}");
        }

        await PlacedByParentsAsync();
        _reader.GetLocationTree().Where(l => l.ParentId is not null).ShouldAllBe(l => l.Version == 2, "each changed once");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task REG_U_122_Moves_and_renames_in_one_batch_take_along_only_what_is_in_them(bool backwards)
    {
        // North/Hall/x and South/Hall/y: the halls change places, and so do the names of the buildings.
        var (north, south) = (Place("North", Root.Id), Place("South", Root.Id));
        var (hallNorth, hallSouth) = (Place("Hall", north.Id), Place("Hall", south.Id));
        var (x, y) = (Place("x", hallNorth.Id), Place("y", hallSouth.Id));
        (await ApplyAsync([.. new[] { north, south, hallNorth, hallSouth, x, y }.Select(l => new RegistryChange.UpsertLocation(l))])).IsSuccess.ShouldBeTrue();

        RegistryChange[] changes =
        [
            new RegistryChange.UpsertLocation(hallNorth with { ParentId = south.Id }, 1), new RegistryChange.UpsertLocation(hallSouth with { ParentId = north.Id }, 1),
            new RegistryChange.UpsertLocation(north with { Name = south.Name }, 1), new RegistryChange.UpsertLocation(south with { Name = north.Name }, 1),
        ];
        (await ApplyAsync(backwards ? [.. changes.Reverse()] : changes)).IsSuccess.ShouldBeTrue();

        // South is called North now and has the hall of x.
        (_reader.GetLocation(x.Id).Value.Path, _reader.GetLocation(y.Id).Value.Path).ShouldBe(("/Campus/North/Hall/x", "/Campus/South/Hall/y"));
        await PlacedByParentsAsync();
    }

    [Fact]
    public async Task REG_U_123_What_a_deleted_location_hands_over_takes_along_only_what_is_in_it()
    {
        // Old/A goes to New while New/A becomes B: two are called A below New for a moment.
        var (old, target) = (Place("Old", Root.Id), Place("New", Root.Id));
        var (moved, renamed) = (Place("A", old.Id), Place("A", target.Id));
        var (x, y) = (Place("x", moved.Id), Place("y", renamed.Id));
        (await ApplyAsync([.. new[] { old, target, moved, renamed, x, y }.Select(l => new RegistryChange.UpsertLocation(l))])).IsSuccess.ShouldBeTrue();

        (await ApplyAsync(new RegistryChange.DeleteLocation(old.Id, target.Id, 1), new RegistryChange.UpsertLocation(renamed with { Name = LocalizedName.Of("B") }, 1)))
            .IsSuccess.ShouldBeTrue();

        (_reader.GetLocation(x.Id).Value.Path, _reader.GetLocation(y.Id).Value.Path).ShouldBe(("/Campus/New/A/x", "/Campus/New/B/y"));
        await PlacedByParentsAsync();
    }

    [Fact]
    public async Task REG_U_124_A_location_changed_together_with_the_one_above_it_is_no_conflict()
    {
        var building = Place("Building", Root.Id);
        var room = Place("Room", building.Id);
        (await ApplyAsync(new RegistryChange.UpsertLocation(building), new RegistryChange.UpsertLocation(room))).IsSuccess.ShouldBeTrue();

        // Both were read at version 1; a name can hold a slash.
        (await ApplyAsync(new RegistryChange.UpsertLocation(building with { Name = LocalizedName.Of("House 1/2") }, 1),
            new RegistryChange.UpsertLocation(room with { Notes = "seen" }, 1))).IsSuccess.ShouldBeTrue();

        var after = _reader.GetLocation(room.Id).Value;
        (after.Path, after.Depth, after.Notes, after.Version).ShouldBe(("/Campus/House 1/2/Room", 2, "seen", 2L));
        await PlacedByParentsAsync();

        // The order of the two does not matter, and a version that is really old is still refused.
        (await ApplyAsync(new RegistryChange.UpsertLocation(room with { Notes = "again" }, 2), new RegistryChange.UpsertLocation(building, 2))).IsSuccess.ShouldBeTrue();
        _reader.GetLocation(room.Id).Value.Version.ShouldBe(3);
        (await ApplyAsync(new RegistryChange.UpsertLocation(building with { Name = LocalizedName.Of("Other") }, 3), new RegistryChange.UpsertLocation(room, 2)))
            .Error.Code.Value.ShouldBe("common.version.conflict");
        await PlacedByParentsAsync();
    }

    [Fact]
    public async Task REG_U_125_The_devices_of_a_location_are_those_below_it_not_those_with_a_similar_name()
    {
        var (house, beside) = (Place("House", Root.Id), Place("House/2", Root.Id));
        var floor = Place("Floor", house.Id);
        var server = ServerAt(Root.Id, "srv");
        var (inside, outside) = (Door("inside", server.Id) with { LocationId = floor.Id }, Door("outside", server.Id) with { LocationId = beside.Id });
        (await ApplyAsync(new RegistryChange.UpsertLocation(house), new RegistryChange.UpsertLocation(floor), new RegistryChange.UpsertLocation(beside),
            new RegistryChange.UpsertServer(server), new RegistryChange.UpsertDevice(inside), new RegistryChange.UpsertDevice(outside))).IsSuccess.ShouldBeTrue();

        IEnumerable<DeviceId> In(params LocationId[] locations) =>
            _reader.QueryDevices(new DeviceQuery(LocationsSubtree: locations), new Kernel.Paging.PageRequest(10)).Items.Select(d => d.Id);

        In(house.Id).ShouldBe([inside.Id]);
        In(beside.Id).ShouldBe([outside.Id]);
        In(Root.Id).ShouldBe([inside.Id, outside.Id], ignoreOrder: true);
        In(house.Id, floor.Id).ShouldBe([inside.Id]);
        In(LocationId.New()).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task REG_U_126_A_circle_and_a_missing_parent_that_only_the_batch_makes_are_refused(bool backwards)
    {
        var (a, b, room) = (Place("A", Root.Id), Place("B", Root.Id), Place("Room", Root.Id));
        (await ApplyAsync([.. new[] { a, b, room }.Select(l => new RegistryChange.UpsertLocation(l))])).IsSuccess.ShouldBeTrue();

        // Each of the two is allowed alone.
        RegistryChange[] circle = [new RegistryChange.UpsertLocation(a with { ParentId = b.Id }, 1), new RegistryChange.UpsertLocation(b with { ParentId = a.Id }, 1)];
        (await ApplyAsync(backwards ? [.. circle.Reverse()] : circle)).Error.Code.Value.ShouldBe("registry.location.cycle");

        // A parent must be there before what is put in it.
        var building = Place("Building", Root.Id);
        var early = await ApplyAsync(new RegistryChange.UpsertLocation(Place("Floor", building.Id)), new RegistryChange.UpsertLocation(building));
        (early.Error.Code.Value, early.Error.Args["id"]).ShouldBe(("registry.location.not_found", building.Id.Value.ToString()));

        // One that the batch deletes takes nothing in, and is not deleted once something is in it.
        RegistryChange[] gone = [new RegistryChange.DeleteLocation(b.Id, null, 1), new RegistryChange.UpsertLocation(room with { ParentId = b.Id }, 1)];
        (await ApplyAsync(backwards ? [.. gone.Reverse()] : gone)).Error.Code.Value.ShouldBe(backwards
            ? "registry.location.not_empty"
            : "registry.location.not_found");

        _reader.GetLocationTree().Where(l => l.ParentId is not null).ShouldAllBe(l => l.Version == 1 && l.Depth == 1);
        await PlacedByParentsAsync();
    }

    /// <summary>In memory and in the database: every path and depth is the one of the parent and the own name.</summary>
    private async Task PlacedByParentsAsync()
    {
        await using var db = new RegistryDbContext(_options, _info);
        var stored = await db.Locations.ToDictionaryAsync(l => l.Id, TestContext.Current.CancellationToken);
        stored.Count.ShouldBe(_reader.GetLocationTree().Count - 1, "the root of these tests is only in memory");
        foreach (var location in _reader.GetLocationTree())
        {
            var parent = location.ParentId is { } id ? _reader.GetLocation(id).Value : null;
            var expected = ((parent?.Path ?? "") + "/" + location.Name.Default, parent is null ? 0 : parent.Depth + 1);
            (location.Path, location.Depth).ShouldBe(expected);
            if (parent is null)
            {
                continue;
            }

            var row = stored[location.Id.Value];
            (row.Path, row.Depth, row.RowVersion).ShouldBe((location.Path, location.Depth, location.Version));
        }
    }
}
