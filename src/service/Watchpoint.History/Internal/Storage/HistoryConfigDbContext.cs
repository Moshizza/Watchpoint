using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.History.Internal.Storage;

/// <summary>Row of <c>wp_history.policy_overrides</c> (spec HIS §4, §6).</summary>
internal sealed class PolicyOverrideRecord
{
    public Guid Id { get; set; }

    public string Scope { get; set; } = string.Empty;

    public string Key { get; set; } = string.Empty;

    public string Path { get; set; } = string.Empty;

    public string Policy { get; set; } = "{}";

    public long Version { get; set; }
}

/// <summary>Row of <c>wp_history.settings</c> (spec HIS §8). Every row has the version of the settings document that wrote it.</summary>
internal sealed class RetentionRecord
{
    public string Category { get; set; } = string.Empty;

    public int RetentionDays { get; set; }

    public long Version { get; set; }
}

/// <summary>
/// The configuration of history (schema <c>wp_history</c>), in the <em>configuration</em> database so that a publish writes it in its
/// transaction (CFG §7.1). With the default store mapping that is the database of the history tables too.
/// </summary>
internal class HistoryConfigDbContext(DbContextOptions options, StorageContextInfo info) : ConfigurationDbContextBase(options, info)
{
    public const string ModuleName = "History";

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

/// <summary>
/// Gives the two configuration tables an id and a version. They exist already where the history schema (<c>history-schema.sql</c>) was created
/// first, so everything is conditional; the lock is the one the history schema takes.
/// </summary>
[DbContext(typeof(HistoryConfigPostgresDbContext))]
[Migration("20261223010000_HistoryConfiguration")]
internal sealed class HistoryConfigurationMigration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        SELECT pg_advisory_xact_lock(hashtext('wp_history_schema'));
        CREATE SCHEMA IF NOT EXISTS wp_history;
        CREATE TABLE IF NOT EXISTS wp_history.policy_overrides (
          scope  text  NOT NULL,
          key    text  NOT NULL,
          path   text  NOT NULL,
          policy jsonb NOT NULL,
          PRIMARY KEY (scope, key, path)
        );
        CREATE TABLE IF NOT EXISTS wp_history.settings (
          category       text NOT NULL,
          retention_days int  NOT NULL,
          PRIMARY KEY (category)
        );
        ALTER TABLE wp_history.policy_overrides ADD COLUMN IF NOT EXISTS id uuid NOT NULL DEFAULT gen_random_uuid();
        ALTER TABLE wp_history.policy_overrides ADD COLUMN IF NOT EXISTS version bigint NOT NULL DEFAULT 1;
        ALTER TABLE wp_history.settings ADD COLUMN IF NOT EXISTS version bigint NOT NULL DEFAULT 1;
        CREATE UNIQUE INDEX IF NOT EXISTS policy_overrides_id ON wp_history.policy_overrides (id);
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP INDEX IF EXISTS wp_history.policy_overrides_id;
        ALTER TABLE wp_history.policy_overrides DROP COLUMN IF EXISTS id, DROP COLUMN IF EXISTS version;
        ALTER TABLE wp_history.settings DROP COLUMN IF EXISTS version;
        """);
}
