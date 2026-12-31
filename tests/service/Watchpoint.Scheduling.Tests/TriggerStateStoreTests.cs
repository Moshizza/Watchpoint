using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Watchpoint.Kernel.Testing;
using Watchpoint.Storage.Contracts;
using Xunit;

namespace Watchpoint.Scheduling.Tests;

[Trait("layer", "U")]
[Trait("spec", "SCH")]
public sealed class TriggerStateStoreTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");

    [Fact]
    public async Task SCH_U_031_Db_store_overwrites_the_last_fire_time_of_an_existing_row_and_keeps_every_time_that_fired()
    {
        _connection.Open();
        var ct = TestContext.Current.CancellationToken;
        var time = TestTime.CreateProvider();
        var store = new DbTriggerStateStore(new Contexts(_connection, time));
        var first = time.GetUtcNow();
        var second = first.AddMinutes(5);

        await store.SetAsync("alarms", "rule-1", new TriggerState(first, [new FiredRange(first, first)], "cron"), ct);
        await store.SetAsync("alarms", "rule-1", new TriggerState(second, [new FiredRange(second, second)], "cron"), ct);

        var state = (await store.GetAsync("alarms", "rule-1", ct)).ShouldNotBeNull();
        state.HandledUpTo.ShouldBe(second, "the update is stored, not only the insert (T0.21)");
        state.Fired.ShouldBe([new FiredRange(first, first), new FiredRange(second, second)], "another node knew of the first only");
        (await store.GetAsync("alarms", "rule-2", ct)).ShouldBeNull();
    }

    public void Dispose() => _connection.Dispose();

    /// <summary>Scheduling contexts on SQLite, not tracking by default as production (STO §5).</summary>
    private sealed class Contexts : IDbContextFactory<SchedulingDbContext>
    {
        private readonly DbContextOptions _options;
        private readonly StorageContextInfo _info;

        public Contexts(SqliteConnection connection, TimeProvider time)
        {
            _options = new DbContextOptionsBuilder().UseSqlite(connection).UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking).Options;
            _info = new StorageContextInfo(SchedulingDbContext.ModuleName, StorageNaming.TablePrefixes, time);
            using var db = CreateDbContext();
            db.Database.EnsureCreated();
        }

        public SchedulingDbContext CreateDbContext() => new(_options, _info);
    }
}
