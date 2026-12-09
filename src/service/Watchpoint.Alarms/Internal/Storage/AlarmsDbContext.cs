using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.Kernel.Ids;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Alarms.Internal.Storage;

/// <summary>Row of <c>wp_alarms.rules</c>: the rule as a JSON document, with its key and version for lookups.</summary>
internal sealed class RuleRecord
{
    public Guid Id { get; set; }

    public string Key { get; set; } = string.Empty;

    public long Version { get; set; }

    public string Document { get; set; } = "{}";

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>Row of <c>wp_alarms.rule_overrides</c>.</summary>
internal sealed class OverrideRecord
{
    public Guid Id { get; set; }

    public Guid RuleId { get; set; }

    public string Document { get; set; } = "{}";

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>Row of <c>wp_alarms.settings</c>.</summary>
internal sealed class SettingRecord
{
    public string Key { get; set; } = string.Empty;

    public string Document { get; set; } = "{}";
}

/// <summary>Configuration-store context of the alarms module (schema <c>wp_alarms</c>).</summary>
internal class AlarmsDbContext(DbContextOptions options, StorageContextInfo info) : ConfigurationDbContextBase(options, info)
{
    public const string ModuleName = "Alarms";

    public DbSet<RuleRecord> Rules => Set<RuleRecord>();

    public DbSet<OverrideRecord> Overrides => Set<OverrideRecord>();

    public DbSet<SettingRecord> Settings => Set<SettingRecord>();

    protected override void OnModuleModelCreating(ModelBuilder modelBuilder)
    {
        var rule = modelBuilder.Entity<RuleRecord>();
        rule.ToTable("rules");
        rule.HasKey(r => r.Id);
        rule.Property(r => r.Id).ValueGeneratedNever();
        rule.HasIndex(r => r.Key).IsUnique();
        var over = modelBuilder.Entity<OverrideRecord>();
        over.ToTable("rule_overrides");
        over.HasKey(o => o.Id);
        over.Property(o => o.Id).ValueGeneratedNever();
        over.HasIndex(o => o.RuleId);
        var setting = modelBuilder.Entity<SettingRecord>();
        setting.ToTable("settings");
        setting.HasKey(s => s.Key);

        if (Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) == true)
        {
            rule.Property(r => r.Document).HasColumnType("jsonb");
            over.Property(o => o.Document).HasColumnType("jsonb");
            setting.Property(s => s.Document).HasColumnType("jsonb");
        }
    }
}

/// <summary>PostgreSQL context of the alarms module (owns the migrations).</summary>
internal sealed class AlarmsPostgresDbContext(DbContextOptions options, StorageContextInfo info) : AlarmsDbContext(options, info);

[DbContext(typeof(AlarmsPostgresDbContext))]
[Migration("20261209000000_InitialAlarms")]
internal sealed class InitialAlarmsMigration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema("wp_alarms");
        migrationBuilder.CreateTable(
            name: "rules",
            schema: "wp_alarms",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                key = table.Column<string>(type: "text", nullable: false),
                version = table.Column<long>(type: "bigint", nullable: false),
                document = table.Column<string>(type: "jsonb", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp(3) with time zone", nullable: false),
            },
            constraints: table => table.PrimaryKey("pk_rules", x => x.id));
        migrationBuilder.CreateIndex(name: "ix_rules_key", schema: "wp_alarms", table: "rules", column: "key", unique: true);
        migrationBuilder.CreateTable(
            name: "rule_overrides",
            schema: "wp_alarms",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                rule_id = table.Column<Guid>(type: "uuid", nullable: false),
                document = table.Column<string>(type: "jsonb", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp(3) with time zone", nullable: false),
            },
            constraints: table => table.PrimaryKey("pk_rule_overrides", x => x.id));
        migrationBuilder.CreateIndex(name: "ix_rule_overrides_rule_id", schema: "wp_alarms", table: "rule_overrides", column: "rule_id");
        migrationBuilder.CreateTable(
            name: "settings",
            schema: "wp_alarms",
            columns: table => new
            {
                key = table.Column<string>(type: "text", nullable: false),
                document = table.Column<string>(type: "jsonb", nullable: false),
            },
            constraints: table => table.PrimaryKey("pk_settings", x => x.key));
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "settings", schema: "wp_alarms");
        migrationBuilder.DropTable(name: "rule_overrides", schema: "wp_alarms");
        migrationBuilder.DropTable(name: "rules", schema: "wp_alarms");
    }
}

/// <summary>The database store of rules, overrides and settings.</summary>
internal sealed class EfAlarmRuleStore(IDbContextFactory<AlarmsDbContext> factory, TimeProvider time) : IAlarmRuleStore
{
    public async Task<IReadOnlyList<AlarmRule>> ListRulesAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var records = await db.Rules.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
        return [.. records.Select(r => JsonSerializer.Deserialize(r.Document, AlarmJson.Info<AlarmRule>())!)];
    }

    public async Task SaveRuleAsync(AlarmRule rule, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rule);
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var record = await db.Rules.AsTracking().FirstOrDefaultAsync(r => r.Id == rule.Id.Value, ct).ConfigureAwait(false);
        if (record is null)
        {
            record = new RuleRecord { Id = rule.Id.Value };
            db.Rules.Add(record);
        }

        record.Key = rule.Key;
        record.Version = rule.Version;
        record.Document = JsonSerializer.Serialize(rule, AlarmJson.Info<AlarmRule>());
        record.UpdatedAt = time.GetUtcNow();
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task<bool> DeleteRuleAsync(AlarmRuleId id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.Overrides.Where(o => o.RuleId == id.Value).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        return await db.Rules.Where(r => r.Id == id.Value).ExecuteDeleteAsync(ct).ConfigureAwait(false) > 0;
    }

    public async Task<IReadOnlyList<RuleOverride>> ListOverridesAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var records = await db.Overrides.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
        return [.. records.Select(r => JsonSerializer.Deserialize(r.Document, AlarmJson.Info<RuleOverride>())!)];
    }

    public async Task SaveOverrideAsync(RuleOverride value, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(value);
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var record = await db.Overrides.AsTracking().FirstOrDefaultAsync(o => o.Id == value.Id, ct).ConfigureAwait(false);
        if (record is null)
        {
            record = new OverrideRecord { Id = value.Id };
            db.Overrides.Add(record);
        }

        record.RuleId = value.Rule.Value;
        record.Document = JsonSerializer.Serialize(value, AlarmJson.Info<RuleOverride>());
        record.UpdatedAt = time.GetUtcNow();
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task<bool> DeleteOverrideAsync(Guid id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Overrides.Where(o => o.Id == id).ExecuteDeleteAsync(ct).ConfigureAwait(false) > 0;
    }

    public async Task<string?> GetSettingAsync(string key, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return (await db.Settings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == key, ct).ConfigureAwait(false))?.Document;
    }

    public async Task SetSettingAsync(string key, string json, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var record = await db.Settings.AsTracking().FirstOrDefaultAsync(s => s.Key == key, ct).ConfigureAwait(false);
        if (record is null)
        {
            db.Settings.Add(new SettingRecord { Key = key, Document = json });
        }
        else
        {
            record.Document = json;
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}
