using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Watchpoint.Integrations.Internal.Packages;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Integrations.Internal.Storage;

/// <summary>Row of <c>wp_integrations.packages</c> (spec IRT §6).</summary>
internal sealed class PackageRecord
{
    public string Id { get; set; } = string.Empty;

    public string Version { get; set; } = string.Empty;

    public string State { get; set; } = string.Empty;

    public string Source { get; set; } = string.Empty;

    public string? FilePath { get; set; }

    public string Problems { get; set; } = "[]";

    public bool SignedByDev { get; set; }

    public bool Enabled { get; set; } = true;

    public DateTimeOffset DiscoveredAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>Row of <c>wp_integrations.package_contents</c> (spec IRT §4.6).</summary>
internal sealed class PackageContentRecord
{
    public string Id { get; set; } = string.Empty;

    public string Version { get; set; } = string.Empty;

    public string? ManifestSha256 { get; set; }

    public string? ContentSha256 { get; set; }

    public bool Enabled { get; set; } = true;

    public DateTimeOffset? RemovedAt { get; set; }
}

/// <summary>Row of <c>wp_integrations.package_chunks</c>: the content of a version in pieces, so that it is never in memory as a whole.</summary>
internal sealed class PackageChunkRecord
{
    public string Id { get; set; } = string.Empty;

    public string Version { get; set; } = string.Empty;

    public int Seq { get; set; }

    public byte[] Bytes { get; set; } = [];
}

/// <summary>Configuration-store context of the integration runtime (schema <c>wp_integrations</c>).</summary>
internal class IntegrationsDbContext(DbContextOptions options, StorageContextInfo info) : ConfigurationDbContextBase(options, info)
{
    public const string ModuleName = "Integrations";

    public DbSet<PackageRecord> Packages => Set<PackageRecord>();

    public DbSet<PackageContentRecord> PackageContents => Set<PackageContentRecord>();

    public DbSet<PackageChunkRecord> PackageChunks => Set<PackageChunkRecord>();

    public DbSet<ConnectionRecord> Connections => Set<ConnectionRecord>();

    public DbSet<ConnectionStoreRecord> ConnectionStore => Set<ConnectionStoreRecord>();

    public DbSet<ConnectionEventRecord> ConnectionEvents => Set<ConnectionEventRecord>();

    public DbSet<ConnectionUpgradeRecord> ConnectionUpgrades => Set<ConnectionUpgradeRecord>();

    public DbSet<UpgradeBatchRecord> UpgradeBatches => Set<UpgradeBatchRecord>();

    public DbSet<HostRecord> Hosts => Set<HostRecord>();

    public DbSet<HostEventRecord> HostEvents => Set<HostEventRecord>();

    public DbSet<PairingCodeRecord> PairingCodes => Set<PairingCodeRecord>();

    public DbSet<RevokedHostCertificateRecord> RevokedHostCertificates => Set<RevokedHostCertificateRecord>();

    protected override void OnModuleModelCreating(ModelBuilder modelBuilder)
    {
        var package = modelBuilder.Entity<PackageRecord>();
        package.ToTable("packages");
        package.HasKey(p => new { p.Id, p.Version });
        var content = modelBuilder.Entity<PackageContentRecord>();
        content.ToTable("package_contents");
        content.HasKey(c => new { c.Id, c.Version });
        var chunk = modelBuilder.Entity<PackageChunkRecord>();
        chunk.ToTable("package_chunks");
        chunk.HasKey(c => new { c.Id, c.Version, c.Seq });
        var connection = modelBuilder.Entity<ConnectionRecord>();
        connection.ToTable("connections");
        connection.HasKey(c => c.Id);
        connection.Property(c => c.Id).ValueGeneratedNever();
        connection.HasIndex(c => new { c.PackageId, c.PackageVersion });

        var store = modelBuilder.Entity<ConnectionStoreRecord>();
        store.ToTable("connection_store");
        store.HasKey(s => new { s.ConnectionId, s.Key });

        var events = modelBuilder.Entity<ConnectionEventRecord>();
        events.ToTable("connection_events");
        events.HasKey(e => e.Id);
        events.Property(e => e.Id).ValueGeneratedOnAdd();
        events.HasIndex(e => new { e.ConnectionId, e.At });

        var upgrade = modelBuilder.Entity<ConnectionUpgradeRecord>();
        upgrade.ToTable("connection_upgrades");
        upgrade.HasKey(u => u.Id);
        upgrade.Property(u => u.Id).ValueGeneratedNever();
        // Compare-and-swap: a cancel, the driver, or the old and the new owner cannot both write over the same version.
        upgrade.Property(u => u.RunVersion).IsConcurrencyToken();
        upgrade.HasIndex(u => new { u.ConnectionId, u.StartedAt });
        // One upgrade of a connection at a time, whatever node asks.
        upgrade.HasIndex(u => u.ConnectionId, "ux_connection_upgrades_open").IsUnique().HasFilter("finished_at IS NULL");

        var batch = modelBuilder.Entity<UpgradeBatchRecord>();
        batch.ToTable("connection_upgrade_batches");
        batch.HasKey(b => b.Id);
        batch.Property(b => b.Id).ValueGeneratedNever();
        batch.Property(b => b.RunVersion).IsConcurrencyToken();
        batch.HasIndex(b => b.RequestedAt);

        var host = modelBuilder.Entity<HostRecord>();
        host.ToTable("hosts");
        host.HasKey(h => h.Id);
        host.Property(h => h.Id).ValueGeneratedNever();

        var hostEvents = modelBuilder.Entity<HostEventRecord>();
        hostEvents.ToTable("host_events");
        hostEvents.HasKey(e => e.Id);
        hostEvents.Property(e => e.Id).ValueGeneratedOnAdd();
        hostEvents.HasIndex(e => new { e.HostId, e.At });

        var pairingCodes = modelBuilder.Entity<PairingCodeRecord>();
        pairingCodes.ToTable("host_pairing_codes");
        pairingCodes.HasKey(c => c.CodeHash);

        var revoked = modelBuilder.Entity<RevokedHostCertificateRecord>();
        revoked.ToTable("revoked_host_certificates");
        revoked.HasKey(c => c.Thumbprint);

        if (Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) == true)
        {
            package.Property(p => p.Problems).HasColumnType("jsonb");
            connection.Property(c => c.Settings).HasColumnType("jsonb");
            connection.Property(c => c.Secrets).HasColumnType("jsonb");
            upgrade.Property(u => u.Reason).HasColumnType("jsonb");
            upgrade.Property(u => u.OldSettings).HasColumnType("jsonb");
            upgrade.Property(u => u.OldSecrets).HasColumnType("jsonb");
            upgrade.Property(u => u.NewSecrets).HasColumnType("jsonb");
            upgrade.Property(u => u.Store).HasColumnType("jsonb");
            batch.Property(b => b.Items).HasColumnType("jsonb");
            batch.Property(b => b.Neighbours).HasColumnType("jsonb");
            batch.Property(b => b.Reason).HasColumnType("jsonb");
            events.Property(e => e.Reason).HasColumnType("jsonb");
            hostEvents.Property(e => e.Details).HasColumnType("jsonb");
        }
    }
}

/// <summary>PostgreSQL context of the integration runtime (owns the migrations).</summary>
internal sealed class IntegrationsPostgresDbContext(DbContextOptions options, StorageContextInfo info) : IntegrationsDbContext(options, info);

[DbContext(typeof(IntegrationsPostgresDbContext))]
[Migration("20261110000000_InitialIntegrations")]
internal sealed class InitialIntegrationsMigration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema("wp_integrations");
        migrationBuilder.CreateTable(
            name: "packages",
            schema: "wp_integrations",
            columns: table => new
            {
                id = table.Column<string>(type: "text", nullable: false),
                version = table.Column<string>(type: "text", nullable: false),
                state = table.Column<string>(type: "text", nullable: false),
                source = table.Column<string>(type: "text", nullable: false),
                file_path = table.Column<string>(type: "text", nullable: true),
                problems = table.Column<string>(type: "jsonb", nullable: false),
                signed_by_dev = table.Column<bool>(type: "boolean", nullable: false),
                enabled = table.Column<bool>(type: "boolean", nullable: false),
                discovered_at = table.Column<DateTimeOffset>(type: "timestamp(3) with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp(3) with time zone", nullable: false),
            },
            constraints: table => table.PrimaryKey("pk_packages", x => new { x.id, x.version }));
    }

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable(name: "packages", schema: "wp_integrations");
}

[DbContext(typeof(IntegrationsPostgresDbContext))]
[Migration("20261226000000_PackageContents")]
internal sealed class PackageContentsMigration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "package_contents",
            schema: "wp_integrations",
            columns: table => new
            {
                id = table.Column<string>(type: "text", nullable: false),
                version = table.Column<string>(type: "text", nullable: false),
                manifest_sha256 = table.Column<string>(type: "text", nullable: true),
                content_sha256 = table.Column<string>(type: "text", nullable: true),
                enabled = table.Column<bool>(type: "boolean", nullable: false),
                removed_at = table.Column<DateTimeOffset>(type: "timestamp(3) with time zone", nullable: true),
            },
            constraints: table => table.PrimaryKey("pk_package_contents", x => new { x.id, x.version }));
        migrationBuilder.CreateTable(
            name: "package_chunks",
            schema: "wp_integrations",
            columns: table => new
            {
                id = table.Column<string>(type: "text", nullable: false),
                version = table.Column<string>(type: "text", nullable: false),
                seq = table.Column<int>(type: "integer", nullable: false),
                bytes = table.Column<byte[]>(type: "bytea", nullable: false),
            },
            constraints: table => table.PrimaryKey("pk_package_chunks", x => new { x.id, x.version, x.seq }));
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "package_chunks", schema: "wp_integrations");
        migrationBuilder.DropTable(name: "package_contents", schema: "wp_integrations");
    }
}

/// <summary>Package states in the configuration store.</summary>
internal sealed class EfPackageStore(IDbContextFactory<IntegrationsDbContext> factory, TimeProvider time) : IPackageStore
{
    public async Task<IReadOnlyList<PackageRow>> ListAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var records = await db.Packages.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
        return [.. records.Select(r => new PackageRow(r.Id, r.Version, r.State, r.Source, r.FilePath, r.Problems, r.SignedByDev, r.Enabled, r.DiscoveredAt))];
    }

    public async Task SaveAsync(PackageRow row, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        // The storage layer defaults to no-tracking queries: track this one so that the update is saved.
        var record = await db.Packages.AsTracking().FirstOrDefaultAsync(p => p.Id == row.Id && p.Version == row.Version, ct).ConfigureAwait(false);
        if (record is null)
        {
            record = new PackageRecord { Id = row.Id, Version = row.Version };
            db.Packages.Add(record);
        }

        record.State = row.State;
        record.Source = row.Source;
        record.FilePath = row.FilePath;
        record.Problems = row.Problems;
        record.SignedByDev = row.SignedByDev;
        record.Enabled = row.Enabled;
        record.DiscoveredAt = row.DiscoveredAt.ToUniversalTime();
        record.UpdatedAt = time.GetUtcNow();
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    private const int ChunkBytes = 4 * 1024 * 1024;

    public async Task<IReadOnlyList<SharedPackage>> ListSharedAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var records = await db.PackageContents.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
        return [.. records.Select(Shared)];
    }

    public async Task<SharedPackage> ShareAsync(string id, string version, string manifestSha256, Stream content, bool enabled, bool revive,
        CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var record = await db.PackageContents.AsTracking().FirstOrDefaultAsync(c => c.Id == id && c.Version == version, ct).ConfigureAwait(false);
            if (record is not null && Stands(record, revive))
            {
                return Shared(record);
            }

            content.Position = 0;
            var strategy = db.Database.CreateExecutionStrategy();
            try
            {
                return await strategy.ExecuteAsync(async () =>
                {
                    content.Position = 0;
                    db.ChangeTracker.Clear();
                    await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

                    // Locks the row, so that two who bring a removed version back write one after the other: the first content wins.
                    await db.PackageContents.Where(c => c.Id == id && c.Version == version)
                        .ExecuteUpdateAsync(set => set.SetProperty(c => c.Enabled, c => c.Enabled), ct).ConfigureAwait(false);
                    var row = await db.PackageContents.AsTracking().FirstOrDefaultAsync(c => c.Id == id && c.Version == version, ct).ConfigureAwait(false);
                    if (row is null)
                    {
                        row = new PackageContentRecord { Id = id, Version = version, Enabled = enabled };
                        db.PackageContents.Add(row);
                    }
                    else if (Stands(row, revive))
                    {
                        return Shared(row);
                    }
                    else if (row.RemovedAt is not null)
                    {
                        row.Enabled = enabled;
                    }

                    // The row first: another node that stores the same version waits on its key, and then finds it.
                    row.ManifestSha256 = manifestSha256;
                    row.RemovedAt = null;
                    await db.SaveChangesAsync(ct).ConfigureAwait(false);
                    await db.PackageChunks.Where(c => c.Id == id && c.Version == version).ExecuteDeleteAsync(ct).ConfigureAwait(false);
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    var buffer = new byte[ChunkBytes];
                    for (var seq = 0; ; seq++)
                    {
                        var read = await content.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false);
                        if (read == 0)
                        {
                            break;
                        }

                        hash.AppendData(buffer, 0, read);
                        var piece = db.PackageChunks.Add(new PackageChunkRecord { Id = id, Version = version, Seq = seq, Bytes = buffer.AsSpan(0, read).ToArray() });
                        await db.SaveChangesAsync(ct).ConfigureAwait(false);
                        piece.State = EntityState.Detached;
                    }

                    var stored = db.PackageContents.Attach(row);
                    row.ContentSha256 = Convert.ToHexStringLower(hash.GetHashAndReset());
                    stored.Property(r => r.ContentSha256).IsModified = true;
                    await db.SaveChangesAsync(ct).ConfigureAwait(false);
                    await transaction.CommitAsync(ct).ConfigureAwait(false);
                    return Shared(row) with { StoredNow = true };
                }).ConfigureAwait(false);
            }
            catch (DbUpdateException) when (attempt == 0)
            {
                // Another node inserted the row first: read what it stored.
            }
        }
    }

    public async Task CopyContentAsync(string id, string version, Stream destination, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var expected = await db.PackageContents.AsNoTracking().Where(c => c.Id == id && c.Version == version).Select(c => c.ContentSha256)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (var seq = 0; ; seq++)
        {
            var bytes = await db.PackageChunks.AsNoTracking().Where(c => c.Id == id && c.Version == version && c.Seq == seq).Select(c => c.Bytes)
                .FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (bytes is null)
            {
                break;
            }

            hash.AppendData(bytes);
            await destination.WriteAsync(bytes, ct).ConfigureAwait(false);
        }

        if (expected is null || Convert.ToHexStringLower(hash.GetHashAndReset()) != expected)
        {
            throw new InvalidDataException($"The stored content of {id} {version} is missing or does not match its hash.");
        }
    }

    public async Task SetEnabledAsync(string id, string version, bool enabled, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        if (await db.PackageContents.Where(c => c.Id == id && c.Version == version)
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.Enabled, enabled), ct).ConfigureAwait(false) == 0)
        {
            db.PackageContents.Add(new PackageContentRecord { Id = id, Version = version, Enabled = enabled });
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
    }

    public async Task RemoveAsync(string id, string version, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var now = time.GetUtcNow();
        await db.PackageContents.Where(c => c.Id == id && c.Version == version)
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.RemovedAt, (DateTimeOffset?)now), ct).ConfigureAwait(false);
    }

    public async Task RestoreAsync(string id, string version, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.PackageContents.Where(c => c.Id == id && c.Version == version)
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.RemovedAt, (DateTimeOffset?)null), ct).ConfigureAwait(false);
    }

    public async Task PurgeAsync(string id, string version, DateTimeOffset removedBefore, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var limit = removedBefore.ToUniversalTime();
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

            // The row first, which locks it: a version brought back meanwhile keeps its content.
            if (await db.PackageContents.Where(c => c.Id == id && c.Version == version && c.RemovedAt < limit)
                .ExecuteUpdateAsync(set => set.SetProperty(c => c.ManifestSha256, (string?)null).SetProperty(c => c.ContentSha256, (string?)null), ct)
                .ConfigureAwait(false) > 0)
            {
                await db.PackageChunks.Where(c => c.Id == id && c.Version == version).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            }

            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    /// <summary>Whether what is stored stays: content in force, or a removal that only an upload takes back.</summary>
    private static bool Stands(PackageContentRecord record, bool revive) => record.RemovedAt is null ? record.ManifestSha256 is not null : !revive;

    private static SharedPackage Shared(PackageContentRecord r) => new(r.Id, r.Version, r.ManifestSha256, r.ContentSha256, r.Enabled, r.RemovedAt);
}
