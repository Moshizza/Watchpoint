using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Registry.Contracts;
using Watchpoint.Registry.Internal;
using Xunit;

namespace Watchpoint.Registry.Tests;

/// <summary>What a node writes down for the others, and what it reads of theirs (spec REG §6 step 0, §7.1; T9.02n).</summary>
public sealed partial class RegistryUnitTests
{
    [Fact]
    public async Task REG_U_083_The_journal_names_what_followed_from_a_change_and_says_everything_above_its_limit()
    {
        var (hall, desk) = (LocationId.New(), LocationId.New());
        Location Below(LocationId id, LocationId parent, string name) =>
            new(id, parent, new LocalizedName(name, new Dictionary<string, string>()), LocationKind.Room, "", 0, null, null, null, 0, 0);

        // The root of these tests is only in memory; the others are rows.
        (await _writer.ApplyAsync(new RegistryChangeBatch([new RegistryChange.UpsertLocation(Root), new RegistryChange.UpsertLocation(Below(hall, Root.Id, "Hall"))]), _context, Ct))
            .IsSuccess.ShouldBeTrue();
        (await _writer.ApplyAsync(new RegistryChangeBatch([new RegistryChange.UpsertLocation(Below(desk, hall, "Desk"))]), _context, Ct)).IsSuccess.ShouldBeTrue();
        (await _writer.ApplyAsync(new RegistryChangeBatch([new RegistryChange.UpsertLocation(_reader.GetLocation(hall).Value with
        {
            Name = new LocalizedName("Entrance", new Dictionary<string, string>()),
        })]), _context, Ct)).IsSuccess.ShouldBeTrue();

        await using var db = _factory.CreateDbContext();
        var third = await db.Outbox.AsNoTracking().SingleAsync(o => o.Revision == 3, Ct);
        third.Changes.ShouldNotContain(desk.Value.ToString());
        third.Touched!.ShouldContain(hall.Value.ToString());
        third.Touched!.ShouldContain(desk.Value.ToString());

        (await RegistryOutbox.ReadTouchedAsync(db, 1, 3, Ct))!.Locations.ShouldBe([desk.Value, hall.Value], ignoreOrder: true);
        (await RegistryOutbox.ReadTouchedAsync(db, 1, 4, Ct)).ShouldBeNull();

        static RegistryTouched Many(int count) => new() { Devices = [.. Enumerable.Range(0, count).Select(_ => Guid.NewGuid())] };
        Many(RegistryTouched.Max).ToColumn(JsonSerializerOptions.Web).ShouldNotBeNull();
        Many(RegistryTouched.Max + 1).ToColumn(JsonSerializerOptions.Web).ShouldBeNull();
    }

    [Fact]
    public async Task REG_U_085_Callers_at_the_same_time_share_a_comparison_that_begins_after_the_call()
    {
        using var follower = new RegistryFollower(_writer, _clock, NullLogger<RegistryFollower>.Instance);
        await using (var db = _factory.CreateDbContext())
        {
            db.Revision.Add(new Internal.Storage.RevisionRecord { Value = 0 });
            await db.SaveChangesAsync(Ct);
        }

        // Each round another node wrote something: whoever calls after it finds it.
        for (var round = 1; round <= 5; round++)
        {
            await using (var db = _factory.CreateDbContext())
            {
                await db.Revision.ExecuteUpdateAsync(s => s.SetProperty(r => r.Value, round), Ct);
            }

            await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => follower.CatchUpAsync(Ct)));
            _reader.Revision.ShouldBe(round);
        }

        // A failure is the failure of those who wait for it, not of the next.
        await using (var db = _factory.CreateDbContext())
        {
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE revision RENAME TO away", Ct);
            await Should.ThrowAsync<Exception>(() => follower.CatchUpAsync(Ct));
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE away RENAME TO revision", Ct);
        }

        await follower.CatchUpAsync(Ct);
    }

    [Fact]
    public async Task REG_U_086_A_node_that_cannot_compare_for_a_minute_is_behind()
    {
        await using (var db = _factory.CreateDbContext())
        {
            db.Revision.Add(new Internal.Storage.RevisionRecord { Value = 0 });
            await db.SaveChangesAsync(Ct);
        }

        using var alone = new RegistryFollower(_writer, _clock, NullLogger<RegistryFollower>.Instance);
        using var follower = new RegistryFollower(_writer, _clock, NullLogger<RegistryFollower>.Instance, new Watchpoint.Kernel.Testing.TestWorkOwnership());
        _clock.Advance(TimeSpan.FromSeconds(60));
        follower.IsBehind.ShouldBeFalse();
        _clock.Advance(TimeSpan.FromSeconds(1));
        follower.IsBehind.ShouldBeTrue();
        alone.IsBehind.ShouldBeFalse("nobody else writes");

        await follower.ReadOnceAsync(Ct);
        follower.IsBehind.ShouldBeFalse();

        _clock.Advance(TimeSpan.FromSeconds(61));
        await follower.CatchUpAsync(Ct);
        follower.IsBehind.ShouldBeFalse("whoever compares, it counts");
    }

    [Fact]
    public async Task REG_U_084_A_database_whose_revision_went_back_is_read_whole_and_a_node_on_its_own_follows_nobody()
    {
        (await _writer.ApplyAsync(new RegistryChangeBatch([new RegistryChange.UpdateSite(_reader.Site), new RegistryChange.UpsertLocation(Root)]), _context, Ct)).IsSuccess.ShouldBeTrue();
        (await _writer.ApplyAsync(SiteBatch("Europe/Paris"), _context, Ct)).IsSuccess.ShouldBeTrue();

        // A restored backup: an older revision, and other content under a version this node knows.
        await using (var db = _factory.CreateDbContext())
        {
            await db.Revision.ExecuteUpdateAsync(s => s.SetProperty(r => r.Value, 1), Ct);
            await db.Locations.ExecuteUpdateAsync(s => s.SetProperty(r => r.NameDefault, "Restored"), Ct);
        }

        using var follower = new RegistryFollower(_writer, _clock, NullLogger<RegistryFollower>.Instance);
        await follower.StartAsync(Ct);
        await follower.ExecuteTask!.WaitAsync(Ct);
        Root.Name.Default.ShouldNotBe("Restored");

        await follower.ReadOnceAsync(Ct);
        Root.Name.Default.ShouldBe("Restored");
        _reader.Revision.ShouldBe(1);
    }
}
