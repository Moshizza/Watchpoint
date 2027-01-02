using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Scheduling;
using Watchpoint.State.Contracts;
using Watchpoint.State.Internal;
using Watchpoint.Storage.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Xunit;
using static Watchpoint.ContractTests.Ingest;

namespace Watchpoint.ContractTests.Storage;

/// <summary>Modules ↔ Storage (integration matrix §2.2), on the real PostgreSQL provider.</summary>
[Trait("layer", "C")]
[Trait("spec", "STO")]
public sealed class StorageContractTests(PostgresContainerFixture postgres)
{
    /// <summary>The schemas of the shared stores (STO §4.1); every other table belongs to a module schema.</summary>
    private static readonly PropertyPath _position = PropertyPath.FromTrusted("doorPosition.position");

    private static readonly string[] _storeSchemas = ["wp_state", "wp_history", "wp_audit"];

    /// <summary>
    /// The tables of the storage itself in the schema of a module: the revisions of what the nodes keep in memory (STO §7.4), and which versions work on the
    /// database (STO §6.3). They are in no module's model.
    /// </summary>
    private static readonly HashSet<(string Schema, string Table)> _ownTables =
        [("wp_config", "module_revisions"), ("wp_config", "program_version"), ("wp_config", "running_programs")];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Every module context is fully migrated and its model matches its migrations. The PostgreSQL major version is the
    /// image of <see cref="ContainerImages"/>; the nightly storage matrix runs this class on 16, 17 and 18.
    /// </summary>
    [Fact]
    public async Task X_ALL_STO_C_001_Every_module_context_migrates()
    {
        await using var node = await ContractNode.StartAsync(postgres, nameof(X_ALL_STO_C_001_Every_module_context_migrates), Ct,
            new ContractNodeOptions { Seed = false });
        var version = await node.ScalarAsync<string>("SHOW server_version", Ct);
        TestContext.Current.SendDiagnosticMessage($"PostgreSQL {version}");

        var registrations = Registrations(node);
        registrations.ShouldNotBeEmpty();
        foreach (var registration in registrations)
        {
            await using var context = CreateContext(node, registration);
            var all = context.Database.GetMigrations().ToList();
            all.ShouldNotBeEmpty($"{registration.Module} has no migration");
            (await context.Database.GetPendingMigrationsAsync(Ct)).ShouldBeEmpty($"{registration.Module} has pending migrations");
            (await context.Database.GetAppliedMigrationsAsync(Ct)).ShouldBe(all, $"{registration.Module} applied migrations");
            if (context.GetService<IMigrationsAssembly>().ModelSnapshot is not null)
            {
                context.Database.HasPendingModelChanges().ShouldBeFalse($"{registration.Module}'s model differs from its model snapshot");
            }

            // Every column the model maps exists in the migrated database, with the model's nullability.
            var schema = StorageNaming.Schemas.SchemaFor(registration.Module);
            var columns = await ColumnsAsync(node, schema);
            foreach (var entity in context.Model.GetEntityTypes())
            {
                if (entity.GetTableName() is not { } table)
                {
                    continue;
                }

                var store = StoreObjectIdentifier.Table(table, entity.GetSchema() ?? schema);
                foreach (var property in entity.GetProperties())
                {
                    if (property.GetColumnName(store) is not { } column)
                    {
                        continue;
                    }

                    columns.TryGetValue((table, column), out var nullable).ShouldBeTrue($"{schema}.{table}.{column} missing");
                    nullable.ShouldBe(property.IsColumnNullable(store), $"{schema}.{table}.{column} nullability");
                }
            }
        }
    }

    private static async Task<Dictionary<(string Table, string Column), bool>> ColumnsAsync(ContractNode node, string schema)
    {
        await using var connection = new Npgsql.NpgsqlConnection(node.Database.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new Npgsql.NpgsqlCommand(
            "SELECT table_name, column_name, is_nullable = 'YES' FROM information_schema.columns WHERE table_schema = $1", connection);
        command.Parameters.AddWithValue(schema);
        var result = new Dictionary<(string, string), bool>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            result[(reader.GetString(0), reader.GetString(1))] = reader.GetBoolean(2);
        }

        return result;
    }

    /// <summary>
    /// Every <see cref="IVersioned"/> entity of every module: two contexts load the same row, the first update wins and the
    /// second raises <c>storage.concurrency.conflict</c>. The rows come from the dev seed, plus a connection for IRT, a
    /// calendar and a holiday set for SCH and a link for FED.
    /// </summary>
    [Fact]
    public async Task X_ALL_STO_C_002_Every_versioned_entity_raises_a_concurrency_conflict_on_stale_update()
    {
        await using var node = await ContractNode.StartAsync(postgres, nameof(X_ALL_STO_C_002_Every_versioned_entity_raises_a_concurrency_conflict_on_stale_update), Ct);
        await CreateConnectionAsync(node, "contract-token-c002");
        await CreateCalendarAsync(node);
        (await node.Services.GetRequiredService<Federation.Internal.Links.LinkStore>().AddAsync(
            new Federation.Internal.Storage.LinkRecord { Id = Guid.CreateVersion7(), Name = "contract", CreatedAt = DateTimeOffset.UtcNow }, Ct)).IsSuccess.ShouldBeTrue();

        var tested = new List<string>();
        var empty = new List<string>();
        foreach (var registration in Registrations(node))
        {
            await using var probe = CreateContext(node, registration);
            var versioned = probe.Model.GetEntityTypes()
                .Where(e => !e.IsOwned() && typeof(IVersioned).IsAssignableFrom(e.ClrType))
                .Select(e => e.ClrType)
                .ToList();
            foreach (var type in versioned)
            {
                var name = $"{registration.Module}.{type.Name}";
                if (!await ConflictsAsync(node, registration, type))
                {
                    empty.Add(name);
                    continue;
                }

                tested.Add(name);
            }
        }

        TestContext.Current.SendDiagnosticMessage($"Concurrency checked on: {string.Join(", ", tested)}");
        tested.ShouldNotBeEmpty();
        empty.ShouldBeEmpty("versioned entities without a row to test: add one to the test's setup");
    }

    /// <summary>
    /// No table outside the module schemas and the shared stores' schemas, and each module's EF model maps to its own
    /// schema only (its migration history included).
    /// </summary>
    [Fact]
    public async Task X_ALL_STO_C_003_No_module_table_lives_outside_its_own_schema()
    {
        await using var node = await ContractNode.StartAsync(postgres, nameof(X_ALL_STO_C_003_No_module_table_lives_outside_its_own_schema), Ct,
            new ContractNodeOptions { Seed = false });
        var naming = StorageNaming.Schemas;
        var registrations = Registrations(node);
        var moduleSchemas = registrations.ToDictionary(r => naming.SchemaFor(r.Module), r => r.Module, StringComparer.Ordinal);

        var tables = await TablesAsync(node);
        _ownTables.ShouldBeSubsetOf(tables);
        var stray = tables
            .Where(t => !moduleSchemas.ContainsKey(t.Schema) && !_storeSchemas.Contains(t.Schema))
            .Select(t => $"{t.Schema}.{t.Table}")
            .ToList();
        stray.ShouldBeEmpty("tables outside the module and store schemas");

        foreach (var registration in registrations)
        {
            var schema = naming.SchemaFor(registration.Module);
            await using var context = CreateContext(node, registration);
            var mapped = context.Model.GetEntityTypes()
                .Where(e => e.GetTableName() is not null)
                .Select(e => (Schema: e.GetSchema() ?? context.Model.GetDefaultSchema(), Table: e.GetTableName()!))
                .Distinct()
                .ToList();
            mapped.Where(m => m.Schema != schema).ShouldBeEmpty($"{registration.Module} maps tables outside {schema}");

            var history = context.GetService<IHistoryRepository>();
            var exists = tables.Contains((schema, "__ef_migrations"));
            exists.ShouldBeTrue($"{registration.Module}'s migration history lives in {schema}");
            history.ShouldNotBeNull();

            var expected = mapped.Select(m => m.Table).Append("__ef_migrations").ToHashSet(StringComparer.Ordinal);
            var actual = tables.Where(t => t.Schema == schema && !_ownTables.Contains(t)).Select(t => t.Table).ToHashSet(StringComparer.Ordinal);
            actual.Except(expected).ShouldBeEmpty($"{schema} holds tables {registration.Module}'s model does not map");
        }
    }

    /// <summary>
    /// A connection secret and the node's own vault secrets (signing keys…): no plaintext anywhere in the database; the
    /// owners (IRT connection, IDN TOTP enrolment) store the secret id only.
    /// </summary>
    [Fact]
    public async Task X_SEC_STO_C_001_Vault_rows_contain_no_plaintext_and_owners_store_ids_only()
    {
        await using var node = await ContractNode.StartAsync(postgres, nameof(X_SEC_STO_C_001_Vault_rows_contain_no_plaintext_and_owners_store_ids_only), Ct);
        var token = "contract-plaintext-" + Guid.NewGuid().ToString("N");
        var id = await CreateConnectionAsync(node, token);
        var connection = node.Get<IConnectionManager>().Get(id).Value;
        var secret = connection.Secrets["token"];

        var admin = node.Get<Watchpoint.Identity.Contracts.IUserDirectory>().FindByLogin(ContractNode.AdminLogin).Value;
        var totp = await node.Get<Watchpoint.Identity.Contracts.IMfaService>().EnrollTotpAsync(admin.Id, Ct);
        totp.IsSuccess.ShouldBeTrue();
        var totpBase32 = totp.Value.SecretBase32;

        var dump = await DumpAsync(node);
        dump.Count.ShouldBeGreaterThan(0);
        dump.ShouldAllBe(d => !d.Row.Contains(totpBase32, StringComparison.OrdinalIgnoreCase), "the TOTP secret in clear");
        var plaintextHex = Convert.ToHexString(Encoding.UTF8.GetBytes(token)).ToLowerInvariant();
        var plaintextBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(token));
        foreach (var (table, row) in dump)
        {
            row.ShouldNotContain(token, Case.Sensitive, $"plaintext in {table}");
            row.ShouldNotContain(plaintextHex, Case.Insensitive, $"hex plaintext in {table}");
            row.ShouldNotContain(plaintextBase64, Case.Sensitive, $"base64 plaintext in {table}");
        }

        // The vault holds the values (encrypted); IRT's connection row holds the id, IDN's TOTP row the id of its own secret.
        dump.Where(d => d.Table.StartsWith("wp_secrets.", StringComparison.Ordinal))
            .ShouldContain(d => d.Row.Contains(secret.Value.ToString(), StringComparison.Ordinal));
        dump.Where(d => d.Table.StartsWith("wp_integrations.", StringComparison.Ordinal))
            .ShouldContain(d => d.Row.Contains(secret.Value.ToString(), StringComparison.Ordinal));

        var identitySecret = (await node.Get<Watchpoint.Secrets.Contracts.ISecretVault>().ListAsync(new("Identity", admin.Id.Value), Ct)).ShouldHaveSingleItem();
        dump.Where(d => d.Table.StartsWith("wp_identity.", StringComparison.Ordinal))
            .ShouldContain(d => d.Row.Contains(identitySecret.Id.Value.ToString(), StringComparison.Ordinal));

        // Every vault secret is read back and not found in clear anywhere either.
        var vault = node.Get<Watchpoint.Secrets.Contracts.ISecretVault>();
        var all = await vault.ListAsync(null, Ct);
        all.ShouldContain(m => m.Id == secret);
        foreach (var metadata in all)
        {
            var value = await vault.ReadAsync(metadata.Id, metadata.Owner, "contract-test", Ct);
            if (!value.IsSuccess)
            {
                continue;
            }

            using var secretValue = value.Value;
            var bytes = secretValue.Use(span => span.ToArray());
            if (bytes.Length < 8)
            {
                continue;
            }

            var hex = Convert.ToHexString(bytes).ToLowerInvariant();
            var base64 = Convert.ToBase64String(bytes);
            foreach (var (table, row) in dump)
            {
                row.ShouldNotContain(hex, Case.Insensitive, $"secret {metadata.Id} in clear (hex) in {table}");
                row.ShouldNotContain(base64, Case.Sensitive, $"secret {metadata.Id} in clear (base64) in {table}");
            }
        }
    }

    /// <summary>
    /// 12,000 devices in one partition: the snapshot writes three batches of at most 5,000 items through the real state
    /// store; the earlier batches carry the checkpoint already persisted, only the last one the new sequence.
    /// </summary>
    [Fact]
    public async Task X_STA_STO_C_001_Snapshot_batches_respect_the_item_limit_and_the_single_checkpoint_rule()
    {
        var recorder = new StateStoreRecorder();
        await using var node = await ContractNode.StartAsync(postgres, nameof(X_STA_STO_C_001_Snapshot_batches_respect_the_item_limit_and_the_single_checkpoint_rule), Ct,
            new ContractNodeOptions
            {
                Seed = false,
                Settings = new Dictionary<string, string?> { ["State:SnapshotInterval"] = "PT5M" },
                After = services => Decoration.Decorate<IStateStore>(services, (inner, _) => recorder.Wrap(inner)),
            });
        var root = node.Get<IRegistryReader>().Root();
        const int partition = 7;
        var connection = ConnectionId.New();
        // The server's state is stored under the same kind as the devices': keep it out of the partition counted below.
        var server = Builders.Server(root, connection);
        while (Partitioning.Of(server.Id) == partition)
        {
            server = server with { Id = ServerId.New() };
        }

        await node.ApplyAsync(new RegistryChange.UpsertServer(server));
        var devices = DeviceIdsIn(partition, 12_000)
            .Select((id, i) => Builders.Device(server.Id, root, nativeId: $"p{i}") with { Id = id })
            .ToList();
        foreach (var chunk in devices.Chunk(6_000))
        {
            await node.ApplyAsync([.. chunk.Select(d => (RegistryChange)new RegistryChange.UpsertDevice(d))]);
        }

        var states = node.Get<IStateReader>();
        await Eventually.UntilAsync(() => devices.All(d => states.Get(d.Id.Value).IsSuccess), TestTimeouts.Container, "STA holds the devices", ct: Ct);

        // Round 1: every device is dirty, one record in the partition.
        var snapshotter = node.Get<Snapshotter>();
        await IngestAsync(node, [Observe(devices[0].Id, connection, _position, WpValue.Enum("open"))]);
        var first = await WaitAppliedAsync(node);
        (await snapshotter.SnapshotAsync(onWorkers: true, Ct)).ShouldBeTrue();
        var round1 = recorder.Take(partition);
        round1.Count.ShouldBe(3);
        round1[^1].Batch.Sequence.ShouldBe(first);
        round1[^1].PersistedAfter.ShouldBe(first);

        // Round 2: a record for every device, so every device is dirty again with a newer sequence.
        await IngestAsync(node, [.. devices.Select(d => Observe(d.Id, connection, _position, WpValue.Enum("closed")))]);
        var second = await WaitAppliedAsync(node);
        (await snapshotter.SnapshotAsync(onWorkers: true, Ct)).ShouldBeTrue();
        var written = recorder.Take(partition);
        written.Count.ShouldBe(3);
        written.ShouldAllBe(b => b.Batch.Upserts.Count + b.Batch.Deletes.Count <= IStateStore.MaxBatchItems);
        written.Sum(b => b.Batch.Upserts.Count).ShouldBe(12_000);
        written.Take(2).ShouldAllBe(b => b.Batch.Sequence == first, "the earlier batches carry the checkpoint already persisted");
        written.Take(2).ShouldAllBe(b => b.PersistedAfter == first, "a batch before the last must not move the checkpoint");
        written[^1].Batch.Sequence.ShouldBe(second);
        written[^1].PersistedAfter.ShouldBe(second);
        (await node.ScalarAsync<long>($"SELECT count(*) FROM wp_state.items WHERE partition = {partition} AND kind = 'device'", Ct)).ShouldBe(12_000);
        var sequence = second;

        // The real store refuses a batch over the limit.
        var store = node.Get<IStateStore>();
        var tooMany = Enumerable.Range(0, IStateStore.MaxBatchItems + 1)
            .Select(_ => new StateItem("device", Guid.NewGuid(), partition, "{}"u8.ToArray(), sequence))
            .ToList();
        var refused = await Should.ThrowAsync<StorageException>(() =>
            store.WriteSnapshotAsync(new StateSnapshotBatch("contract", partition, sequence, tooMany, []), Ct));
        refused.Error.Code.Value.ShouldBe("storage.state.batch_too_large");
    }

    private static List<IModuleStorageRegistration> Registrations(ContractNode node) =>
        [.. node.Get<IEnumerable<IModuleStorageRegistration>>().OrderBy(r => r.Order)];

    private static ConfigurationDbContextBase CreateContext(ContractNode node, IModuleStorageRegistration registration)
    {
        var factoryType = typeof(IDbContextFactory<>).MakeGenericType(registration.DbContextType);
        var factory = node.Services.GetRequiredService(factoryType);
        return (ConfigurationDbContextBase)factoryType.GetMethod(nameof(IDbContextFactory<DbContext>.CreateDbContext))!.Invoke(factory, null)!;
    }

    /// <summary>Loads the first row of an entity type in two contexts; returns false when the table is empty.</summary>
    private static async Task<bool> ConflictsAsync(ContractNode node, IModuleStorageRegistration registration, Type type)
    {
        await using var first = CreateContext(node, registration);
        await using var second = CreateContext(node, registration);
        var row = await Rows(first, type).FirstOrDefaultAsync(Ct);
        if (row is null)
        {
            return false;
        }

        var key = first.Entry(row).Metadata.FindPrimaryKey()!.Properties.Select(p => first.Entry(row).Property(p.Name).CurrentValue).ToArray();
        var stale = await second.FindAsync(type, key, Ct);
        stale.ShouldNotBeNull();
        var version = ((IVersioned)row).RowVersion;

        first.Entry(row).State = EntityState.Modified;
        await first.SaveChangesAsync(Ct);
        ((IVersioned)row).RowVersion.ShouldBe(version + 1, $"{type.Name}: an update increments the row version");

        second.Entry(stale).State = EntityState.Modified;
        var conflict = await Should.ThrowAsync<StorageException>(() => second.SaveChangesAsync(Ct), $"{type.Name}: stale update");
        conflict.Error.Code.Value.ShouldBe(StorageErrors.ConcurrencyConflictCode);
        return true;
    }

    private static IQueryable<object> Rows(DbContext context, Type type)
    {
        var set = typeof(DbContext).GetMethod(nameof(DbContext.Set), Type.EmptyTypes)!.MakeGenericMethod(type).Invoke(context, null)!;
        return ((IQueryable)set).Cast<object>();
    }

    private static async Task<HashSet<(string Schema, string Table)>> TablesAsync(ContractNode node)
    {
        await using var connection = new Npgsql.NpgsqlConnection(node.Database.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new Npgsql.NpgsqlCommand(
            """
            SELECT table_schema, table_name FROM information_schema.tables
            WHERE table_type = 'BASE TABLE'
              AND table_schema NOT IN ('pg_catalog', 'information_schema')
              AND table_schema NOT LIKE 'pg\_%'
              AND table_schema NOT LIKE '\_timescaledb%'
              AND table_schema NOT LIKE 'timescaledb\_%'
            """, connection);
        var result = new HashSet<(string, string)>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            result.Add((reader.GetString(0), reader.GetString(1)));
        }

        return result;
    }

    /// <summary>Every row of every Watchpoint table as text (the <c>row::text</c> form, bytea as hex).</summary>
    private static async Task<List<(string Table, string Row)>> DumpAsync(ContractNode node)
    {
        var tables = (await TablesAsync(node)).Where(t => t.Schema.StartsWith("wp_", StringComparison.Ordinal)).ToList();
        var rows = new List<(string, string)>();
        await using var connection = new Npgsql.NpgsqlConnection(node.Database.ConnectionString);
        await connection.OpenAsync(Ct);
        foreach (var (schema, table) in tables)
        {
            await using var command = new Npgsql.NpgsqlCommand($"SELECT t::text FROM \"{schema}\".\"{table}\" t", connection);
            await using var reader = await command.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct))
            {
                rows.Add(($"{schema}.{table}", reader.GetString(0)));
            }
        }

        return rows;
    }

    /// <summary>A simulator connection (not started) with its <c>token</c> secret.</summary>
    private static async Task CreateCalendarAsync(ContractNode node)
    {
        await using var db = await node.Get<IDbContextFactory<SchedulingDbContext>>().CreateDbContextAsync(Ct);
        db.Calendars.Add(new CalendarEntity { Id = CalendarId.New(), Key = "contract", Name = LocalizedName.Of("Contract"), RowVersion = 1 });
        db.HolidaySets.Add(new HolidaySetEntity { Id = HolidaySetId.New(), Name = LocalizedName.Of("Contract"), RowVersion = 1 });
        await db.SaveChangesAsync(Ct);
    }

    private static async Task<ConnectionId> CreateConnectionAsync(ContractNode node, string token)
    {
        using var settings = JsonDocument.Parse("""{ "profile": "office", "doors": 2, "zonesPerArea": 1, "areas": 1, "seed": 1 }""");
        var request = new NewConnection(LocalizedName.Of("Contract simulator"), PackageId.FromTrusted("watchpoint.integration.simulator"), null,
            "sim.server", settings.RootElement.Clone(), new Dictionary<string, string> { ["token"] = token }, node.Get<IRegistryReader>().Root(),
            AutoImport: false, StartNow: false);
        var created = await node.Get<IConnectionManager>().CreateAsync(request, Builders.Context, Ct);
        created.IsSuccess.ShouldBeTrue(created.IsSuccess ? string.Empty : created.Error.ToString());
        return created.Value;
    }

    /// <summary>Device ids that fall in <paramref name="partition"/>.</summary>
    private static IEnumerable<DeviceId> DeviceIdsIn(int partition, int count)
    {
        var found = 0;
        while (found < count)
        {
            var id = DeviceId.New();
            if (Partitioning.Of(id) == partition)
            {
                found++;
                yield return id;
            }
        }
    }

    /// <summary>Records each snapshot batch with the checkpoint persisted right after it.</summary>
    private sealed class StateStoreRecorder
    {
        private readonly List<(StateSnapshotBatch Batch, long PersistedAfter)> _batches = [];

        /// <summary>Takes the batches recorded so far for the <c>state</c> consumer in a partition, and forgets every batch.</summary>
        public List<(StateSnapshotBatch Batch, long PersistedAfter)> Take(int partition)
        {
            lock (_batches)
            {
                var taken = _batches.Where(b => b.Batch.Partition == partition && b.Batch.Consumer == StateSerializer.Consumer).ToList();
                _batches.Clear();
                return taken;
            }
        }

        public IStateStore Wrap(IStateStore inner) => new Recording(inner, this);

        private sealed class Recording(IStateStore inner, StateStoreRecorder owner) : IStateStore
        {
            public async Task<bool> WriteSnapshotAsync(StateSnapshotBatch batch, CancellationToken ct)
            {
                var written = await inner.WriteSnapshotAsync(batch, ct);
                var checkpoints = await inner.ReadCheckpointsAsync(batch.Consumer, ct);
                lock (owner._batches)
                {
                    owner._batches.Add((batch, checkpoints.GetValueOrDefault(batch.Partition)));
                }

                return written;
            }

            public IAsyncEnumerable<StateItem> ReadItemsAsync(string kind, IReadOnlyCollection<int> partitions, CancellationToken ct) =>
                inner.ReadItemsAsync(kind, partitions, ct);

            public Task<IReadOnlyDictionary<int, long>> ReadCheckpointsAsync(string consumer, CancellationToken ct) => inner.ReadCheckpointsAsync(consumer, ct);

            public Task<IReadOnlyDictionary<int, long>> ReadStreamsAsync(string consumer, CancellationToken ct) => inner.ReadStreamsAsync(consumer, ct);
        }
    }
}
