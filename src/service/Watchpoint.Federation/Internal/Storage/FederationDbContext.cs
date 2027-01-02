using Microsoft.EntityFrameworkCore;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Federation.Internal.Storage;

internal class FederationDbContext(DbContextOptions options, StorageContextInfo info) : ConfigurationDbContextBase(options, info)
{
    public const string ModuleName = "Federation";

    public DbSet<LinkRecord> Links => Set<LinkRecord>();

    protected override void OnModuleModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        var postgres = Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) == true;
        modelBuilder.Entity<LinkRecord>(b =>
        {
            b.ToTable("links");
            b.HasKey(e => e.Id);
            b.Property(e => e.Id).HasColumnName("id").ValueGeneratedNever();
            b.Property(e => e.Name).HasColumnName("name").IsRequired();
            b.Property(e => e.Role).HasColumnName("role");
            b.Property(e => e.Status).HasColumnName("status");
            b.Property(e => e.Dials).HasColumnName("dials");
            b.Property(e => e.Addresses).HasColumnName("addresses").IsRequired();
            b.Property(e => e.PeerSiteId).HasColumnName("peer_site_id");
            b.Property(e => e.PeerName).HasColumnName("peer_name");
            b.Property(e => e.PeerCa).HasColumnName("peer_ca");
            b.Property(e => e.IdentityUserId).HasColumnName("identity_user_id");
            b.Property(e => e.SecretHash).HasColumnName("secret_hash");
            b.Property(e => e.InvitationExpiresAt).HasColumnName("invitation_expires_at");
            b.Property(e => e.CreatedAt).HasColumnName("created_at");
            b.Property(e => e.CreatedBy).HasColumnName("created_by");
            b.Property(e => e.PairedAt).HasColumnName("paired_at");
            b.Property(e => e.RevokedAt).HasColumnName("revoked_at");
            if (postgres)
            {
                b.Property(e => e.Addresses).HasColumnType("jsonb");
            }

            // One link between two sites: the database has the last word when two nodes pair at once.
            b.HasIndex(e => e.PeerSiteId).IsUnique().HasFilter("peer_site_id IS NOT NULL AND revoked_at IS NULL");
        });
    }
}

internal sealed class FederationPostgresDbContext(DbContextOptions options, StorageContextInfo info) : FederationDbContext(options, info);

/// <summary>A link as stored.</summary>
internal sealed class LinkRecord : IVersioned
{
    public Guid Id { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>A <see cref="Contracts.FederationRole"/>.</summary>
    public short Role { get; set; }

    /// <summary>A <see cref="Contracts.FederationLinkStatus"/>.</summary>
    public short Status { get; set; }

    public bool Dials { get; set; }

    /// <summary>A JSON array of https addresses.</summary>
    public string Addresses { get; set; } = "[]";

    public Guid? PeerSiteId { get; set; }

    public string? PeerName { get; set; }

    /// <summary>The site CA of the other site (DER): the only one trusted for this link.</summary>
    public byte[]? PeerCa { get; set; }

    public Guid? IdentityUserId { get; set; }

    /// <summary>The SHA-256 of the secret of the invitation; never the secret.</summary>
    public byte[]? SecretHash { get; set; }

    public DateTimeOffset? InvitationExpiresAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public Guid CreatedBy { get; set; }

    public DateTimeOffset? PairedAt { get; set; }

    public DateTimeOffset? RevokedAt { get; set; }

    public long RowVersion { get; set; }
}
