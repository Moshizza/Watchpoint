using Microsoft.EntityFrameworkCore;
using Shouldly;
using Watchpoint.Storage.Contracts;
using Watchpoint.Testing.Containers;
using Watchpoint.Testing.Ids;
using Watchpoint.Video.Contracts;
using Watchpoint.Video.Internal.Exports;
using Watchpoint.Video.Internal.Storage;
using Xunit;

namespace Watchpoint.IntegrationTests.Video;

/// <summary>The exports in a real database (spec VID §10).</summary>
[Trait("layer", "I")]
[Trait("spec", "VID")]
public sealed class ExportStoreTests(PostgresContainerFixture postgres)
{
    private static readonly DateTimeOffset _now = new(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task VID_I_016_Nodes_that_begin_exports_of_a_person_at_the_same_moment_do_not_begin_too_many()
    {
        await using var database = await postgres.CreateDatabaseAsync(nameof(VID_I_016_Nodes_that_begin_exports_of_a_person_at_the_same_moment_do_not_begin_too_many), Ct);
        var factory = new Contexts(database.ConnectionString);
        await using (var db = factory.CreateDbContext())
        {
            await db.Database.MigrateAsync(Ct);
        }

        var store = new ExportStore(factory);
        for (var round = 0; round < 10; round++)
        {
            var person = TestIds.Uuid(100 + round);
            List<ExportRecord> asked = [];
            for (var i = 0; i < 8; i++)
            {
                asked.Add(new ExportRecord
                {
                    Id = Guid.CreateVersion7(_now.AddSeconds(i)), Connection = TestIds.Uuid(i), Cameras = [TestIds.Uuid(1), TestIds.Uuid(2)], From = _now.AddHours(-1), To = _now, Format = "video/mp4", Requester = person,
                    RequestedAt = _now,
                });
                await store.AddAsync(asked[^1], Ct);
            }

            // Again until nothing moves: one that lost the race waits for the next round.
            for (var again = 0; again < 5; again++)
            {
                await Task.WhenAll(asked.Select(e => Task.Run(() => store.ClaimAsync(e, 2, _now, Ct), Ct)));
                (await StartedAsync()).ShouldBeLessThanOrEqualTo(2);
            }

            (await StartedAsync()).ShouldBe(2);
            (await store.FindAsync(asked[0].Id, Ct))!.Cameras.ShouldBe(asked[0].Cameras);

            async Task<int> StartedAsync()
            {
                await using var db = factory.CreateDbContext();
                return await db.Exports.CountAsync(e => e.Requester == person && e.State == CameraExportState.Starting, Ct);
            }
        }
    }

    private sealed class Contexts(string connection) : IDbContextFactory<VideoDbContext>
    {
        public VideoDbContext CreateDbContext() => new VideoPostgresDbContext(new DbContextOptionsBuilder().UseNpgsql(connection).UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking).Options,
            new StorageContextInfo(VideoDbContext.ModuleName, StorageNaming.Schemas, TimeProvider.System));
    }
}
