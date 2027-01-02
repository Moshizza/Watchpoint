using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Watchpoint.Kernel.Results;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Storage.Tests;

/// <summary>A provider without a database: probes, locks and bootstrap are scripted and recorded.</summary>
internal sealed class FakeStorageProvider(string id = "postgres", bool schemas = true) : IStorageProvider
{
    public List<string> Events { get; } = [];

    public Func<DatabaseDefinition, Result<DatabaseInfo>> Probe { get; set; } =
        _ => new DatabaseInfo("17.2", null, ["timescaledb"], 1024);

    public string ProviderId => id;

    public ProviderCapabilities Capabilities { get; } =
        new(schemas, true, false, false, false, true, BulkInsertMethod.BinaryCopy, null);

    public IStorageNaming Naming => schemas ? StorageNaming.Schemas : StorageNaming.TablePrefixes;

    public int ProbeCount { get; private set; }

    public Task<Result<DatabaseInfo>> ProbeAsync(DatabaseDefinition db, CancellationToken ct)
    {
        ProbeCount++;
        return Task.FromResult(Probe(db));
    }

    public ProviderCapabilities CapabilitiesFor(DatabaseInfo info) =>
        Capabilities with { TimeSeriesExtension = info.Extensions.Contains("timescaledb") };

    /// <summary>SQLite in-memory database shared by the contexts and connections of this provider (kept open by the test).</summary>
    public string SqliteConnectionString { get; } = $"DataSource=file:fake{Guid.NewGuid():N}?mode=memory&cache=shared";

    public void ConfigureDbContext(DbContextOptionsBuilder builder, DatabaseDefinition db, string migrationsHistorySchema) =>
        builder.UseSqlite(SqliteConnectionString).UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking);

    public async ValueTask<DbConnection> OpenConnectionAsync(DatabaseDefinition db, CancellationToken ct)
    {
        var connection = CommitFailure is { } failure ? new RefusingConnection(SqliteConnectionString, failure) : new SqliteConnection(SqliteConnectionString);
        await connection.OpenAsync(ct);
        return connection;
    }

    /// <summary>What a commit fails with, after which nothing of the transaction is written.</summary>
    public Func<Exception>? CommitFailure { get; set; }

    private sealed class RefusingConnection(string connectionString, Func<Exception> failure) : SqliteConnection(connectionString)
    {
        protected override DbTransaction BeginDbTransaction(System.Data.IsolationLevel isolationLevel) => new Refusing(base.BeginDbTransaction(isolationLevel), failure);

        private sealed class Refusing(DbTransaction inner, Func<Exception> failure) : DbTransaction
        {
            public override System.Data.IsolationLevel IsolationLevel => inner.IsolationLevel;

            protected override DbConnection? DbConnection => inner.Connection;

            public override void Commit()
            {
                inner.Rollback();
                throw failure();
            }

            public override void Rollback() => inner.Rollback();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    inner.Dispose();
                }

                base.Dispose(disposing);
            }
        }
    }

    public IStateStore CreateStateStore(DatabaseDefinition db) => new MemoryStateStore();

    public IHistoryStore CreateHistoryStore(DatabaseDefinition db) => throw new NotSupportedException();

    public IAuditStore CreateAuditStore(DatabaseDefinition db) => throw new NotSupportedException();

    /// <summary>The revisions, scripted.</summary>
    public FakeRevisionStore Revisions { get; } = new();

    /// <summary>The versions, scripted.</summary>
    public FakeVersionStore Versions { get; } = new();

    /// <summary>Whether something of the provider was in the way of a migration.</summary>
    public Func<bool> MakeWay { get; set; } = () => false;

    public Task<bool> MakeWayAsync(DatabaseDefinition db, Exception failure, CancellationToken ct) => Task.FromResult(MakeWay());

    public IBiAccess CreateBiAccess(DatabaseDefinition db, IReadOnlyCollection<StoreKind> stores) => throw new NotSupportedException();

    public IVersionStore CreateVersionStore(DatabaseDefinition db)
    {
        Versions.Events = Events;
        return Versions;
    }

    public IRevisionStore CreateRevisionStore(DatabaseDefinition db)
    {
        Revisions.Events = Events;
        return Revisions;
    }

    public IMigrationLock CreateMigrationLock(DatabaseDefinition db) => new Lock(this, db.Key);

    public Task BootstrapAsync(DatabaseDefinition db, IReadOnlyCollection<string> schemas, IReadOnlyCollection<StoreKind> stores, CancellationToken ct)
    {
        Events.Add($"bootstrap {db.Key} [{string.Join(",", schemas)}]");
        return Task.CompletedTask;
    }

    /// <summary>What the database lacks, scripted.</summary>
    public List<string> Missing { get; } = [];

    public Task<IReadOnlyList<string>> MissingAsync(DatabaseDefinition db, IReadOnlyCollection<string> schemas, IReadOnlyCollection<StoreKind> stores, CancellationToken ct)
    {
        Events.Add($"look {db.Key} [{string.Join(",", schemas)}]");
        return Task.FromResult<IReadOnlyList<string>>(Missing);
    }

    public PoolStatistics? GetPoolStatistics(DatabaseDefinition db) => null;

    public string Sanitize(string connectionString) => connectionString;

    private sealed class Lock(FakeStorageProvider provider, string key) : IMigrationLock
    {
        public Task<IAsyncDisposable?> AcquireAsync(TimeSpan timeout, CancellationToken ct)
        {
            provider.Events.Add($"lock {key}");
            return Task.FromResult<IAsyncDisposable?>(new Held(provider, key));
        }
    }

    private sealed class Held(FakeStorageProvider provider, string key) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            provider.Events.Add($"unlock {key}");
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>The versions of a database without a database.</summary>
internal sealed class FakeVersionStore : IVersionStore
{
    public List<string> Events { get; set; } = [];

    public Version? Database { get; set; }

    public List<StorageProgram> Running { get; } = [];

    public Exception? Fails { get; set; }

    public Task<DatabaseVersions> ReadAsync(Guid node, CancellationToken ct) =>
        Task.FromResult(new DatabaseVersions(Database, [.. Running.Where(r => r.Node != node)]));

    public Task EnterAsync(StorageProgram program, CancellationToken ct)
    {
        Events.Add($"enter {program.Version}");
        Database = Database is null || Database < program.Version ? program.Version : Database;
        return Task.CompletedTask;
    }

    public Task<Version?> BeatAsync(StorageProgram program, CancellationToken ct)
    {
        Events.Add("beat");
        return Fails is null ? Task.FromResult(Database) : throw Fails;
    }

    public Task LeaveAsync(Guid node, CancellationToken ct)
    {
        Events.Add("leave");
        return Fails is null ? Task.CompletedTask : throw Fails;
    }
}
