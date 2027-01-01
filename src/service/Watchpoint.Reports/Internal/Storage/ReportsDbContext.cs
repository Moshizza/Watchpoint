using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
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

    public DbSet<RunRecord> Runs => Set<RunRecord>();

    public DbSet<ScheduleRecord> Schedules => Set<ScheduleRecord>();

    protected override void OnModuleModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(SchemaName);
        var postgres = Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) == true;
        var json = postgres ? "jsonb" : null;
        modelBuilder.Entity<TemplateRecord>(b =>
        {
            b.ToTable("templates");
            b.HasKey(e => e.Id);
            b.Property(e => e.Id).HasColumnName("id");
            b.Property(e => e.Key).HasColumnName("key").IsRequired();
            b.Property(e => e.Document).HasColumnName("document").HasColumnType(json).IsRequired();
            b.Property(e => e.RowVersion).HasColumnName("row_version");
        });

        modelBuilder.Entity<RunRecord>(b =>
        {
            b.ToTable("runs");
            b.HasKey(e => e.Id);
            b.Property(e => e.Id).HasColumnName("id");
            b.Property(e => e.Template).HasColumnName("template").IsRequired();
            b.Property(e => e.TemplateVersion).HasColumnName("template_version");
            b.Property(e => e.Reader).HasColumnName("reader");
            b.Property(e => e.Node).HasColumnName("node");
            b.Property(e => e.Parameters).HasColumnName("parameters").HasColumnType(json).IsRequired();
            b.Property(e => e.Culture).HasColumnName("culture").IsRequired();
            b.Property(e => e.TimeZone).HasColumnName("time_zone").IsRequired();
            b.Property(e => e.Status).HasColumnName("status");
            b.Property(e => e.QueuedAt).HasColumnName("queued_at");
            b.Property(e => e.StartedAt).HasColumnName("started_at");
            b.Property(e => e.FinishedAt).HasColumnName("finished_at");
            b.Property(e => e.Outputs).HasColumnName("outputs").HasColumnType(json).IsRequired();
            b.Property(e => e.Rows).HasColumnName("rows");
            b.Property(e => e.Error).HasColumnName("error");
            b.Property(e => e.Schedule).HasColumnName("schedule");
            b.Property(e => e.ScheduledAt).HasColumnName("scheduled_at");
            b.Property(e => e.Formats).HasColumnName("formats").HasColumnType(json).IsRequired();
            b.Property(e => e.Attempt).HasColumnName("attempt");
            b.Property(e => e.DeliveredAt).HasColumnName("delivered_at");
            b.Property(e => e.ToExport).HasColumnName("to_export");
            b.HasIndex(e => new { e.Reader, e.Id });
            b.HasIndex(e => e.QueuedAt);
            b.HasIndex(e => new { e.Schedule, e.ScheduledAt, e.Reader }).IsUnique();
            b.HasIndex(e => e.FinishedAt).HasFilter("schedule IS NOT NULL AND delivered_at IS NULL");
            b.HasIndex(e => e.ToExport).HasFilter("to_export");
        });

        modelBuilder.Entity<ScheduleRecord>(b =>
        {
            b.ToTable("schedules");
            b.HasKey(e => e.Id);
            b.Property(e => e.Id).HasColumnName("id");
            b.Property(e => e.Owner).HasColumnName("owner");
            b.Property(e => e.Document).HasColumnName("document").HasColumnType(json).IsRequired();
            b.Property(e => e.Enabled).HasColumnName("enabled");
            b.Property(e => e.ArmedAt).HasColumnName("armed_at");
            b.Property(e => e.LastRunAt).HasColumnName("last_run_at");
            b.Property(e => e.Problem).HasColumnName("problem");
            b.Property(e => e.Notice).HasColumnName("notice");
            b.Property(e => e.RowVersion).HasColumnName("row_version");
            b.HasIndex(e => e.Owner);
        });

        if (!postgres)
        {
            // SQLite (unit tests) neither compares nor orders DateTimeOffset: store UTC ticks, which keep the order.
            foreach (var property in modelBuilder.Model.GetEntityTypes().SelectMany(t => t.GetProperties())
                         .Where(p => p.ClrType == typeof(DateTimeOffset) || p.ClrType == typeof(DateTimeOffset?)))
            {
                property.SetValueConverter(new DateTimeOffsetToBinaryConverter());
            }
        }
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

internal sealed class RunRecord
{
    public Guid Id { get; set; }

    public string Template { get; set; } = string.Empty;

    public long TemplateVersion { get; set; }

    public Guid Reader { get; set; }

    public Guid Node { get; set; }

    public string Parameters { get; set; } = "{}";

    public string Culture { get; set; } = "en";

    public string TimeZone { get; set; } = "UTC";

    public short Status { get; set; }

    public DateTimeOffset QueuedAt { get; set; }

    public DateTimeOffset? StartedAt { get; set; }

    public DateTimeOffset? FinishedAt { get; set; }

    public string Outputs { get; set; } = "[]";

    public long Rows { get; set; }

    public string? Error { get; set; }

    /// <summary>The schedule it was made for.</summary>
    public Guid? Schedule { get; set; }

    /// <summary>The time the schedule was due.</summary>
    public DateTimeOffset? ScheduledAt { get; set; }

    /// <summary>The formats of a run that waits here for its turn.</summary>
    public string Formats { get; set; } = "[]";

    /// <summary>How often it was begun.</summary>
    public int Attempt { get; set; }

    /// <summary>When the messages about it were handed over; only for schedules.</summary>
    public DateTimeOffset? DeliveredAt { get; set; }

    /// <summary>Whether it waits to be written into the export folder of its schedule.</summary>
    public bool ToExport { get; set; }
}

internal sealed class ScheduleRecord
{
    public Guid Id { get; set; }

    public Guid Owner { get; set; }

    public string Document { get; set; } = "{}";

    public bool Enabled { get; set; }

    /// <summary>Since when its time counts.</summary>
    public DateTimeOffset ArmedAt { get; set; }

    public DateTimeOffset? LastRunAt { get; set; }

    /// <summary>The code of why the last time made no report.</summary>
    public string? Problem { get; set; }

    /// <summary>What people still have to be told: <c>failed</c> or <c>stopped</c>.</summary>
    public string? Notice { get; set; }

    public long RowVersion { get; set; }
}
