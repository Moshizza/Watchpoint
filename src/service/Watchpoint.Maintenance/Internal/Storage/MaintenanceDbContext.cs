using Microsoft.EntityFrameworkCore;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Maintenance.Internal.Storage;

internal class MaintenanceDbContext(DbContextOptions options, StorageContextInfo info) : ConfigurationDbContextBase(options, info)
{
    public const string ModuleName = "Maintenance";

    public DbSet<PeriodRecord> Periods => Set<PeriodRecord>();

    public DbSet<ImpactTokenRecord> ImpactTokens => Set<ImpactTokenRecord>();

    protected override void OnModuleModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("wp_maintenance");
        var postgres = Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) == true;

        modelBuilder.Entity<PeriodRecord>(b =>
        {
            b.ToTable("periods");
            b.HasKey(e => e.Id);
            b.Property(e => e.Id).HasColumnName("id");
            b.Property(e => e.Scope).HasColumnName("scope");
            b.Property(e => e.Reason).HasColumnName("reason").IsRequired();
            b.Property(e => e.StartedBy).HasColumnName("started_by");
            b.Property(e => e.StartedAt).HasColumnName("started_at");
            b.Property(e => e.ExpectedEnd).HasColumnName("expected_end");
            b.Property(e => e.AutoEnd).HasColumnName("auto_end");
            b.Property(e => e.Notifications).HasColumnName("notifications");
            b.Property(e => e.PauseAutomations).HasColumnName("pause_automations");
            b.Property(e => e.NotifyGroup).HasColumnName("notify_group");
            b.Property(e => e.EndedAt).HasColumnName("ended_at");
            b.Property(e => e.EndedBy).HasColumnName("ended_by");
            b.Property(e => e.EndReason).HasColumnName("end_reason");
            b.Property(e => e.RowVersion).HasColumnName("row_version");
            b.Property(e => e.LastNoticeAt).HasColumnName("last_notice_at");
            if (postgres)
            {
                b.Property(e => e.Scope).HasColumnType("jsonb");
            }

            b.HasIndex(e => e.EndedAt).HasFilter("ended_at IS NULL");
        });

        modelBuilder.Entity<ImpactTokenRecord>(b =>
        {
            b.ToTable("impact_tokens");
            b.HasKey(e => e.Token);
            b.Property(e => e.Token).HasColumnName("token");
            b.Property(e => e.Actor).HasColumnName("actor");
            b.Property(e => e.ScopeHash).HasColumnName("scope_hash");
            b.Property(e => e.ExpiresAt).HasColumnName("expires_at");
        });
    }
}

internal sealed class MaintenancePostgresDbContext(DbContextOptions options, StorageContextInfo info) : MaintenanceDbContext(options, info);

internal sealed class PeriodRecord
{
    public Guid Id { get; set; }

    public string Scope { get; set; } = "{}";

    public string Reason { get; set; } = string.Empty;

    public Guid StartedBy { get; set; }

    public DateTimeOffset StartedAt { get; set; }

    public DateTimeOffset ExpectedEnd { get; set; }

    public bool AutoEnd { get; set; }

    public short Notifications { get; set; }

    public bool PauseAutomations { get; set; }

    public Guid? NotifyGroup { get; set; }

    public DateTimeOffset? EndedAt { get; set; }

    public Guid? EndedBy { get; set; }

    public short? EndReason { get; set; }

    public long RowVersion { get; set; }

    /// <summary>When the last reminder or overdue event was sent: each is sent once, whichever node does it. Not part of the version.</summary>
    public DateTimeOffset? LastNoticeAt { get; set; }
}

internal sealed class ImpactTokenRecord
{
    public string Token { get; set; } = string.Empty;

    public Guid Actor { get; set; }

    public string ScopeHash { get; set; } = string.Empty;

    public DateTimeOffset ExpiresAt { get; set; }
}
