using Microsoft.EntityFrameworkCore;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Licensing.Internal.Storage;

/// <summary>EF Core context for <c>wp_licensing</c> (spec LIC §12, the tables T7.01 needs: licences, clock guard, status history).</summary>
internal class LicensingDbContext(DbContextOptions options, StorageContextInfo info) : ConfigurationDbContextBase(options, info)
{
    public const string ModuleName = "Licensing";

    public DbSet<LicenceRecord> Licences => Set<LicenceRecord>();

    public DbSet<ClockGuardRecord> ClockGuard => Set<ClockGuardRecord>();

    public DbSet<LicenceRecordRow> Records => Set<LicenceRecordRow>();

    public DbSet<StatusHistoryRecord> StatusHistory => Set<StatusHistoryRecord>();

    public DbSet<MobileSightingRecord> MobileSightings => Set<MobileSightingRecord>();

    public DbSet<LicenceFindingRecord> Findings => Set<LicenceFindingRecord>();

    public DbSet<TrialRecord> Trial => Set<TrialRecord>();

    public DbSet<LicenceRequestRecord> Requests => Set<LicenceRequestRecord>();

    public DbSet<InstallationKeyRecord> InstallationKeys => Set<InstallationKeyRecord>();

    public DbSet<NodeFootprintRecord> NodeFootprints => Set<NodeFootprintRecord>();

    public DbSet<CheckInRecord> CheckIns => Set<CheckInRecord>();

    public DbSet<WarningSettingsRecord> WarningSettings => Set<WarningSettingsRecord>();

    public DbSet<WarningToldRecord> WarningsTold => Set<WarningToldRecord>();

    protected override void OnModuleModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("wp_licensing");
        var postgres = Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) == true;

        modelBuilder.Entity<LicenceRecord>(b =>
        {
            b.ToTable("licences");
            b.HasKey(e => e.Id);
            b.Property(e => e.Id).HasColumnName("id");
            b.Property(e => e.LicenceId).HasColumnName("licence_id").IsRequired();
            b.Property(e => e.Version).HasColumnName("version");
            b.Property(e => e.Document).HasColumnName("document").IsRequired();
            b.Property(e => e.IssuedAt).HasColumnName("issued_at");
            b.Property(e => e.ImportedAt).HasColumnName("imported_at");
            b.Property(e => e.ImportedBy).HasColumnName("imported_by");
            b.Property(e => e.Current).HasColumnName("current");
            b.Property(e => e.AcceptedInstallationId).HasColumnName("accepted_installation_id");
            if (postgres)
            {
                b.Property(e => e.Document).HasColumnType("jsonb");
            }

            b.HasIndex(e => e.Current).HasFilter("current = true").IsUnique();
        });

        modelBuilder.Entity<ClockGuardRecord>(b =>
        {
            b.ToTable("clock_guard");
            b.HasKey(e => e.Id);
            b.Property(e => e.Id).HasColumnName("id");
            b.Property(e => e.MaxSeenUtc).HasColumnName("max_seen_utc");
            b.Property(e => e.Signature).HasColumnName("signature").IsRequired();
            b.Property(e => e.SigningKey).HasColumnName("signing_key").IsRequired();
            b.Property(e => e.Resets).HasColumnName("resets").IsConcurrencyToken();
        });

        modelBuilder.Entity<LicenceRecordRow>(b =>
        {
            b.ToTable("record");
            b.HasKey(e => e.Id);
            b.Property(e => e.Id).HasColumnName("id").ValueGeneratedNever();
            b.Property(e => e.Count).HasColumnName("count").IsConcurrencyToken();
            // Text, not jsonb: the signature covers these very bytes.
            b.Property(e => e.Document).HasColumnName("document").IsRequired();
        });

        modelBuilder.Entity<StatusHistoryRecord>(b =>
        {
            b.ToTable("status_history");
            b.HasKey(e => e.Id);
            b.Property(e => e.Id).HasColumnName("id");
            b.Property(e => e.At).HasColumnName("at");
            b.Property(e => e.State).HasColumnName("state").IsRequired();
            b.Property(e => e.Issues).HasColumnName("issues").IsRequired();
            if (postgres)
            {
                b.Property(e => e.Issues).HasColumnType("jsonb");
            }

            b.HasIndex(e => e.At);
        });

        modelBuilder.Entity<LicenceFindingRecord>(b =>
        {
            b.ToTable("licence_findings");
            b.HasKey(e => e.Id);
            b.Property(e => e.Id).HasColumnName("id");
            b.Property(e => e.Kind).HasColumnName("kind").IsRequired();
            b.Property(e => e.Node).HasColumnName("node").IsRequired();
            b.Property(e => e.Since).HasColumnName("since");
            b.Property(e => e.GraceUntil).HasColumnName("grace_until");
            b.Property(e => e.EndedAt).HasColumnName("ended_at");
            b.Property(e => e.ClearedAt).HasColumnName("cleared_at");
            b.HasIndex(e => new { e.Kind, e.Node }).HasFilter("cleared_at IS NULL").IsUnique();
        });

        modelBuilder.Entity<TrialRecord>(b =>
        {
            b.ToTable("trial");
            b.HasKey(e => e.InstallationId);
            b.Property(e => e.InstallationId).HasColumnName("installation_id");
            b.Property(e => e.StartedAt).HasColumnName("started_at");
            b.Property(e => e.Signature).HasColumnName("signature").IsRequired();
            b.Property(e => e.SigningKey).HasColumnName("signing_key").IsRequired();
        });

        modelBuilder.Entity<LicenceRequestRecord>(b =>
        {
            b.ToTable("requests");
            b.HasKey(e => e.Id);
            b.Property(e => e.Id).HasColumnName("id");
            b.Property(e => e.Kind).HasColumnName("kind").IsRequired();
            // Text, not jsonb: the signature covers these very bytes.
            b.Property(e => e.Document).HasColumnName("document").IsRequired();
            b.Property(e => e.Sha256).HasColumnName("sha256").IsRequired();
            // The poll and a user ending the wait can meet: the second writer reads again.
            b.Property(e => e.Status).HasColumnName("status").IsRequired().IsConcurrencyToken();
            b.Property(e => e.CreatedAt).HasColumnName("created_at");
            b.Property(e => e.CreatedBy).HasColumnName("created_by");
            b.Property(e => e.Message).HasColumnName("message");
            b.Property(e => e.NextPollAt).HasColumnName("next_poll_at");
            b.Property(e => e.Failures).HasColumnName("failures");
            b.Property(e => e.TellUntil).HasColumnName("tell_until");
        });

        modelBuilder.Entity<InstallationKeyRecord>(b =>
        {
            b.ToTable("installation_key");
            b.HasKey(e => e.Id);
            b.Property(e => e.Id).HasColumnName("id").ValueGeneratedNever();
            b.Property(e => e.SecretId).HasColumnName("secret_id");
            b.Property(e => e.PublicKey).HasColumnName("public_key").IsRequired();
        });

        modelBuilder.Entity<NodeFootprintRecord>(b =>
        {
            b.ToTable("node_footprints");
            b.HasKey(e => e.NodeId);
            b.Property(e => e.NodeId).HasColumnName("node_id");
            b.Property(e => e.Version).HasColumnName("version");
            b.Property(e => e.Components).HasColumnName("components").IsRequired();
            b.Property(e => e.ChipKey).HasColumnName("chip_key");
            b.Property(e => e.SeenAt).HasColumnName("seen_at");
        });

        modelBuilder.Entity<CheckInRecord>(b =>
        {
            b.ToTable("check_in");
            b.HasKey(e => e.Id);
            b.Property(e => e.Id).HasColumnName("id").ValueGeneratedNever();
            b.Property(e => e.LicenceId).HasColumnName("licence_id").IsRequired();
            b.Property(e => e.LastSuccessAt).HasColumnName("last_success_at");
            b.Property(e => e.NextAt).HasColumnName("next_at");
            b.Property(e => e.Failures).HasColumnName("failures");
            b.Property(e => e.Flag).HasColumnName("flag");
            b.Property(e => e.Failure).HasColumnName("failure").HasConversion<string>();
        });

        modelBuilder.Entity<WarningSettingsRecord>(b =>
        {
            b.ToTable("warning_settings");
            b.HasKey(e => e.Id);
            b.Property(e => e.Id).HasColumnName("id").ValueGeneratedNever();
            b.Property(e => e.Version).HasColumnName("version").IsConcurrencyToken();
            b.Property(e => e.Document).HasColumnName("document").IsRequired();
            b.Property(e => e.UpdatedAt).HasColumnName("updated_at");
            b.Property(e => e.UpdatedBy).HasColumnName("updated_by");
        });

        modelBuilder.Entity<WarningToldRecord>(b =>
        {
            b.ToTable("warnings_told");
            b.HasKey(e => e.Id);
            b.Property(e => e.Id).HasColumnName("id").ValueGeneratedNever();
            b.Property(e => e.Cause).HasColumnName("cause").IsRequired();
            b.Property(e => e.Target).HasColumnName("target").IsRequired();
            b.Property(e => e.RequestId).HasColumnName("request_id");
            b.Property(e => e.ToldAt).HasColumnName("told_at");
            b.HasIndex(e => e.RequestId);
            b.HasIndex(e => e.ToldAt);
        });

        modelBuilder.Entity<MobileSightingRecord>(b =>
        {
            b.ToTable("mobile_sightings");
            b.HasKey(e => e.UserId);
            b.Property(e => e.UserId).HasColumnName("user_id");
            b.Property(e => e.LastSeenAt).HasColumnName("last_seen_at");
        });
    }
}

internal sealed class LicensingPostgresDbContext(DbContextOptions options, StorageContextInfo info) : LicensingDbContext(options, info);

/// <summary>One imported licence document (spec LIC §12): the current one, and history kept on replacement.</summary>
internal sealed class LicenceRecord
{
    public Guid Id { get; set; }

    public string LicenceId { get; set; } = string.Empty;

    public int Version { get; set; }

    public string Document { get; set; } = "{}";

    /// <summary>When the company issued it; none for a row of an older version.</summary>
    public DateTimeOffset? IssuedAt { get; set; }

    public DateTimeOffset ImportedAt { get; set; }

    public Guid? ImportedBy { get; set; }

    public bool Current { get; set; }

    /// <summary>The per-node installation id of an older version this licence was accepted with (spec LIC §9).</summary>
    public string? AcceptedInstallationId { get; set; }
}

/// <summary>
/// The single clock guard row (spec LIC §7.6): the maximum UTC time ever observed, signed with a locally
/// generated key kept in the same row (and mirrored to a file by <see cref="Validation.OldRecords"/>) so a reset
/// of one without the other is detected as tampering.
/// </summary>
internal sealed class ClockGuardRecord
{
    public int Id { get; set; }

    public DateTimeOffset MaxSeenUtc { get; set; }

    public string Signature { get; set; } = string.Empty;

    public string SigningKey { get; set; } = string.Empty;

    public int Resets { get; set; }
}

/// <summary>The signed record of the site (spec LIC §7.7); a single row.</summary>
internal sealed class LicenceRecordRow
{
    public int Id { get; set; }

    /// <summary>How often it was written: a writer that read an earlier one reads again.</summary>
    public long Count { get; set; }

    /// <summary>A <see cref="Validation.SignedText"/> of a <see cref="Validation.SiteRecord"/>.</summary>
    public string Document { get; set; } = string.Empty;
}

/// <summary>One recorded <c>LicenceStatus</c> transition (spec LIC §12), for history and troubleshooting.</summary>
internal sealed class StatusHistoryRecord
{
    public Guid Id { get; set; }

    public DateTimeOffset At { get; set; }

    public string State { get; set; } = string.Empty;

    public string Issues { get; set; } = "[]";
}

/// <summary>The last time a user was seen on a mobile session, for the 30-day named-user window (spec LIC §6).</summary>
internal sealed class MobileSightingRecord
{
    public Guid UserId { get; set; }

    public DateTimeOffset LastSeenAt { get; set; }
}

/// <summary>A finding about the licence and since when it is open (spec LIC §10).</summary>
internal sealed class LicenceFindingRecord
{
    public Guid Id { get; set; }

    public string Kind { get; set; } = string.Empty;

    /// <summary>The node the finding is about, empty for the site.</summary>
    public string Node { get; set; } = string.Empty;

    public DateTimeOffset Since { get; set; }

    /// <summary>Until when its time of grace lasts, fixed when it was opened; none for a kind without one and for a row of an older version.</summary>
    public DateTimeOffset? GraceUntil { get; set; }

    /// <summary>When its time of grace was first seen to have ended; from then on the finding restricts (spec LIC §10).</summary>
    public DateTimeOffset? EndedAt { get; set; }

    public DateTimeOffset? ClearedAt { get; set; }
}

/// <summary>The start of the trial (spec LIC §9).</summary>
internal sealed class TrialRecord
{
    public string InstallationId { get; set; } = string.Empty;

    public DateTimeOffset StartedAt { get; set; }

    public string Signature { get; set; } = string.Empty;

    public string SigningKey { get; set; } = string.Empty;
}

/// <summary>A licence request (spec LIC §8): the text the user saw, and what became of it.</summary>
internal sealed class LicenceRequestRecord
{
    public Guid Id { get; set; }

    public string Kind { get; set; } = string.Empty;

    public string Document { get; set; } = "{}";

    public string Sha256 { get; set; } = string.Empty;

    public string Status { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; }

    public Guid CreatedBy { get; set; }

    /// <summary>What the portal said of it, or why its answer was not imported.</summary>
    public string? Message { get; set; }

    public DateTimeOffset? NextPollAt { get; set; }

    public int Failures { get; set; }

    /// <summary>Until when the answer is still to be told (spec LIC §10); none = told, or nothing to tell.</summary>
    public DateTimeOffset? TellUntil { get; set; }
}

/// <summary>Which secret holds the installation's private key, and its public key; a single row.</summary>
internal sealed class InstallationKeyRecord
{
    public int Id { get; set; }

    public Guid SecretId { get; set; }

    public string PublicKey { get; set; } = string.Empty;
}

/// <summary>The hashed footprint a node wrote of itself (spec LIC §8).</summary>
internal sealed class NodeFootprintRecord
{
    public string NodeId { get; set; } = string.Empty;

    public int Version { get; set; }

    public string Components { get; set; } = "{}";

    public string? ChipKey { get; set; }

    public DateTimeOffset SeenAt { get; set; }
}

/// <summary>The check-ins of the online-validated licence (spec LIC §9); a single row.</summary>
internal sealed class CheckInRecord
{
    public int Id { get; set; }

    public string LicenceId { get; set; } = string.Empty;

    public DateTimeOffset? LastSuccessAt { get; set; }

    public DateTimeOffset? NextAt { get; set; }

    public int Failures { get; set; }

    public string? Flag { get; set; }

    /// <summary>Why the last one did not succeed; none when it did.</summary>
    public CheckInFailure? Failure { get; set; }
}

/// <summary>Who is warned about the licence, how and when (spec LIC §10); a single row, none until it is changed.</summary>
internal sealed class WarningSettingsRecord
{
    public int Id { get; set; }

    public long Version { get; set; }

    /// <summary>A <see cref="Contracts.LicenceWarningSettings"/>.</summary>
    public string Document { get; set; } = "{}";

    public DateTimeOffset UpdatedAt { get; set; }

    public Guid UpdatedBy { get; set; }
}

/// <summary>A warning, or a test, that was handed over for one person or endpoint and one channel (spec LIC §10).</summary>
internal sealed class WarningToldRecord
{
    /// <summary>Made of the cause, the step and the target: the same on every node.</summary>
    public Guid Id { get; set; }

    public string Cause { get; set; } = string.Empty;

    /// <summary>The ids of the person and the name of the channel; no address.</summary>
    public string Target { get; set; } = string.Empty;

    /// <summary>The request of the notifications that told it.</summary>
    public Guid RequestId { get; set; }

    /// <summary>In the time of the licence.</summary>
    public DateTimeOffset ToldAt { get; set; }
}
