using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Synoptics.Internal.Storage;

internal sealed class DocumentRow
{
    public string Type { get; set; } = string.Empty;

    public Guid Id { get; set; }

    public long Version { get; set; }

    public string Content { get; set; } = string.Empty;

    public string? Summary { get; set; }

    public byte[]? Thumbnail { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

internal class SynopticsDbContext(DbContextOptions options, StorageContextInfo info) : ConfigurationDbContextBase(options, info)
{
    public const string ModuleName = "Synoptics";

    public DbSet<DocumentRow> Documents => Set<DocumentRow>();

    protected override void OnModuleModelCreating(ModelBuilder modelBuilder)
    {
        var postgres = Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) == true;
        modelBuilder.Entity<DocumentRow>(b =>
        {
            b.ToTable("documents");
            b.HasKey(e => new { e.Type, e.Id });
            b.Property(e => e.Type).HasColumnName("type");
            b.Property(e => e.Id).HasColumnName("id");
            b.Property(e => e.Version).HasColumnName("version");
            b.Property(e => e.Content).HasColumnName("content").IsRequired();
            b.Property(e => e.UpdatedAt).HasColumnName("updated_at");
            b.Property(e => e.Summary).HasColumnName("summary");
            b.Property(e => e.Thumbnail).HasColumnName("thumbnail");
            if (postgres)
            {
                b.Property(e => e.Content).HasColumnType("jsonb");
                b.Property(e => e.Summary).HasColumnType("jsonb");
            }
        });
    }
}

internal sealed class SynopticsPostgresDbContext(DbContextOptions options, StorageContextInfo info) : SynopticsDbContext(options, info);

[DbContext(typeof(SynopticsPostgresDbContext))]
[Migration("20261224200000_InitialSynoptics")]
internal sealed class InitialSynopticsMigration : Migration
{
    private const string Schema = "wp_synoptics";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(Schema);
        migrationBuilder.CreateTable(
            name: "documents",
            schema: Schema,
            columns: table => new
            {
                type = table.Column<string>(type: "text", nullable: false),
                id = table.Column<Guid>(type: "uuid", nullable: false),
                version = table.Column<long>(type: "bigint", nullable: false),
                content = table.Column<string>(type: "jsonb", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp(3) with time zone", nullable: false),
            },
            constraints: table => table.PrimaryKey("pk_documents", x => new { x.type, x.id }));
    }

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable(name: "documents", schema: Schema);
}

[DbContext(typeof(SynopticsPostgresDbContext))]
[Migration("20261225000000_PlanSummaries")]
internal sealed class PlanSummariesMigration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<string>(name: "summary", schema: "wp_synoptics", table: "documents", type: "jsonb", nullable: true);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropColumn(name: "summary", schema: "wp_synoptics", table: "documents");
}

[DbContext(typeof(SynopticsPostgresDbContext))]
[Migration("20261225010000_PlanThumbnails")]
internal sealed class PlanThumbnailsMigration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<byte[]>(name: "thumbnail", schema: "wp_synoptics", table: "documents", type: "bytea", nullable: true);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropColumn(name: "thumbnail", schema: "wp_synoptics", table: "documents");
}
