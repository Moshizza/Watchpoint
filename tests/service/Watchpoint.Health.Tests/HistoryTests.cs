using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Watchpoint.Health.Contracts;
using Watchpoint.Health.Internal.History;
using Watchpoint.Storage.Contracts;
using Watchpoint.Testing.Time;
using Xunit;
using static Watchpoint.Health.Tests.Readings;

namespace Watchpoint.Health.Tests;

public sealed class HistoryTests : IDisposable
{
    private static readonly HealthNode _node = new(Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001"), "node-a", ["front"]);

    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly HealthHistoryStore _store;

    public HistoryTests()
    {
        _connection.Open();
        var factory = new SqliteFactory(_connection, new TestClock());
        using (var db = factory.CreateDbContext())
        {
            db.Database.EnsureCreated();
        }

        _store = new HealthHistoryStore(factory);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _connection.Dispose();

    private static NodeHealthSnapshot Snapshot(double seconds, decimal cpu, HealthStatus status = HealthStatus.Ok) => new(_node, At(seconds),
    [
        new HealthItem("node.a.cpu", HealthCategories.Node, new("health.items.cpu", new Dictionary<string, object?>()), status,
            [new HealthMetric("node.cpu", cpu, "%", 80, 95)], null, null, At(seconds)),
    ]);

    [Fact]
    public async Task HLT_U_017_Five_minute_aggregates_are_written_per_bucket_and_kept_30_days()
    {
        var history = new HealthHistory(_store);
        HealthHistory.BucketOf(T0.AddMinutes(7).AddSeconds(30)).ShouldBe(T0.AddMinutes(5));

        // Bucket [T0, T0+5 min): 10, 20, 60; an Unknown item is not a measurement.
        await history.OnSnapshotAsync(Snapshot(0, 10), Ct);
        await history.OnSnapshotAsync(Snapshot(10, 20), Ct);
        await history.OnSnapshotAsync(Snapshot(290, 60), Ct);
        await history.OnSnapshotAsync(Snapshot(295, 99, HealthStatus.Unknown), Ct);
        (await _store.ReadAsync("node.a.cpu", T0, T0.AddHours(1), Ct)).ShouldBeEmpty("the bucket is written when the next one starts");

        // The next bucket starts: the first is written.
        await history.OnSnapshotAsync(Snapshot(300, 40), Ct);
        var rows = await _store.ReadAsync("node.a.cpu", T0, T0.AddHours(1), Ct);
        rows.ShouldHaveSingleItem().ShouldBe(new MetricAggregate(_node.Id, "node.a.cpu", "node.cpu", T0, 10, 30, 60, 3));

        // At shutdown the open bucket is flushed; a restart within the same bucket merges into the stored row.
        await history.FlushAsync(Ct);
        var restarted = new HealthHistory(_store);
        await restarted.OnSnapshotAsync(Snapshot(320, 80), Ct);
        await restarted.FlushAsync(Ct);
        (await _store.ReadAsync("node.a.cpu", T0, T0.AddHours(1), Ct))[1].ShouldBe(new MetricAggregate(_node.Id, "node.a.cpu", "node.cpu", T0.AddMinutes(5), 40, 60, 80, 2));
        (await _store.ReadAsync(null, T0, T0.AddMinutes(5), Ct)).Count.ShouldBe(1, "the range end is exclusive");

        // Retention: once an hour, buckets older than 30 days go.
        var later = T0.AddDays(30).AddMinutes(3);
        await restarted.OnSnapshotAsync(Snapshot((later - T0).TotalSeconds, 5), Ct);
        (await _store.ReadAsync(null, T0, later, Ct)).Select(r => r.Bucket).ShouldBe([T0.AddMinutes(5)], "the T0 bucket is more than 30 days old");
    }

    private sealed class SqliteFactory(SqliteConnection connection, TimeProvider clock) : IDbContextFactory<HealthDbContext>
    {
        public HealthDbContext CreateDbContext() =>
            new(new DbContextOptionsBuilder().UseSqlite(connection).UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking).Options,
                new StorageContextInfo(HealthDbContext.ModuleName, StorageNaming.TablePrefixes, clock));
    }
}
