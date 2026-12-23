using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.History.Internal.Storage;

/// <summary>Row of <c>wp_historyconfig.policy_overrides</c> (spec HIS §4, §6).</summary>
internal sealed class PolicyOverrideRecord
{
    public Guid Id { get; set; }

    public string Scope { get; set; } = string.Empty;

    public string Key { get; set; } = string.Empty;

    public string Path { get; set; } = string.Empty;

    public string Policy { get; set; } = "{}";

    public long Version { get; set; }
}

/// <summary>Row of <c>wp_historyconfig.settings</c> (spec HIS §8). Every row has the version of the settings document that wrote it.</summary>
internal sealed class RetentionRecord
{
    public string Category { get; set; } = string.Empty;

    public int RetentionDays { get; set; }

    public long Version { get; set; }
}

/// <summary>
/// The configuration of history, in the configuration store so that a publish writes it in its transaction (CFG §7.1). It has a schema of its
/// own (<c>wp_historyconfig</c>): <c>wp_history</c> belongs to the history store, which may be another database.
/// </summary>
internal class HistoryConfigDbContext(DbContextOptions options, StorageContextInfo info) : ConfigurationDbContextBase(options, info)
{
    public const string ModuleName = "HistoryConfig";

    public DbSet<PolicyOverrideRecord> PolicyOverrides => Set<PolicyOverrideRecord>();

    public DbSet<RetentionRecord> Settings => Set<RetentionRecord>();

    protected override void OnModuleModelCreating(ModelBuilder modelBuilder)
    {
        var policy = modelBuilder.Entity<PolicyOverrideRecord>();
        policy.ToTable("policy_overrides");
        policy.HasKey(p => p.Id);
        policy.Property(p => p.Id).ValueGeneratedNever();
        policy.HasIndex(p => new { p.Scope, p.Key, p.Path }).IsUnique();
        var setting = modelBuilder.Entity<RetentionRecord>();
        setting.ToTable("settings");
        setting.HasKey(s => s.Category);

        if (Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) == true)
        {
            policy.Property(p => p.Policy).HasColumnType("jsonb");
        }
    }
}

/// <summary>PostgreSQL context of the history configuration (owns the migrations).</summary>
internal sealed class HistoryConfigPostgresDbContext(DbContextOptions options, StorageContextInfo info) : HistoryConfigDbContext(options, info);

/// <summary>Creates the tables, and takes over what an administrator wrote by hand in the tables of the history store (same database only).</summary>
[DbContext(typeof(HistoryConfigPostgresDbContext))]
[Migration("20261223010000_InitialHistoryConfig")]
internal sealed class InitialHistoryConfigMigration : Migration
{
    private const string Schema = "wp_historyconfig";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(Schema);
        migrationBuilder.CreateTable(
            name: "policy_overrides",
            schema: Schema,
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                scope = table.Column<string>(type: "text", nullable: false),
                key = table.Column<string>(type: "text", nullable: false),
                path = table.Column<string>(type: "text", nullable: false),
                policy = table.Column<string>(type: "jsonb", nullable: false),
                version = table.Column<long>(type: "bigint", nullable: false),
            },
            constraints: table => table.PrimaryKey("pk_policy_overrides", x => x.id));
        migrationBuilder.CreateIndex(name: "ix_policy_overrides_scope_key_path", schema: Schema, table: "policy_overrides", columns: ["scope", "key", "path"], unique: true);
        migrationBuilder.CreateTable(
            name: "settings",
            schema: Schema,
            columns: table => new
            {
                category = table.Column<string>(type: "text", nullable: false),
                retention_days = table.Column<int>(type: "integer", nullable: false),
                version = table.Column<long>(type: "bigint", nullable: false),
            },
            constraints: table => table.PrimaryKey("pk_settings", x => x.category));
        migrationBuilder.Sql("""
            DO $$
            BEGIN
              IF to_regclass('wp_history.policy_overrides') IS NOT NULL THEN
                INSERT INTO wp_historyconfig.policy_overrides (id, scope, key, path, policy, version)
                  SELECT gen_random_uuid(), scope, key, path, policy, 1 FROM wp_history.policy_overrides;
              END IF;
              IF to_regclass('wp_history.settings') IS NOT NULL THEN
                INSERT INTO wp_historyconfig.settings (category, retention_days, version) SELECT category, retention_days, 1 FROM wp_history.settings;
              END IF;
            END $$;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "policy_overrides", schema: Schema);
        migrationBuilder.DropTable(name: "settings", schema: Schema);
    }
}
