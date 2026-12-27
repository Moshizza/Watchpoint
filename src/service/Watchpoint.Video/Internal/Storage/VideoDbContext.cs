using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Watchpoint.Storage.Contracts;
using Watchpoint.Video.Contracts;

namespace Watchpoint.Video.Internal.Storage;

/// <summary>The <c>wp_video</c> schema (spec VID §10).</summary>
/// <param name="options">The EF options.</param>
/// <param name="info">Module name, naming and clock.</param>
internal class VideoDbContext(DbContextOptions options, StorageContextInfo info) : ConfigurationDbContextBase(options, info)
{
    public const string ModuleName = "Video";

    public const string SchemaName = "wp_video";

    public DbSet<ExportRecord> Exports => Set<ExportRecord>();

    protected override void OnModuleModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(SchemaName);
        var postgres = Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) == true;
        modelBuilder.Entity<ExportRecord>(b =>
        {
            b.ToTable("exports");
            b.HasKey(e => e.Id);
            b.Property(e => e.Id).HasColumnName("id");
            b.Property(e => e.Connection).HasColumnName("connection");
            b.PrimitiveCollection(e => e.Cameras).HasColumnName("cameras").IsRequired();
            b.Property(e => e.From).HasColumnName("range_from");
            b.Property(e => e.To).HasColumnName("range_to");
            b.Property(e => e.Format).HasColumnName("format").IsRequired();
            b.Property(e => e.Requester).HasColumnName("requester");
            b.Property(e => e.Client).HasColumnName("client");
            b.Property(e => e.Reason).HasColumnName("reason");
            b.Property(e => e.HasPassword).HasColumnName("has_password");
            b.Property(e => e.Password).HasColumnName("password_secret");
            b.Property(e => e.State).HasColumnName("state");
            b.Property(e => e.Progress).HasColumnName("progress");
            b.Property(e => e.RequestedAt).HasColumnName("requested_at");
            b.Property(e => e.StartedAt).HasColumnName("started_at");
            b.Property(e => e.FinishedAt).HasColumnName("finished_at");
            b.Property(e => e.Handle).HasColumnName("handle");
            b.Property(e => e.Attempts).HasColumnName("attempts");
            b.Property(e => e.File).HasColumnName("file");
            b.Property(e => e.Name).HasColumnName("name");
            b.Property(e => e.Bytes).HasColumnName("bytes");
            b.Property(e => e.Sha256).HasColumnName("sha256");
            b.Property(e => e.Error).HasColumnName("error");
            b.Property(e => e.Approver).HasColumnName("approver");
            b.Property(e => e.DecisionReason).HasColumnName("decision_reason");
            b.HasIndex(e => new { e.Requester, e.Id });
            b.HasIndex(e => e.Connection).HasFilter("finished_at IS NULL OR password_secret IS NOT NULL");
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
internal sealed class VideoPostgresDbContext(DbContextOptions options, StorageContextInfo info) : VideoDbContext(options, info);

/// <summary>An export. Its row stays when the file is gone: the SHA-256 in it says whether a copy is still what was exported.</summary>
internal sealed class ExportRecord
{
    /// <summary>Grows with time.</summary>
    public Guid Id { get; set; }

    /// <summary>The connection of all its cameras.</summary>
    public Guid Connection { get; set; }

    public Guid[] Cameras { get; set; } = [];

    public DateTimeOffset From { get; set; }

    public DateTimeOffset To { get; set; }

    public string Format { get; set; } = string.Empty;

    public Guid Requester { get; set; }

    /// <summary>The kind of client it was asked with: a grant can be for some kinds only.</summary>
    public string? Client { get; set; }

    public string? Reason { get; set; }

    public bool HasPassword { get; set; }

    /// <summary>The secret with the password, until the system has it.</summary>
    public Guid? Password { get; set; }

    public CameraExportState State { get; set; }

    public int Progress { get; set; }

    public DateTimeOffset RequestedAt { get; set; }

    public DateTimeOffset? StartedAt { get; set; }

    public DateTimeOffset? FinishedAt { get; set; }

    /// <summary>What the connector calls it.</summary>
    public string? Handle { get; set; }

    /// <summary>How often its file was fetched.</summary>
    public int Attempts { get; set; }

    public Guid? File { get; set; }

    public string? Name { get; set; }

    public long? Bytes { get; set; }

    public string? Sha256 { get; set; }

    public string? Error { get; set; }

    /// <summary>The second person who approved or refused it.</summary>
    public Guid? Approver { get; set; }

    /// <summary>Why they refused it.</summary>
    public string? DecisionReason { get; set; }
}
