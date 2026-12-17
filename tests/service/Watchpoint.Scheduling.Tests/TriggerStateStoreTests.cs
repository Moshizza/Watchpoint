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
    public async Task SCH_U_031_Db_store_overwrites_the_last_fire_time_of_an_existing_row()
    {
        _connection.Open();
        var ct = TestContext.Current.CancellationToken;
        var time = TestTime.CreateProvider();
        var store = new DbTriggerStateStore(new Contexts(_connection, time));
        var first = time.GetUtcNow();
        var second = first.AddMinutes(5);

        await store.SetLastFiredAsync("alarms", "rule-1", first, ct);
        await store.SetLastFiredAsync("alarms", "rule-1", second, ct);

        (await store.GetLastFiredAsync("alarms", "rule-1", ct)).ShouldBe(second, "the update is stored, not only the insert (T0.21)");
    }

    public void Dispose() => _connection.Dispose();

    /// <summary>Scheduling contexts on SQLite, not tracking by default as production (STO §3).</summary>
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
