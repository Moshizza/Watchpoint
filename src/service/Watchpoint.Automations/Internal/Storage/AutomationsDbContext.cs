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

/// <summary>The automations, in the configuration store so that a publish writes them in its transaction (CFG §7.1).</summary>
internal class AutomationsDbContext(DbContextOptions options, StorageContextInfo info) : ConfigurationDbContextBase(options, info)
{
    public const string ModuleName = "Automations";

    public DbSet<AutomationRecord> Definitions => Set<AutomationRecord>();

    protected override void OnModuleModelCreating(ModelBuilder modelBuilder)
    {
        var definition = modelBuilder.Entity<AutomationRecord>();
        definition.ToTable("definitions");
        definition.HasKey(d => d.Id);
        definition.Property(d => d.Id).ValueGeneratedNever();
        definition.HasIndex(d => d.Key).IsUnique();
        if (Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) == true)
        {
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
