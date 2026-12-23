using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Health.Internal.History;
using Watchpoint.Storage.Contracts;
using Watchpoint.Testing.Time;

namespace Watchpoint.Health.Tests;

/// <summary>An in-memory SQLite <c>wp_health</c> schema.</summary>
internal sealed class SqliteHealthDb : IDbContextFactory<HealthDbContext>, IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TestClock _clock = new();

    public SqliteHealthDb()
    {
        _connection.Open();
        using var db = CreateDbContext();
        db.Database.EnsureCreated();
    }

    public HealthDbContext CreateDbContext() =>
        new(new DbContextOptionsBuilder().UseSqlite(_connection).UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking).Options,
            new StorageContextInfo(HealthDbContext.ModuleName, StorageNaming.TablePrefixes, _clock));

    public void Dispose() => _connection.Dispose();
}
