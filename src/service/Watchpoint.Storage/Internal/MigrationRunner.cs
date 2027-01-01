using Microsoft.Extensions.Logging;
using Watchpoint.Kernel.Cluster;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Storage.Internal;

/// <summary>Migration procedure (spec STO §6.3): per database lock → versions → bootstrap → module migrations in order → release.</summary>
internal sealed class MigrationRunner(
    StoreMapHolder holder,
    IEnumerable<IModuleStorageRegistration> registrations,
    IModuleMigrator migrator,
    StorageProgram program,
    DatabaseGate gate,
    ILogger<MigrationRunner> logger)
{
    /// <summary>How long a node waits for another node's migrations.</summary>
    public static readonly TimeSpan LockTimeout = TimeSpan.FromMinutes(10);

    /// <summary>Every module must have a context for the configuration store's provider (exit 78 otherwise).</summary>
    public void ValidateRegistrations()
    {
        var provider = holder.Map.Provider(StoreKind.Configuration).ProviderId;
        foreach (var registration in registrations.OrderBy(r => r.Order))
        {
            if (!registration.ProviderContexts.ContainsKey(provider))
            {
                throw new StorageStartupException(StorageErrors.ModuleContextMissing(registration.Module, provider), StorageStartupException.Config);
            }
        }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        ValidateRegistrations();
        var map = holder.Map;
        var configuration = map.Database(StoreKind.Configuration);
        var ordered = registrations.OrderBy(r => r.Order).ThenBy(r => r.Module, StringComparer.Ordinal).ToList();

        // The configuration database first: it says whether this program may write at all, and whether a newer one has shaped the databases.
        Version? newer = null;
        foreach (var db in map.UsedDatabases.OrderBy(d => d.Key != configuration.Key))
        {
            var provider = map.ProviderOf(db);
            var isConfiguration = string.Equals(db.Key, configuration.Key, StringComparison.Ordinal);
            StorageLog.MigrationLockWaiting(logger, db.Key);
            var handle = await provider.CreateMigrationLock(db).AcquireAsync(LockTimeout, ct).ConfigureAwait(false)
                ?? throw new StorageStartupException(StorageErrors.MigrationLockTimeout(db.Key), StorageStartupException.Software);
            await using (handle.ConfigureAwait(false))
            {
                if (isConfiguration)
                {
                    newer = await EnterAsync(provider.CreateVersionStore(db), ct).ConfigureAwait(false);
                }

                var schemas = isConfiguration ? ordered.Select(r => provider.Naming.SchemaFor(r.Module)).ToList() : [];
                var stores = map.Bindings.Where(b => b.DatabaseKey == db.Key).Select(b => b.Kind).ToList();
                if (newer is not null)
                {
                    await CheckAsync(provider, db, newer, schemas, stores, isConfiguration ? ordered : [], ct).ConfigureAwait(false);
                    continue;
                }

                await provider.BootstrapAsync(db, schemas, stores, ct).ConfigureAwait(false);
                if (!isConfiguration)
                {
                    continue;
                }

                foreach (var registration in ordered)
                {
                    await MigrateModuleAsync(provider, db, registration, ct).ConfigureAwait(false);
                }

                // Last: a table exists only after the migrations of its module.
                await provider.CreateRevisionStore(db).InstallAsync(ConfigurationParts.Tables, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Refuses before anything is written. A database of any older version is migrated, as after a restore, unless a node runs on it that would not
    /// understand it afterwards. The version is written before the first migration: one that stops half way has changed the database as well.
    /// </summary>
    /// <returns>The version of the database when it is newer than this program, else null.</returns>
    private async Task<Version?> EnterAsync(IVersionStore store, CancellationToken ct)
    {
        var versions = await store.ReadAsync(program.Node, ct).ConfigureAwait(false);
        if (versions.Database is { } database && database > program.Version && !VersionCompatibility.WorkTogether(database, program.Version))
        {
            StorageLog.ProgramTooOld(logger, program.Version, database);
            throw new StorageStartupException(StorageErrors.ProgramTooOld(program.Version.ToString(), database.ToString()), StorageStartupException.Software);
        }

        var old = versions.Running.Where(r => r.Version < program.Version && !VersionCompatibility.WorkTogether(r.Version, program.Version)).ToList();
        if (old.Count > 0)
        {
            var nodes = string.Join(", ", old.Select(r => $"{r.Name} ({r.Version})"));
            StorageLog.NodesTooOld(logger, program.Version, nodes);
            throw new StorageStartupException(StorageErrors.NodesTooOld(program.Version.ToString(), nodes), StorageStartupException.TempFail);
        }

        await store.EnterAsync(program, ct).ConfigureAwait(false);
        gate.Open(async token => (await store.ReadAsync(program.Node, token).ConfigureAwait(false)).Database is { } now && now > program.Version);
        if (versions.Database is not { } shaped || shaped <= program.Version)
        {
            return null;
        }

        StorageLog.DatabaseNewer(logger, shaped, program.Version);
        return shaped;
    }

    /// <summary>A newer version made the tables and functions: this program changes none of them, it only looks whether it finds what it needs.</summary>
    private async Task CheckAsync(IStorageProvider provider, DatabaseDefinition db, Version newer, IReadOnlyCollection<string> schemas, IReadOnlyCollection<StoreKind> stores,
        IReadOnlyList<IModuleStorageRegistration> modules, CancellationToken ct)
    {
        List<string> missing = [.. await provider.MissingAsync(db, schemas, stores, ct).ConfigureAwait(false)];
        foreach (var registration in missing.Count == 0 ? modules : [])
        {
            missing.AddRange((await migrator.PendingAsync(registration, ct).ConfigureAwait(false)).Select(m => $"{registration.Module}/{m}"));
        }

        if (missing.Count > 0)
        {
            var names = string.Join(", ", missing);
            StorageLog.DatabaseIncomplete(logger, newer, names);
            throw new StorageStartupException(StorageErrors.DatabaseIncomplete(newer.ToString(), names), StorageStartupException.TempFail);
        }
    }

    private async Task MigrateModuleAsync(IStorageProvider provider, DatabaseDefinition db, IModuleStorageRegistration registration, CancellationToken ct)
    {
        try
        {
            IReadOnlyList<string> applied;
            try
            {
                applied = await migrator.MigrateAsync(registration, ct).ConfigureAwait(false);
            }
            catch (ModuleMigrationException ex)
            {
                if (!await provider.MakeWayAsync(db, ex, ct).ConfigureAwait(false))
                {
                    throw;
                }

                applied = [.. ex.Applied, .. await migrator.MigrateAsync(registration, ct).ConfigureAwait(false)];
            }

            foreach (var migration in applied)
            {
                StorageLog.MigrationApplied(logger, migration, registration.Module);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not StorageStartupException)
        {
            var migration = (ex as ModuleMigrationException)?.Migration ?? string.Empty;
            StorageLog.MigrationFailed(logger, ex, migration, registration.Module);
            throw new StorageStartupException(StorageErrors.MigrationFailed(registration.Module, migration), StorageStartupException.Software, ex);
        }
    }
}

/// <summary>Applies the migrations of one module.</summary>
internal interface IModuleMigrator
{
    /// <summary>Migrates the module's context to the latest migration.</summary>
    /// <param name="registration">The module.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The migrations applied by this call, in order.</returns>
    Task<IReadOnlyList<string>> MigrateAsync(IModuleStorageRegistration registration, CancellationToken ct);

    /// <summary>The migrations of this program that the database does not have. Writes nothing.</summary>
    /// <param name="registration">The module.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Their names, in order.</returns>
    Task<IReadOnlyList<string>> PendingAsync(IModuleStorageRegistration registration, CancellationToken ct);
}

/// <summary>A module migration failed; names the migration when known.</summary>
internal sealed class ModuleMigrationException(string migration, Exception inner)
    : Exception($"Migration {migration} failed: {inner.Message}", inner)
{
    public string Migration { get; } = migration;

    /// <summary>What was applied before it.</summary>
    public IReadOnlyList<string> Applied { get; init; } = [];
}
