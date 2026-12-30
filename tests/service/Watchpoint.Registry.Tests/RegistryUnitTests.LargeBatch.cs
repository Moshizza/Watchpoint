using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Registry.Contracts;
using Watchpoint.Registry.Internal;
using Watchpoint.Registry.Internal.Storage;
using Xunit;

namespace Watchpoint.Registry.Tests;

/// <summary>A large batch holds the registry only for a few seconds (#901).</summary>
public sealed partial class RegistryUnitTests
{
    [Theory]
    [InlineData("location")]
    [InlineData("tag")]
    [InlineData("server")]
    public async Task REG_U_116_The_questions_to_the_database_do_not_grow_with_the_batch(string kind)
    {
        var family = new TagFamily(TagFamilyId.New(), "zones", LocalizedName.Of("Zones"), null, TagCardinality.ZeroOrMore, 0);
        (await ApplyAsync(new RegistryChange.UpsertTagFamily(family))).IsSuccess.ShouldBeTrue();
        var counter = new Counter();
        var options = new DbContextOptionsBuilder<RegistryDbContext>(_options).AddInterceptors(counter, counter.Saves).Options;
        using var writer = new RegistryWriter(new TestDbContextFactory(options, _info), _types, _values, _outbox, _clock, NullLogger<RegistryWriter>.Instance,
            s => _snapshot = s, () => _snapshot, _enrichmentCache, _feed);
        var small = await AskedAsync(3);
        var large = await AskedAsync(60);

        large.ShouldBe(small);

        async Task<(int Created, int CreatedSaves, int Updated, int UpdatedSaves)> AskedAsync(int count)
        {
            var changes = Enumerable.Range(0, count).Select(i => Change($"n{count}x{i}")).ToList();
            var created = await CountAsync(changes);
            var updated = await CountAsync(changes);
            return (created.Reads, created.Saves, updated.Reads, updated.Saves);
        }

        async Task<(int Reads, int Saves)> CountAsync(List<RegistryChange> changes)
        {
            (counter.Reads, counter.Saves.Count) = (0, 0);
            (await writer.ApplyAsync(new RegistryChangeBatch(changes), _context, TestContext.Current.CancellationToken)).IsSuccess.ShouldBeTrue();
            return (counter.Reads, counter.Saves.Count);
        }

        RegistryChange Change(string name) => kind switch
        {
            "location" => new RegistryChange.UpsertLocation(Place(name, Root.Id)),
            "tag" => new RegistryChange.UpsertTag(new Tag(TagId.New(), family.Id, name, LocalizedName.Of(name), null, 0)),
            _ => new RegistryChange.UpsertServer(ServerAt(Root.Id, name)),
        };
    }

    [Fact]
    public async Task REG_U_117_Deletions_see_what_the_batch_changed_before_them()
    {
        var server = ServerAt(Root.Id, "srv");
        var (parent, child, other) = (Door("parent", server.Id), Door("child", server.Id), Door("other", server.Id));
        child = child with { ParentId = parent.Id };
        var (building, room) = (Place("Building", Root.Id), Place("Room", default));
        room = room with { ParentId = building.Id };
        var link = new DeviceLink(LinkId.New(), LinkKind.PartOf, other.Id, child.Id, 0);
        parent = parent with { LocationId = room.Id };
        (await ApplyAsync(new RegistryChange.UpsertLocation(building), new RegistryChange.UpsertLocation(room), new RegistryChange.UpsertServer(server),
            new RegistryChange.UpsertDevice(parent), new RegistryChange.UpsertDevice(child with { LocationId = room.Id }),
            new RegistryChange.UpsertDevice(other with { LocationId = Root.Id }), new RegistryChange.UpsertLink(link))).IsSuccess.ShouldBeTrue();

        // What was looked up for a deletion is not good any more after another change.
        var late = Door("late", server.Id) with { ParentId = parent.Id, LocationId = Root.Id };
        (await ApplyAsync(new RegistryChange.DeleteDevice(child.Id, false), new RegistryChange.UpsertDevice(late), new RegistryChange.DeleteDevice(parent.Id, false)))
            .Error.Code.Value.ShouldBe("registry.device.has_children");
        (await ApplyAsync(new RegistryChange.DeleteDevice(child.Id, false), new RegistryChange.DeleteDevice(parent.Id, false), new RegistryChange.DeleteLocation(room.Id, null, null),
            new RegistryChange.UpsertLocation(Place("Late room", building.Id)), new RegistryChange.DeleteLocation(building.Id, null, null)))
            .Error.Code.Value.ShouldBe("registry.location.not_empty");
        (await ApplyAsync(new RegistryChange.DeleteDevice(child.Id, false), new RegistryChange.DeleteLocation(room.Id, null, null)))
            .Error.Code.Value.ShouldBe("registry.location.not_empty", "the parent is still in it");
        _reader.GetLink(link.Id).IsSuccess.ShouldBeTrue("nothing of a refused batch stays");

        // Moved away by the batch itself: nothing is under the parent or in the room any more. Moved there: it is in the way.
        var hall = Place("Hall", Root.Id);
        (await ApplyAsync(new RegistryChange.DeleteDevice(other.Id, false), new RegistryChange.UpsertLocation(hall), new RegistryChange.UpsertDevice(_reader.GetDevice(child.Id).Value with { ParentId = null, LocationId = hall.Id }),
            new RegistryChange.DeleteDevice(parent.Id, false), new RegistryChange.DeleteLocation(room.Id, null, null), new RegistryChange.DeleteLocation(hall.Id, null, null)))
            .Error.Args["objects"].ShouldBe(1, "only the hall is not empty: the child is there now");

        // The link of a deleted device is gone for the next change already.
        (await ApplyAsync(new RegistryChange.DeleteDevice(child.Id, false), new RegistryChange.DeleteLink(link.Id))).Error.Code.Value.ShouldBe("registry.link.not_found");

        (await ApplyAsync(new RegistryChange.DeleteDevice(parent.Id, true), new RegistryChange.DeleteLocation(room.Id, null, null), new RegistryChange.DeleteLocation(building.Id, null, null)))
            .IsSuccess.ShouldBeTrue();
        _reader.QueryDevices(new DeviceQuery(), new Kernel.Paging.PageRequest(10)).Items.Select(d => d.Id).ShouldBe([other.Id]);
        _reader.GetLink(link.Id).IsSuccess.ShouldBeFalse();
        _reader.GetLocationTree().Select(l => l.Id).ShouldBe([Root.Id]);
        await using var db = new RegistryDbContext(_options, _info);
        ((await db.Devices.CountAsync(TestContext.Current.CancellationToken)), await db.DeviceLinks.CountAsync(TestContext.Current.CancellationToken),
            await db.Locations.CountAsync(l => l.ParentId != null, TestContext.Current.CancellationToken)).ShouldBe((1, 0, 0));
    }

    [Fact]
    public async Task REG_U_118_A_location_that_gets_its_first_one_in_a_batch_takes_it_along()
    {
        var (first, second) = (Place("First", Root.Id), Place("Second", Root.Id));
        (await ApplyAsync(new RegistryChange.UpsertLocation(first), new RegistryChange.UpsertLocation(second))).IsSuccess.ShouldBeTrue();
        var room = Place("Room", second.Id);

        // The first rename looks up who has others in it; the second location has one only since then.
        (await ApplyAsync(new RegistryChange.UpsertLocation(first with { Name = LocalizedName.Of("One") }), new RegistryChange.UpsertLocation(room),
            new RegistryChange.UpsertLocation(second with { Name = LocalizedName.Of("Two") }))).IsSuccess.ShouldBeTrue();

        _reader.GetLocation(room.Id).Value.Path.ShouldBe("/Campus/Two/Room");
        await using var db = new RegistryDbContext(_options, _info);
        (await db.Locations.SingleAsync(l => l.Id == room.Id.Value, TestContext.Current.CancellationToken)).Path.ShouldBe("/Campus/Two/Room");
    }

    private static Location Place(string name, LocationId parent) =>
        new(LocationId.New(), parent, LocalizedName.Of(name), LocationKind.Room, "", 0, null, null, null, 0, 0);

    private static Server ServerAt(LocationId location, string nativeId) =>
        new(ServerId.New(), _partServer, ConnectionId.New(), null, nativeId, null, nativeId, location, [], new Dictionary<string, WpValue>(), true, false, 0);

    /// <summary>Counts the commands that read, and the saves.</summary>
    private sealed class Counter : DbCommandInterceptor
    {
        public int Reads { get; set; }

        public SaveCounter Saves { get; } = new();

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Reads += command.CommandText.TrimStart().StartsWith("SELECT", StringComparison.Ordinal) ? 1 : 0;
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class SaveCounter : SaveChangesInterceptor
    {
        public int Count { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Count++;
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }
}
