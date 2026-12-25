using Microsoft.EntityFrameworkCore;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Reports.Internal.Storage;

/// <summary>The <c>wp_reports</c> schema (spec RPT §9).</summary>
/// <param name="options">The EF options.</param>
/// <param name="info">Module name, naming and clock.</param>
internal class ReportsDbContext(DbContextOptions options, StorageContextInfo info) : ConfigurationDbContextBase(options, info)
{
    public const string ModuleName = "Reports";

    public const string SchemaName = "wp_reports";

    public DbSet<TemplateRecord> Templates => Set<TemplateRecord>();

    protected override void OnModuleModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(SchemaName);
        modelBuilder.Entity<TemplateRecord>(b =>
        {
            b.ToTable("templates");
            b.HasKey(e => e.Id);
            b.Property(e => e.Id).HasColumnName("id");
            b.Property(e => e.Key).HasColumnName("key").IsRequired();
            b.Property(e => e.Document).HasColumnName("document").HasColumnType(Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) == true ? "jsonb" : null).IsRequired();
            b.Property(e => e.RowVersion).HasColumnName("row_version");
        });
    }
}

/// <summary>The PostgreSQL context (migrations).</summary>
/// <param name="options">The EF options.</param>
/// <param name="info">Module name, naming and clock.</param>
internal sealed class ReportsPostgresDbContext(DbContextOptions options, StorageContextInfo info) : ReportsDbContext(options, info);

internal sealed class TemplateRecord
{
    public Guid Id { get; set; }

    public string Key { get; set; } = string.Empty;

    public string Document { get; set; } = "{}";

    public long RowVersion { get; set; }
}
