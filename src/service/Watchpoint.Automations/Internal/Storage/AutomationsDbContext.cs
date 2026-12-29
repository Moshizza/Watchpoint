using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Watchpoint.Automations.Internal.History;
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

    public DbSet<RunRow> Runs => Set<RunRow>();

    public DbSet<RunStepRow> RunSteps => Set<RunStepRow>();

    public DbSet<HistoryPosition> History => Set<HistoryPosition>();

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

        var run = modelBuilder.Entity<RunRow>();
        run.ToTable("runs");
        run.HasKey(r => r.Id);
        run.Property(r => r.Id).ValueGeneratedNever();
        run.Property(r => r.Status).HasConversion<string>();

        var ranStep = modelBuilder.Entity<RunStepRow>();
        ranStep.ToTable("run_steps");
        ranStep.HasKey(s => new { s.RunId, s.Number });
        ranStep.HasOne<RunRow>().WithMany().HasForeignKey(s => s.RunId).OnDelete(DeleteBehavior.Cascade);

        var position = modelBuilder.Entity<HistoryPosition>();
        position.ToTable("history");
        position.HasKey(h => h.Id);
        position.Property(h => h.Id).ValueGeneratedNever();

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

/// <summary>Adds the history of the runs (AUT §7.6).</summary>
[DbContext(typeof(AutomationsPostgresDbContext))]
[Migration("20261225060000_AutomationRuns")]
internal sealed class AutomationRunsMigration : Migration
{
    private const string Schema = "wp_automations";
    private const string Time = "timestamp with time zone";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "runs",
            schema: Schema,
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                automation_id = table.Column<Guid>(type: "uuid", nullable: false),
                name = table.Column<string>(type: "text", nullable: false),
                version = table.Column<long>(type: "bigint", nullable: true),
                status = table.Column<string>(type: "text", nullable: false),
                kind = table.Column<string>(type: "text", nullable: true),
                device_id = table.Column<Guid>(type: "uuid", nullable: true),
                alarm_id = table.Column<Guid>(type: "uuid", nullable: true),
                command_id = table.Column<Guid>(type: "uuid", nullable: true),
                started_by = table.Column<Guid>(type: "uuid", nullable: true),
                requested_at = table.Column<DateTimeOffset>(type: Time, nullable: false),
                started_at = table.Column<DateTimeOffset>(type: Time, nullable: true),
                finished_at = table.Column<DateTimeOffset>(type: Time, nullable: true),
                error = table.Column<string>(type: "text", nullable: true),
                message = table.Column<string>(type: "text", nullable: true),
                message_left_out = table.Column<bool>(type: "boolean", nullable: false),
                step = table.Column<string>(type: "text", nullable: true),
                count = table.Column<int>(type: "integer", nullable: false),
                cancelled_by = table.Column<Guid>(type: "uuid", nullable: true),
            },
            constraints: table => table.PrimaryKey("pk_runs", x => x.id));
        migrationBuilder.Sql("""
            CREATE INDEX ix_runs_requested_at ON wp_automations.runs (requested_at DESC, id DESC);
            CREATE INDEX ix_runs_automation ON wp_automations.runs (automation_id, requested_at DESC, id DESC);
            CREATE INDEX ix_runs_open ON wp_automations.runs (requested_at) WHERE finished_at IS NULL;
            CREATE INDEX ix_runs_finished_at ON wp_automations.runs (finished_at);
            """);
        migrationBuilder.CreateTable(
            name: "run_steps",
            schema: Schema,
            columns: table => new
            {
                run_id = table.Column<Guid>(type: "uuid", nullable: false),
                number = table.Column<int>(type: "integer", nullable: false),
                step = table.Column<string>(type: "text", nullable: false),
                branch = table.Column<string>(type: "text", nullable: true),
                error = table.Column<string>(type: "text", nullable: true),
                started_at = table.Column<DateTimeOffset>(type: Time, nullable: false),
                completed_at = table.Column<DateTimeOffset>(type: Time, nullable: true),
                command_id = table.Column<Guid>(type: "uuid", nullable: true),
                command_group = table.Column<bool>(type: "boolean", nullable: false),
                succeeded = table.Column<int>(type: "integer", nullable: true),
                failed = table.Column<int>(type: "integer", nullable: true),
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_run_steps", x => new { x.run_id, x.number });
                table.ForeignKey("fk_run_steps_runs", x => x.run_id, principalSchema: Schema, principalTable: "runs", principalColumn: "id", onDelete: ReferentialAction.Cascade);
            });
        migrationBuilder.CreateTable(
            name: "history",
            schema: Schema,
            columns: table => new
            {
                id = table.Column<int>(type: "integer", nullable: false),
                generation = table.Column<int>(type: "integer", nullable: false),
                position = table.Column<long>(type: "bigint", nullable: false),
            },
            constraints: table => table.PrimaryKey("pk_history", x => x.id));
        migrationBuilder.Sql("INSERT INTO wp_automations.history (id, generation, position) VALUES (1, 0, 0);");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "history", schema: Schema);
        migrationBuilder.DropTable(name: "run_steps", schema: Schema);
        migrationBuilder.DropTable(name: "runs", schema: Schema);
    }
}

/// <summary>Adds since when and by whom a run is held (AUT §7.5).</summary>
[DbContext(typeof(AutomationsPostgresDbContext))]
[Migration("20261225180000_AutomationHolds")]
internal sealed class AutomationHoldsMigration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>(name: "held_at", schema: "wp_automations", table: "runs", type: "timestamp with time zone", nullable: true);
        migrationBuilder.AddColumn<Guid>(name: "held_by", schema: "wp_automations", table: "runs", type: "uuid", nullable: true);
        migrationBuilder.AddColumn<bool>(name: "in_maintenance", schema: "wp_automations", table: "runs", type: "boolean", nullable: false, defaultValue: false);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "in_maintenance", schema: "wp_automations", table: "runs");
        migrationBuilder.DropColumn(name: "held_by", schema: "wp_automations", table: "runs");
        migrationBuilder.DropColumn(name: "held_at", schema: "wp_automations", table: "runs");
    }
}

/// <summary>Adds the run of another automation that started a run (AUT §7.7).</summary>
[DbContext(typeof(AutomationsPostgresDbContext))]
[Migration("20261226060000_AutomationCallers")]
internal sealed class AutomationCallersMigration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<Guid>(name: "caller_run", schema: "wp_automations", table: "runs", type: "uuid", nullable: true);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropColumn(name: "caller_run", schema: "wp_automations", table: "runs");
}

/// <summary>Adds the pictures a step took (AUT §7.9).</summary>
[DbContext(typeof(AutomationsPostgresDbContext))]
[Migration("20261228220000_AutomationPictures")]
internal sealed class AutomationPicturesMigration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<string>(name: "pictures", schema: "wp_automations", table: "run_steps", type: "text", nullable: true);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropColumn(name: "pictures", schema: "wp_automations", table: "run_steps");
}
