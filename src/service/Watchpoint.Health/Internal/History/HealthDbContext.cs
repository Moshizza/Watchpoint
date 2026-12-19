using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Health.Internal.History;

/// <summary>The health schema (<c>wp_health</c>, spec HLT §6): five-minute metric aggregates.</summary>
internal class HealthDbContext(DbContextOptions options, StorageContextInfo info) : ConfigurationDbContextBase(options, info)
{
    public const string ModuleName = "Health";

    public DbSet<MetricAggregateRecord> Metrics => Set<MetricAggregateRecord>();

    protected override void OnModuleModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("wp_health");
        var postgres = Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) == true;
        modelBuilder.Entity<MetricAggregateRecord>(b =>
        {
            b.ToTable("metrics_5m");
            b.HasKey(e => new { e.NodeId, e.ItemId, e.Metric, e.Bucket });
            b.Property(e => e.NodeId).HasColumnName("node_id");
            b.Property(e => e.ItemId).HasColumnName("item_id").IsRequired();
            b.Property(e => e.Metric).HasColumnName("metric").IsRequired();
            b.Property(e => e.Bucket).HasColumnName("bucket");
            b.Property(e => e.Min).HasColumnName("min");
            b.Property(e => e.Avg).HasColumnName("avg");
            b.Property(e => e.Max).HasColumnName("max");
            b.Property(e => e.Count).HasColumnName("count");
            if (!postgres)
            {
                // SQLite cannot compare DateTimeOffset values in queries: store UTC ticks.
                b.Property(e => e.Bucket).HasConversion(new ValueConverter<DateTimeOffset, long>(v => v.UtcTicks, v => new DateTimeOffset(v, TimeSpan.Zero)));
            }

            b.HasIndex(e => e.Bucket);
            b.HasIndex(e => new { e.ItemId, e.Bucket });
        });
    }
}

/// <summary>The PostgreSQL context (own migration set).</summary>
internal sealed class HealthPostgresDbContext(DbContextOptions options, StorageContextInfo info) : HealthDbContext(options, info);

/// <summary>One row of <c>wp_health.metrics_5m</c>.</summary>
internal sealed class MetricAggregateRecord
{
    public Guid NodeId { get; set; }

    public string ItemId { get; set; } = string.Empty;

    public string Metric { get; set; } = string.Empty;

    public DateTimeOffset Bucket { get; set; }

    public decimal Min { get; set; }

    public decimal Avg { get; set; }

    public decimal Max { get; set; }

    public int Count { get; set; }
}
