using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Scripting.Internal.Storage;

/// <summary>Row of <c>wp_scripting.scripts</c> (spec SCR §13): a published script.</summary>
internal sealed class ScriptRecord
{
    public Guid Id { get; set; }

    public string Key { get; set; } = string.Empty;

    public string Document { get; set; } = "{}";

    public long Version { get; set; }

    /// <summary>When this version was published. An id that was deleted and comes back counts its versions from 1 again: this tells them apart.</summary>
    public DateTimeOffset PublishedAt { get; set; }
}

/// <summary>The scripts, in the configuration store so that a publish writes them in its transaction (CFG §7.1).</summary>
internal class ScriptingDbContext(DbContextOptions options, StorageContextInfo info) : ConfigurationDbContextBase(options, info)
{
    public const string ModuleName = "Scripting";

    public DbSet<ScriptRecord> Scripts => Set<ScriptRecord>();

    protected override void OnModuleModelCreating(ModelBuilder modelBuilder)
    {
        var script = modelBuilder.Entity<ScriptRecord>();
        script.ToTable("scripts");
        script.HasKey(s => s.Id);
        script.Property(s => s.Id).ValueGeneratedNever();
        script.HasIndex(s => s.Key).IsUnique();
        if (Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) == true)
        {
            script.Property(s => s.Document).HasColumnType("jsonb");
        }
    }
}

/// <summary>PostgreSQL context of the scripts (owns the migrations).</summary>
internal sealed class ScriptingPostgresDbContext(DbContextOptions options, StorageContextInfo info) : ScriptingDbContext(options, info);

/// <summary>Creates the table of the published scripts.</summary>
[DbContext(typeof(ScriptingPostgresDbContext))]
[Migration("20270101160000_InitialScripting")]
internal sealed class InitialScriptingMigration : Migration
{
    private const string Schema = "wp_scripting";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(Schema);
        migrationBuilder.CreateTable(
            name: "scripts",
            schema: Schema,
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                key = table.Column<string>(type: "text", nullable: false),
                document = table.Column<string>(type: "jsonb", nullable: false),
                version = table.Column<long>(type: "bigint", nullable: false),
                published_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
            },
            constraints: table => table.PrimaryKey("pk_scripts", x => x.id));
        migrationBuilder.CreateIndex(name: "ix_scripts_key", schema: Schema, table: "scripts", column: "key", unique: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable(name: "scripts", schema: Schema);
}
