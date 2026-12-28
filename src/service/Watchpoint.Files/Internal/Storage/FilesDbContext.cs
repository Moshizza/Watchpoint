using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Files.Internal.Storage;

internal class FilesDbContext(DbContextOptions options, StorageContextInfo info) : ConfigurationDbContextBase(options, info)
{
    public const string ModuleName = "Files";

    public DbSet<FileRecord> Files => Set<FileRecord>();

    public DbSet<FileRefRecord> References => Set<FileRefRecord>();

    public DbSet<BlobRecord> Blobs => Set<BlobRecord>();

    public DbSet<CategoryUsageRecord> Categories => Set<CategoryUsageRecord>();

    public DbSet<UploadRecord> Uploads => Set<UploadRecord>();

    public DbSet<StoreRecord> Stores => Set<StoreRecord>();

    protected override void OnModuleModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("wp_files");
        var postgres = Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) == true;

        modelBuilder.Entity<FileRecord>(b =>
        {
            b.ToTable("files");
            b.HasKey(e => e.Id);
            b.Property(e => e.Id).HasColumnName("id");
            b.Property(e => e.Name).HasColumnName("name").IsRequired();
            b.Property(e => e.ContentType).HasColumnName("content_type").IsRequired();
            b.Property(e => e.Size).HasColumnName("size");
            b.Property(e => e.Sha256).HasColumnName("sha256").HasMaxLength(64).IsFixedLength().IsRequired();
            b.Property(e => e.Category).HasColumnName("category").IsRequired();
            b.Property(e => e.CreatedBy).HasColumnName("created_by");
            b.Property(e => e.CreatedByModule).HasColumnName("created_by_module");
            b.Property(e => e.CreatedAt).HasColumnName("created_at");
            b.Property(e => e.ExpiresAt).HasColumnName("expires_at");
            b.Property(e => e.Metadata).HasColumnName("metadata").IsRequired();
            b.Property(e => e.State).HasColumnName("state");
            b.Property(e => e.DeletedAt).HasColumnName("deleted_at");
            b.Property(e => e.Node).HasColumnName("node_id");
            b.Property(e => e.Revision).HasColumnName("revision");
            b.Property(e => e.ReleasedAt).HasColumnName("released_at");
            b.Property(e => e.IntegrityFailed).HasColumnName("integrity_failed");
            if (postgres)
            {
                b.Property(e => e.Metadata).HasColumnType("jsonb");
            }
            else
            {
                // SQLite (tests) cannot compare date-times; as numbers it can, all being UTC.
                b.Property(e => e.CreatedAt).HasConversion<DateTimeOffsetToBinaryConverter>();
                b.Property(e => e.ExpiresAt).HasConversion<DateTimeOffsetToBinaryConverter>();
                b.Property(e => e.DeletedAt).HasConversion<DateTimeOffsetToBinaryConverter>();
                b.Property(e => e.ReleasedAt).HasConversion<DateTimeOffsetToBinaryConverter>();
            }

            b.HasIndex(e => e.Sha256);
            b.HasIndex(e => new { e.Category, e.CreatedAt });
            b.HasIndex(e => e.CreatedAt);
            b.HasIndex(e => e.ExpiresAt);
        });

        modelBuilder.Entity<FileRefRecord>(b =>
        {
            b.ToTable("file_refs");
            b.HasKey(e => new { e.FileId, e.OwnerModule, e.EntityType, e.EntityId, e.Role });
            b.Property(e => e.FileId).HasColumnName("file_id");
            b.Property(e => e.OwnerModule).HasColumnName("owner_module");
            b.Property(e => e.EntityType).HasColumnName("entity_type");
            b.Property(e => e.EntityId).HasColumnName("entity_id");
            b.Property(e => e.Role).HasColumnName("role");
            b.HasIndex(e => new { e.OwnerModule, e.EntityType, e.EntityId });
        });

        modelBuilder.Entity<BlobRecord>(b =>
        {
            b.ToTable("blobs");
            b.HasKey(e => new { e.Node, e.Sha256 });
            b.Property(e => e.Node).HasColumnName("node_id");
            b.Property(e => e.Sha256).HasColumnName("sha256").HasMaxLength(64).IsFixedLength();
            b.Property(e => e.Revision).HasColumnName("revision");
            b.Property(e => e.StoredAt).HasColumnName("stored_at");
            b.Property(e => e.WantedAt).HasColumnName("wanted_at");
            b.Property(e => e.PurgeAt).HasColumnName("purge_at");
            b.Property(e => e.UnknownSince).HasColumnName("unknown_since");
            b.Property(e => e.WantedPiece).HasColumnName("wanted_piece").HasDefaultValue(0);
            b.Property(e => e.CameWrong).HasColumnName("came_wrong").HasDefaultValue(false);
            if (!postgres)
            {
                b.Property(e => e.StoredAt).HasConversion<DateTimeOffsetToBinaryConverter>();
                b.Property(e => e.WantedAt).HasConversion<DateTimeOffsetToBinaryConverter>();
                b.Property(e => e.PurgeAt).HasConversion<DateTimeOffsetToBinaryConverter>();
                b.Property(e => e.UnknownSince).HasConversion<DateTimeOffsetToBinaryConverter>();
            }

            // Few rows at a time: what a node asks the others for.
            b.HasIndex(e => e.WantedAt).HasFilter("wanted_at IS NOT NULL");
            b.HasIndex(e => e.PurgeAt).HasFilter("purge_at IS NOT NULL");
            b.HasIndex(e => e.UnknownSince).HasFilter("unknown_since IS NOT NULL");
        });

        modelBuilder.Entity<UploadRecord>(b =>
        {
            b.ToTable("upload_sessions");
            b.HasKey(e => e.Id);
            b.Property(e => e.Id).HasColumnName("id");
            b.Property(e => e.Name).HasColumnName("name").IsRequired();
            b.Property(e => e.Category).HasColumnName("category").IsRequired();
            b.Property(e => e.ContentType).HasColumnName("content_type");
            b.Property(e => e.Size).HasColumnName("size");
            b.Property(e => e.Sha256).HasColumnName("sha256");
            b.Property(e => e.CreatedBy).HasColumnName("created_by");
            b.Property(e => e.CreatedAt).HasColumnName("created_at");
            b.Property(e => e.ExpiresAt).HasColumnName("expires_at");
            b.Property(e => e.Received).HasColumnName("received").IsRequired();
            b.Property(e => e.Target).HasColumnName("target");
            b.Property(e => e.Completing).HasColumnName("completing");
            b.Property(e => e.FileId).HasColumnName("file_id");
            b.Property(e => e.Node).HasColumnName("node_id");
            b.Property(e => e.Revision).HasColumnName("revision");
            if (postgres)
            {
                b.Property(e => e.Received).HasColumnType("jsonb");
                b.Property(e => e.Target).HasColumnType("jsonb");
            }
            else
            {
                b.Property(e => e.CreatedAt).HasConversion<DateTimeOffsetToBinaryConverter>();
                b.Property(e => e.ExpiresAt).HasConversion<DateTimeOffsetToBinaryConverter>();
            }

            b.HasIndex(e => e.Category);
        });

        modelBuilder.Entity<StoreRecord>(b =>
        {
            b.ToTable("stores");
            b.HasKey(e => e.Node);
            b.Property(e => e.Node).HasColumnName("node_id").ValueGeneratedNever();
            b.Property(e => e.StoreId).HasColumnName("store_id");
            b.Property(e => e.CopiesMissing).HasColumnName("copies_missing");
        });

        modelBuilder.Entity<CategoryUsageRecord>(b =>
        {
            b.ToTable("category_usage");
            b.HasKey(e => e.Category);
            b.Property(e => e.Category).HasColumnName("category");
            b.Property(e => e.Revision).HasColumnName("revision");
        });
    }
}

internal sealed class FilesPostgresDbContext(DbContextOptions options, StorageContextInfo info) : FilesDbContext(options, info);

internal sealed class FileRecord
{
    public Guid Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public string ContentType { get; set; } = string.Empty;

    public long Size { get; set; }

    public string Sha256 { get; set; } = string.Empty;

    public string Category { get; set; } = string.Empty;

    public Guid? CreatedBy { get; set; }

    public string? CreatedByModule { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? ExpiresAt { get; set; }

    public string Metadata { get; set; } = "{}";

    public short State { get; set; }

    public DateTimeOffset? DeletedAt { get; set; }

    public Guid Node { get; set; }

    public long Revision { get; set; }

    public DateTimeOffset? ReleasedAt { get; set; }

    public bool IntegrityFailed { get; set; }
}

internal sealed class FileRefRecord
{
    public Guid FileId { get; set; }

    public string OwnerModule { get; set; } = string.Empty;

    public string EntityType { get; set; } = string.Empty;

    public Guid EntityId { get; set; }

    public string Role { get; set; } = string.Empty;
}

internal sealed class BlobRecord
{
    public Guid Node { get; set; }

    public string Sha256 { get; set; } = string.Empty;

    public long Revision { get; set; }

    /// <summary>Since when the node has the content, verified; <see langword="null"/> when it has not.</summary>
    public DateTimeOffset? StoredAt { get; set; }

    /// <summary>The node asks the others for it, the latest first: the time of the file, or of who wants to read it now.</summary>
    public DateTimeOffset? WantedAt { get; set; }

    /// <summary>The piece of a large content the node asks for; it has all before it.</summary>
    public int WantedPiece { get; set; }

    /// <summary>All pieces came, and together they were not the content: who sends them again reads its own copy first.</summary>
    public bool CameWrong { get; set; }

    /// <summary>The order to remove the content from the disk of the node, from this time on: no file has it any more.</summary>
    public DateTimeOffset? PurgeAt { get; set; }

    /// <summary>Since when the node knows that it has content no file ever says it has.</summary>
    public DateTimeOffset? UnknownSince { get; set; }
}

internal sealed class CategoryUsageRecord
{
    public string Category { get; set; } = string.Empty;

    public long Revision { get; set; }
}

internal sealed class UploadRecord
{
    public Guid Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public string Category { get; set; } = string.Empty;

    public string? ContentType { get; set; }

    public long Size { get; set; }

    public string? Sha256 { get; set; }

    public Guid CreatedBy { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>The received parts as <c>[[first,last],…]</c>.</summary>
    public string Received { get; set; } = "[]";

    public string? Target { get; set; }

    public bool Completing { get; set; }

    /// <summary>The file it became; the row then only remembers that.</summary>
    public Guid? FileId { get; set; }

    public Guid Node { get; set; }

    public long Revision { get; set; }
}

internal sealed class StoreRecord
{
    public Guid Node { get; set; }

    public Guid StoreId { get; set; }

    /// <summary>The contents this node lacked when it last looked.</summary>
    public long CopiesMissing { get; set; }
}
