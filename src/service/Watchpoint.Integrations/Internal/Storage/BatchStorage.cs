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

/// <summary>One connection of a stored batch.</summary>
internal sealed record BatchItem(Guid Connection, UpgradeItemStatus Status)
{
    /// <summary>Gets the id of its upgrade, chosen before the upgrade is recorded so that a crash in between is taken up again.</summary>
    public Guid? Run { get; init; }

    public bool WasConnected { get; init; }

    /// <summary>Gets the settings the upgrade would have set when it was requested (never a secret).</summary>
    public string? Requested { get; init; }

    /// <summary>Gets the ids of the secrets stored with a request, until they are handed to the upgrade or deleted.</summary>
    public Dictionary<string, Guid> Secrets { get; init; } = [];
}

/// <summary>A bulk upgrade or a request for one, as stored (IRT §11).</summary>
internal sealed record BatchRun(Guid Id, PackageId Package, SemVersion To, UpgradeBatchStatus Status, IReadOnlyList<BatchItem> Items, UserId RequestedBy, DateTimeOffset RequestedAt)
{
    public UserId? ApprovedBy { get; init; }

    public DateTimeOffset? ExpiresAt { get; init; }

    public Guid? StoppedAt { get; init; }

    public Message? Reason { get; init; }

    public DateTimeOffset? NextAt { get; init; }

    public DateTimeOffset? FinishedAt { get; init; }

    public bool CancelRequested { get; init; }

    /// <summary>Gets the connections outside the batch that share an isolated host with one in it and were connected.</summary>
    public IReadOnlyList<Guid> Neighbours { get; init; } = [];

    public long Version { get; init; } = 1;

    /// <summary>Gets a value indicating whether the batch ended and still holds secrets to delete.</summary>
    public bool SecretsPending => FinishedAt is not null && Items.Any(i => i.Secrets.Count > 0);

    public UpgradeBatch ToBatch() => new(Id, To, Status, [.. Items.Select(i => new UpgradeBatchItem(ConnectionId.From(i.Connection), i.Status))], RequestedBy, RequestedAt)
    {
        ApprovedBy = ApprovedBy,
        ExpiresAt = ExpiresAt,
        StoppedAt = StoppedAt is { } at ? ConnectionId.From(at) : null,
        Reason = Reason,
        NextAt = NextAt,
        FinishedAt = FinishedAt,
    };
}

internal interface IUpgradeBatchRepository
{
    Task InsertBatchAsync(BatchRun batch, CancellationToken ct);

    /// <summary>Replaces the batch when it still has <c>batch.Version</c>; <see langword="null"/> otherwise (another node moved it).</summary>
    Task<BatchRun?> TryUpdateBatchAsync(BatchRun batch, CancellationToken ct);

    Task<BatchRun?> GetBatchRunAsync(Guid id, CancellationToken ct);

    /// <summary>The newest batches, at most 100.</summary>
    Task<IReadOnlyList<BatchRun>> ListBatchRunsAsync(UpgradeBatchStatus? status, CancellationToken ct);

    /// <summary>The batches that are not finished, or still hold secrets to delete.</summary>
    Task<IReadOnlyList<BatchRun>> ListOpenBatchesAsync(CancellationToken ct);
}

internal sealed class UpgradeBatchRecord
{
    public Guid Id { get; set; }

    public string PackageId { get; set; } = string.Empty;

    public string ToVersion { get; set; } = string.Empty;

    public string Status { get; set; } = string.Empty;

    public string Items { get; set; } = "[]";

    public string Neighbours { get; set; } = "[]";

    public Guid RequestedBy { get; set; }

    public DateTimeOffset RequestedAt { get; set; }

    public Guid? ApprovedBy { get; set; }

    public DateTimeOffset? ExpiresAt { get; set; }

    public Guid? StoppedAt { get; set; }

    public string? Reason { get; set; }

    public DateTimeOffset? NextAt { get; set; }

    public DateTimeOffset? FinishedAt { get; set; }

    public bool CancelRequested { get; set; }

    public bool Open { get; set; }

    public long RunVersion { get; set; }

    public static BatchRun ToRun(UpgradeBatchRecord r) => new(r.Id, Kernel.Ids.PackageId.FromTrusted(r.PackageId), SemVersion.Parse(r.ToVersion).Value, Enum.Parse<UpgradeBatchStatus>(r.Status),
        JsonSerializer.Deserialize<List<BatchItem>>(r.Items)!, UserId.From(r.RequestedBy), r.RequestedAt)
    {
        Neighbours = JsonSerializer.Deserialize<List<Guid>>(r.Neighbours)!,
        ApprovedBy = r.ApprovedBy is { } approver ? UserId.From(approver) : null,
        ExpiresAt = r.ExpiresAt,
        StoppedAt = r.StoppedAt,
        Reason = ConnectionColumns.ParseReason(r.Reason),
        NextAt = r.NextAt,
        FinishedAt = r.FinishedAt,
        CancelRequested = r.CancelRequested,
        Version = r.RunVersion,
    };

    public void Fill(BatchRun batch)
    {
        PackageId = batch.Package.Value;
        ToVersion = batch.To.ToString();
        Status = batch.Status.ToString();
        Items = JsonSerializer.Serialize(batch.Items);
        Neighbours = JsonSerializer.Serialize(batch.Neighbours);
        RequestedBy = batch.RequestedBy.Value;
        RequestedAt = batch.RequestedAt.ToUniversalTime();
        ApprovedBy = batch.ApprovedBy?.Value;
        ExpiresAt = batch.ExpiresAt?.ToUniversalTime();
        StoppedAt = batch.StoppedAt;
        Reason = ConnectionColumns.ReasonJson(batch.Reason);
        NextAt = batch.NextAt?.ToUniversalTime();
        FinishedAt = batch.FinishedAt?.ToUniversalTime();
        CancelRequested = batch.CancelRequested;
        Open = batch.FinishedAt is null || batch.SecretsPending;
        RunVersion = batch.Version;
    }
}

internal sealed partial class EfConnectionRepository : IUpgradeBatchRepository
{
    public async Task InsertBatchAsync(BatchRun batch, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var record = new UpgradeBatchRecord { Id = batch.Id };
        record.Fill(batch);
        db.UpgradeBatches.Add(record);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task<BatchRun?> TryUpdateBatchAsync(BatchRun batch, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var record = await db.UpgradeBatches.AsTracking().FirstOrDefaultAsync(b => b.Id == batch.Id, ct).ConfigureAwait(false);
        if (record is null || record.RunVersion != batch.Version)
        {
            return null;
        }

        var next = batch with { Version = batch.Version + 1 };
        record.Fill(next);
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (StorageException)
        {
            return null;
        }

        return next;
    }

    public async Task<BatchRun?> GetBatchRunAsync(Guid id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var record = await db.UpgradeBatches.AsNoTracking().FirstOrDefaultAsync(b => b.Id == id, ct).ConfigureAwait(false);
        return record is null ? null : UpgradeBatchRecord.ToRun(record);
    }

    public async Task<IReadOnlyList<BatchRun>> ListBatchRunsAsync(UpgradeBatchStatus? status, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var text = status?.ToString();
        var records = await db.UpgradeBatches.AsNoTracking().Where(b => text == null || b.Status == text)
            .OrderByDescending(b => b.RequestedAt).ThenByDescending(b => b.Id).Take(100).ToListAsync(ct).ConfigureAwait(false);
        return [.. records.Select(UpgradeBatchRecord.ToRun)];
    }

    public async Task<IReadOnlyList<BatchRun>> ListOpenBatchesAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var records = await db.UpgradeBatches.AsNoTracking().Where(b => b.Open).ToListAsync(ct).ConfigureAwait(false);
        return [.. records.Select(UpgradeBatchRecord.ToRun)];
    }
}

internal sealed partial class InMemoryConnectionRepository : IUpgradeBatchRepository
{
    private readonly List<BatchRun> _batches = [];

    public Task InsertBatchAsync(BatchRun batch, CancellationToken ct)
    {
        lock (_lock)
        {
            _batches.Add(batch);
        }

        return Task.CompletedTask;
    }

    public Task<BatchRun?> TryUpdateBatchAsync(BatchRun batch, CancellationToken ct)
    {
        lock (_lock)
        {
            var index = _batches.FindIndex(b => b.Id == batch.Id);
            if (index < 0 || _batches[index].Version != batch.Version)
            {
                return Task.FromResult<BatchRun?>(null);
            }

            return Task.FromResult<BatchRun?>(_batches[index] = batch with { Version = batch.Version + 1 });
        }
    }

    public Task<BatchRun?> GetBatchRunAsync(Guid id, CancellationToken ct) => Task.FromResult(Batch(id));

    /// <summary>A batch, for tests that poll.</summary>
    public BatchRun? Batch(Guid id)
    {
        lock (_lock)
        {
            return _batches.FirstOrDefault(b => b.Id == id);
        }
    }

    public Task<IReadOnlyList<BatchRun>> ListBatchRunsAsync(UpgradeBatchStatus? status, CancellationToken ct)
    {
        lock (_lock)
        {
            return Task.FromResult<IReadOnlyList<BatchRun>>([.. _batches.Where(b => status is null || b.Status == status).Reverse<BatchRun>().Take(100)]);
        }
    }

    public Task<IReadOnlyList<BatchRun>> ListOpenBatchesAsync(CancellationToken ct)
    {
        lock (_lock)
        {
            return Task.FromResult<IReadOnlyList<BatchRun>>([.. _batches.Where(b => b.FinishedAt is null || b.SecretsPending)]);
        }
    }
}

[DbContext(typeof(IntegrationsPostgresDbContext))]
[Migration("20261225000000_ConnectionUpgradeBatches")]
internal sealed class ConnectionUpgradeBatchesMigration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "connection_upgrade_batches",
            schema: "wp_integrations",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                package_id = table.Column<string>(type: "text", nullable: false),
                to_version = table.Column<string>(type: "text", nullable: false),
                status = table.Column<string>(type: "text", nullable: false),
                items = table.Column<string>(type: "jsonb", nullable: false),
                neighbours = table.Column<string>(type: "jsonb", nullable: false),
                requested_by = table.Column<Guid>(type: "uuid", nullable: false),
                requested_at = table.Column<DateTimeOffset>(type: "timestamp(3) with time zone", nullable: false),
                approved_by = table.Column<Guid>(type: "uuid", nullable: true),
                expires_at = table.Column<DateTimeOffset>(type: "timestamp(3) with time zone", nullable: true),
                stopped_at = table.Column<Guid>(type: "uuid", nullable: true),
                reason = table.Column<string>(type: "jsonb", nullable: true),
                next_at = table.Column<DateTimeOffset>(type: "timestamp(3) with time zone", nullable: true),
                finished_at = table.Column<DateTimeOffset>(type: "timestamp(3) with time zone", nullable: true),
                cancel_requested = table.Column<bool>(type: "boolean", nullable: false),
                open = table.Column<bool>(type: "boolean", nullable: false),
                run_version = table.Column<long>(type: "bigint", nullable: false),
            },
            constraints: table => table.PrimaryKey("pk_connection_upgrade_batches", x => x.id));
        migrationBuilder.CreateIndex(
            name: "ix_connection_upgrade_batches_requested_at",
            schema: "wp_integrations",
            table: "connection_upgrade_batches",
            column: "requested_at");
    }

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable(name: "connection_upgrade_batches", schema: "wp_integrations");
}
