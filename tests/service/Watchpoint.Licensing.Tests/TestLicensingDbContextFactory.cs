using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Licensing.Internal.Storage;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Licensing.Tests;

/// <summary>An in-memory SQLite-backed <see cref="IDbContextFactory{TContext}"/> of <see cref="LicensingDbContext"/> for tests.</summary>
internal sealed class TestLicensingDbContextFactory : IDbContextFactory<LicensingDbContext>, IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly TimeProvider _time;

    public TestLicensingDbContextFactory(TimeProvider time)
    {
        _time = time;
        _connection.Open();
        using var context = CreateDbContext();
        context.Database.EnsureCreated();
    }

    public LicensingDbContext CreateDbContext() => new(
        new DbContextOptionsBuilder().UseSqlite(_connection).UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking).Options,
        new StorageContextInfo(LicensingDbContext.ModuleName, StorageNaming.TablePrefixes, _time));

    public void Dispose() => _connection.Dispose();
}
