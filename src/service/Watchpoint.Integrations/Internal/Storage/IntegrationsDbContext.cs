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

/// <summary>Configuration-store context of the integration runtime (schema <c>wp_integrations</c>).</summary>
internal class IntegrationsDbContext(DbContextOptions options, StorageContextInfo info) : ConfigurationDbContextBase(options, info)
{
    public const string ModuleName = "Integrations";

    public DbSet<PackageRecord> Packages => Set<PackageRecord>();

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
}
