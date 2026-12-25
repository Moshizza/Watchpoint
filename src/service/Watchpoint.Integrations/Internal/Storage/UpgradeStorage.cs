using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Watchpoint.Integrations.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;
using Watchpoint.Model.Documents;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Integrations.Internal.Storage;

/// <summary>
/// An upgrade of a connection as stored (IRT §11). Until it ends it keeps what a rollback needs: the settings, the secret ids
/// (never a value) and the connector's store.
/// </summary>
internal sealed record UpgradeRun(Guid Id, ConnectionId Connection, SemVersion From, SemVersion To, UpgradePhase Phase, DateTimeOffset StartedAt)
{
    public Message? Reason { get; init; }

    public UserId? StartedBy { get; init; }

    public DateTimeOffset? FinishedAt { get; init; }

    public JsonElement? OldSettings { get; init; }

    public IReadOnlyDictionary<string, SecretId> OldSecrets { get; init; } = new Dictionary<string, SecretId>();

    /// <summary>Gets the secrets stored for this upgrade; deleted when it does not end on the new version.</summary>
    public IReadOnlyDictionary<string, SecretId> NewSecrets { get; init; } = new Dictionary<string, SecretId>();

    public IReadOnlyDictionary<string, byte[]> Store { get; init; } = new Dictionary<string, byte[]>();

    /// <summary>Gets how often the new version was started: counted before it is, so a package that kills the node ends in a rollback.</summary>
    public int Starts { get; init; }

    /// <summary>Gets a value indicating whether the new version ever connected (it may then have moved its cursors).</summary>
    public bool Connected { get; init; }

    public bool CancelRequested { get; init; }

    /// <summary>Gets a value indicating whether the version at the switch was <c>Degraded</c>: the new one may then be too.</summary>
    public bool OldDegraded { get; init; }

    /// <summary>Gets how many starts of the trial were ended by an orderly stop of the node: they do not count.</summary>
    public int OrderlyStops { get; init; }

    /// <summary>Gets a value indicating whether a version on trial did not stop and was left behind.</summary>
    public bool InstanceAbandoned { get; init; }

    /// <summary>Gets a value indicating whether the secrets left in the record still have to be deleted from the vault.</summary>
    public bool SecretsPending { get; init; }

    /// <summary>Gets from when events may be missing: a connector could not read its cursor after the rollback.</summary>
    public DateTimeOffset? EventsMissingSince { get; init; }

    public long Version { get; init; } = 1;

    public ConnectionUpgrade ToUpgrade() => new(Connection, From, To, Phase, Reason, StartedBy, StartedAt, FinishedAt) { EventsMissingSince = EventsMissingSince, InstanceAbandoned = InstanceAbandoned };
}

/// <summary>The stored upgrades.</summary>
internal interface IConnectionUpgradeRepository
{
    /// <summary>Stores a new upgrade; <see langword="false"/> when the connection has one that did not end.</summary>
    Task<bool> TryInsertAsync(UpgradeRun run, CancellationToken ct);

    /// <summary>Replaces the upgrade when it still has <c>run.Version</c>; <see langword="null"/> otherwise.</summary>
    Task<UpgradeRun?> TryUpdateAsync(UpgradeRun run, CancellationToken ct);

    Task<UpgradeRun?> GetLatestAsync(ConnectionId connection, CancellationToken ct);

    Task<IReadOnlyList<UpgradeRun>> ListOpenAsync(CancellationToken ct);

    /// <summary>The finished upgrades whose secrets are not yet deleted.</summary>
    Task<IReadOnlyList<UpgradeRun>> ListSecretsPendingAsync(CancellationToken ct);

    /// <summary>
    /// Writes the connection and its upgrade together, or neither: at any instant the stored connection and the phase agree about
    /// the version that runs.
    /// </summary>
    Task<(Connection Connection, UpgradeRun Run)?> TrySwitchAsync(Connection connection, long expectedVersion, UpgradeRun run, CancellationToken ct);
}

internal sealed class ConnectionUpgradeRecord
{
    public Guid Id { get; set; }

    public Guid ConnectionId { get; set; }

    public string FromVersion { get; set; } = string.Empty;

    public string ToVersion { get; set; } = string.Empty;

    public string Phase { get; set; } = string.Empty;

    public string? Reason { get; set; }

    public Guid? StartedBy { get; set; }

    public DateTimeOffset StartedAt { get; set; }

    public DateTimeOffset? FinishedAt { get; set; }

    public string? OldSettings { get; set; }

    public string OldSecrets { get; set; } = "{}";

    public string NewSecrets { get; set; } = "{}";

    public string Store { get; set; } = "{}";

    public int Starts { get; set; }

    public bool Connected { get; set; }

    public bool CancelRequested { get; set; }

    public DateTimeOffset? EventsMissingSince { get; set; }

    public bool OldDegraded { get; set; }

    public int OrderlyStops { get; set; }

    public bool InstanceAbandoned { get; set; }

    public bool SecretsPending { get; set; }

    public long RunVersion { get; set; }

    public static UpgradeRun ToRun(ConnectionUpgradeRecord r)
    {
        JsonElement? settings = null;
        if (r.OldSettings is { } text)
        {
            using var document = JsonDocument.Parse(text);
            settings = document.RootElement.Clone();
        }

        return new UpgradeRun(r.Id, Kernel.Ids.ConnectionId.From(r.ConnectionId), SemVersion.Parse(r.FromVersion).Value, SemVersion.Parse(r.ToVersion).Value,
            Enum.Parse<UpgradePhase>(r.Phase), r.StartedAt)
        {
            Reason = ConnectionColumns.ParseReason(r.Reason),
            StartedBy = r.StartedBy is { } by ? UserId.From(by) : null,
            FinishedAt = r.FinishedAt,
            OldSettings = settings,
            OldSecrets = ConnectionColumns.ParseSecrets(r.OldSecrets),
            NewSecrets = ConnectionColumns.ParseSecrets(r.NewSecrets),
            Store = JsonSerializer.Deserialize<Dictionary<string, byte[]>>(r.Store)!,
            Starts = r.Starts,
            Connected = r.Connected,
            CancelRequested = r.CancelRequested,
            EventsMissingSince = r.EventsMissingSince,
            OldDegraded = r.OldDegraded,
            OrderlyStops = r.OrderlyStops,
            InstanceAbandoned = r.InstanceAbandoned,
            SecretsPending = r.SecretsPending,
            Version = r.RunVersion,
        };
    }

    public void Fill(UpgradeRun run)
    {
        ConnectionId = run.Connection.Value;
        FromVersion = run.From.ToString();
        ToVersion = run.To.ToString();
        Phase = run.Phase.ToString();
        Reason = ConnectionColumns.ReasonJson(run.Reason);
        StartedBy = run.StartedBy?.Value;
        StartedAt = run.StartedAt.ToUniversalTime();
        FinishedAt = run.FinishedAt?.ToUniversalTime();
        OldSettings = run.OldSettings?.GetRawText();
        OldSecrets = ConnectionColumns.SecretsJson(run.OldSecrets);
        NewSecrets = ConnectionColumns.SecretsJson(run.NewSecrets);
        Store = JsonSerializer.Serialize(run.Store);
        Starts = run.Starts;
        Connected = run.Connected;
        CancelRequested = run.CancelRequested;
        EventsMissingSince = run.EventsMissingSince?.ToUniversalTime();
        OldDegraded = run.OldDegraded;
        OrderlyStops = run.OrderlyStops;
        InstanceAbandoned = run.InstanceAbandoned;
        SecretsPending = run.SecretsPending;
        RunVersion = run.Version;
    }
}

internal sealed partial class EfConnectionRepository : IConnectionUpgradeRepository
{
    private const string UniqueViolation = "23505";

    public async Task<IReadOnlyList<UpgradeRun>> ListSecretsPendingAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var records = await db.ConnectionUpgrades.AsNoTracking().Where(u => u.FinishedAt != null && u.SecretsPending).ToListAsync(ct).ConfigureAwait(false);
        return [.. records.Select(ConnectionUpgradeRecord.ToRun)];
    }

    public async Task<bool> TryInsertAsync(UpgradeRun run, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var record = new ConnectionUpgradeRecord { Id = run.Id };
        record.Fill(run);
        db.ConnectionUpgrades.Add(record);
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch (DbUpdateException ex) when (ex.InnerException is DbException { SqlState: UniqueViolation })
        {
            // The unique index of open upgrades: another one is under way. Any other failure is an error of its own.
            return false;
        }
    }

    public async Task<UpgradeRun?> TryUpdateAsync(UpgradeRun run, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var record = await db.ConnectionUpgrades.AsTracking().FirstOrDefaultAsync(u => u.Id == run.Id, ct).ConfigureAwait(false);
        if (record is null || record.RunVersion != run.Version)
        {
            return null;
        }

        var next = run with { Version = run.Version + 1 };
        record.Fill(next);
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (StorageException)
        {
            // Written by someone else between the read and this save.
            return null;
        }

        return next;
    }

    public async Task<UpgradeRun?> GetLatestAsync(ConnectionId connection, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var record = await db.ConnectionUpgrades.AsNoTracking().Where(u => u.ConnectionId == connection.Value)
            .OrderByDescending(u => u.StartedAt).ThenByDescending(u => u.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return record is null ? null : ConnectionUpgradeRecord.ToRun(record);
    }

    public async Task<IReadOnlyList<UpgradeRun>> ListOpenAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var records = await db.ConnectionUpgrades.AsNoTracking().Where(u => u.FinishedAt == null).ToListAsync(ct).ConfigureAwait(false);
        return [.. records.Select(ConnectionUpgradeRecord.ToRun)];
    }

    public async Task<(Connection Connection, UpgradeRun Run)?> TrySwitchAsync(Connection connection, long expectedVersion, UpgradeRun run, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var row = await db.Connections.AsTracking().FirstOrDefaultAsync(c => c.Id == connection.Id.Value, ct).ConfigureAwait(false);
        var record = await db.ConnectionUpgrades.AsTracking().FirstOrDefaultAsync(u => u.Id == run.Id, ct).ConfigureAwait(false);
        if (row is null || record is null || row.RowVersion != expectedVersion || record.RunVersion != run.Version)
        {
            return null;
        }

        var next = run with { Version = run.Version + 1 };
        ConnectionColumns.Fill(row, connection);
        record.Fill(next);
        try
        {
            // One SaveChanges is one transaction.
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (StorageException)
        {
            return null;
        }

        return (ConnectionColumns.ToConnection(row), next);
    }
}

internal sealed partial class InMemoryConnectionRepository : IConnectionUpgradeRepository
{
    private readonly List<UpgradeRun> _upgrades = [];

    public Task<bool> TryInsertAsync(UpgradeRun run, CancellationToken ct)
    {
        lock (_lock)
        {
            if (_upgrades.Any(u => u.Connection == run.Connection && u.FinishedAt is null))
            {
                return Task.FromResult(false);
            }

            _upgrades.Add(run);
            return Task.FromResult(true);
        }
    }

    public Task<UpgradeRun?> TryUpdateAsync(UpgradeRun run, CancellationToken ct)
    {
        lock (_lock)
        {
            var index = _upgrades.FindIndex(u => u.Id == run.Id);
            if (index < 0 || _upgrades[index].Version != run.Version)
            {
                return Task.FromResult<UpgradeRun?>(null);
            }

            return Task.FromResult<UpgradeRun?>(_upgrades[index] = run with { Version = run.Version + 1 });
        }
    }

    public Task<UpgradeRun?> GetLatestAsync(ConnectionId connection, CancellationToken ct)
    {
        lock (_lock)
        {
            return Task.FromResult(_upgrades.LastOrDefault(u => u.Connection == connection));
        }
    }

    public Task<IReadOnlyList<UpgradeRun>> ListSecretsPendingAsync(CancellationToken ct)
    {
        lock (_lock)
        {
            return Task.FromResult<IReadOnlyList<UpgradeRun>>([.. _upgrades.Where(u => u.FinishedAt is not null && u.SecretsPending)]);
        }
    }

    /// <summary>How many upgrades are under way, for tests that watch.</summary>
    public int OpenUpgrades()
    {
        lock (_lock)
        {
            return _upgrades.Count(u => u.FinishedAt is null);
        }
    }

    /// <summary>The newest upgrade, for tests that poll.</summary>
    public UpgradeRun? Latest(ConnectionId connection)
    {
        lock (_lock)
        {
            return _upgrades.LastOrDefault(u => u.Connection == connection);
        }
    }

    public Task<IReadOnlyList<UpgradeRun>> ListOpenAsync(CancellationToken ct)
    {
        lock (_lock)
        {
            return Task.FromResult<IReadOnlyList<UpgradeRun>>([.. _upgrades.Where(u => u.FinishedAt is null)]);
        }
    }

    public Task<(Connection Connection, UpgradeRun Run)?> TrySwitchAsync(Connection connection, long expectedVersion, UpgradeRun run, CancellationToken ct)
    {
        lock (_lock)
        {
            var index = _upgrades.FindIndex(u => u.Id == run.Id);
            if (index < 0 || _upgrades[index].Version != run.Version || !_connections.TryGetValue(connection.Id, out var stored) || stored.Version != expectedVersion)
            {
                return Task.FromResult<(Connection, UpgradeRun)?>(null);
            }

            var saved = _connections[connection.Id] = connection with { Version = expectedVersion + 1 };
            return Task.FromResult<(Connection, UpgradeRun)?>((saved, _upgrades[index] = run with { Version = run.Version + 1 }));
        }
    }
}

[DbContext(typeof(IntegrationsPostgresDbContext))]
[Migration("20261224000000_ConnectionUpgrades")]
internal sealed class ConnectionUpgradesMigration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "connection_upgrades",
            schema: "wp_integrations",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                connection_id = table.Column<Guid>(type: "uuid", nullable: false),
                from_version = table.Column<string>(type: "text", nullable: false),
                to_version = table.Column<string>(type: "text", nullable: false),
                phase = table.Column<string>(type: "text", nullable: false),
                reason = table.Column<string>(type: "jsonb", nullable: true),
                started_by = table.Column<Guid>(type: "uuid", nullable: true),
                started_at = table.Column<DateTimeOffset>(type: "timestamp(3) with time zone", nullable: false),
                finished_at = table.Column<DateTimeOffset>(type: "timestamp(3) with time zone", nullable: true),
                old_settings = table.Column<string>(type: "jsonb", nullable: true),
                old_secrets = table.Column<string>(type: "jsonb", nullable: false),
                new_secrets = table.Column<string>(type: "jsonb", nullable: false),
                store = table.Column<string>(type: "jsonb", nullable: false),
                starts = table.Column<int>(type: "integer", nullable: false),
                connected = table.Column<bool>(type: "boolean", nullable: false),
                cancel_requested = table.Column<bool>(type: "boolean", nullable: false),
                events_missing_since = table.Column<DateTimeOffset>(type: "timestamp(3) with time zone", nullable: true),
                old_degraded = table.Column<bool>(type: "boolean", nullable: false),
                orderly_stops = table.Column<int>(type: "integer", nullable: false),
                instance_abandoned = table.Column<bool>(type: "boolean", nullable: false),
                secrets_pending = table.Column<bool>(type: "boolean", nullable: false),
                run_version = table.Column<long>(type: "bigint", nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_connection_upgrades", x => x.id);
                table.ForeignKey("fk_connection_upgrades_connections_connection_id", x => x.connection_id,
                    principalSchema: "wp_integrations", principalTable: "connections", principalColumn: "id", onDelete: ReferentialAction.Cascade);
            });
        migrationBuilder.CreateIndex(
            name: "ix_connection_upgrades_connection_id_started_at",
            schema: "wp_integrations",
            table: "connection_upgrades",
            columns: ["connection_id", "started_at"]);
        migrationBuilder.CreateIndex(
            name: "ux_connection_upgrades_open",
            schema: "wp_integrations",
            table: "connection_upgrades",
            column: "connection_id",
            unique: true,
            filter: "finished_at IS NULL");
    }

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable(name: "connection_upgrades", schema: "wp_integrations");
}
