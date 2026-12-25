using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Automations.Internal.Storage;

/// <summary>Row of <c>wp_automations.definitions</c> (spec AUT §11): a published automation.</summary>
internal sealed class AutomationRecord
{
    public Guid Id { get; set; }

    public string Key { get; set; } = string.Empty;

    public string Document { get; set; } = "{}";

    public long Version { get; set; }

    /// <summary>When this version was published: a record from before cannot start it.</summary>
    public DateTimeOffset PublishedAt { get; set; }
}

/// <summary>Row of <c>wp_automations.versions</c>: a version that was published, kept while a run can still be on it.</summary>
internal sealed class AutomationVersion
{
    public Guid Id { get; set; }

    public long Version { get; set; }

    public string Document { get; set; } = "{}";

    /// <summary>When another version, or none, took its place.</summary>
    public DateTimeOffset? ReplacedAt { get; set; }
}

/// <summary>The row of <c>wp_automations.engine</c>: the snapshot of the engine.</summary>
internal sealed class EngineRow
{
    public int Id { get; set; }

    public int Generation { get; set; }

    public long Position { get; set; }

    public string State { get; set; } = "{}";
}

/// <summary>The automations, in the configuration store so that a publish writes them in its transaction (CFG §7.1).</summary>
internal class AutomationsDbContext(DbContextOptions options, StorageContextInfo info) : ConfigurationDbContextBase(options, info)
{
    public const string ModuleName = "Automations";

    public DbSet<AutomationRecord> Definitions => Set<AutomationRecord>();

    public DbSet<AutomationVersion> Versions => Set<AutomationVersion>();

    public DbSet<EngineRow> Engine => Set<EngineRow>();

    protected override void OnModuleModelCreating(ModelBuilder modelBuilder)
    {
        var definition = modelBuilder.Entity<AutomationRecord>();
        definition.ToTable("definitions");
        definition.HasKey(d => d.Id);
        definition.Property(d => d.Id).ValueGeneratedNever();
        definition.HasIndex(d => d.Key).IsUnique();

        var version = modelBuilder.Entity<AutomationVersion>();
        version.ToTable("versions");
        version.HasKey(v => new { v.Id, v.Version });

        var engine = modelBuilder.Entity<EngineRow>();
        engine.ToTable("engine");
        engine.HasKey(e => e.Id);
        engine.Property(e => e.Id).ValueGeneratedNever();

        if (Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) == true)
        {
            version.Property(v => v.Document).HasColumnType("jsonb");
            engine.Property(e => e.State).HasColumnType("jsonb");
            definition.Property(d => d.Document).HasColumnType("jsonb");
        }
    }
}

/// <summary>PostgreSQL context of the automations (owns the migrations).</summary>
internal sealed class AutomationsPostgresDbContext(DbContextOptions options, StorageContextInfo info) : AutomationsDbContext(options, info);

/// <summary>Creates the table of the published automations.</summary>
[DbContext(typeof(AutomationsPostgresDbContext))]
[Migration("20261224190000_InitialAutomations")]
internal sealed class InitialAutomationsMigration : Migration
{
    private const string Schema = "wp_automations";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(Schema);
        migrationBuilder.CreateTable(
            name: "definitions",
            schema: Schema,
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                key = table.Column<string>(type: "text", nullable: false),
                document = table.Column<string>(type: "jsonb", nullable: false),
                version = table.Column<long>(type: "bigint", nullable: false),
            },
            constraints: table => table.PrimaryKey("pk_definitions", x => x.id));
        migrationBuilder.CreateIndex(name: "ix_definitions_key", schema: Schema, table: "definitions", column: "key", unique: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable(name: "definitions", schema: Schema);
}

/// <summary>Adds when a version was published. What is there already counts as published now.</summary>
[DbContext(typeof(AutomationsPostgresDbContext))]
[Migration("20261225001000_AutomationPublishedAt")]
internal sealed class AutomationPublishedAtMigration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<DateTimeOffset>(name: "published_at", schema: "wp_automations", table: "definitions", type: "timestamp with time zone", nullable: false, defaultValueSql: "now()");

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropColumn(name: "published_at", schema: "wp_automations", table: "definitions");
}

/// <summary>Adds the versions runs can be on, and the snapshot of the engine.</summary>
[DbContext(typeof(AutomationsPostgresDbContext))]
[Migration("20261225030000_AutomationEngine")]
internal sealed class AutomationEngineMigration : Migration
{
    private const string Schema = "wp_automations";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "versions",
            schema: Schema,
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                version = table.Column<long>(type: "bigint", nullable: false),
                document = table.Column<string>(type: "jsonb", nullable: false),
                replaced_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
            },
            constraints: table => table.PrimaryKey("pk_versions", x => new { x.id, x.version }));
        migrationBuilder.Sql("INSERT INTO wp_automations.versions (id, version, document) SELECT id, version, document FROM wp_automations.definitions;");
        migrationBuilder.CreateTable(
            name: "engine",
            schema: Schema,
            columns: table => new
            {
                id = table.Column<int>(type: "integer", nullable: false),
                generation = table.Column<int>(type: "integer", nullable: false),
                position = table.Column<long>(type: "bigint", nullable: false),
                state = table.Column<string>(type: "jsonb", nullable: false),
            },
            constraints: table => table.PrimaryKey("pk_engine", x => x.id));
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "engine", schema: Schema);
        migrationBuilder.DropTable(name: "versions", schema: Schema);
    }
}
