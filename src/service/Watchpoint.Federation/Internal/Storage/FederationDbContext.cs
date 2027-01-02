using Microsoft.EntityFrameworkCore;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Federation.Internal.Storage;

internal class FederationDbContext(DbContextOptions options, StorageContextInfo info) : ConfigurationDbContextBase(options, info)
{
    public const string ModuleName = "Federation";

    public DbSet<LinkRecord> Links => Set<LinkRecord>();

    public DbSet<LinkStateRecord> LinkStates => Set<LinkStateRecord>();

    public DbSet<ErasureRecord> Erasures => Set<ErasureRecord>();

    public DbSet<OpenErasureRecord> OpenErasures => Set<OpenErasureRecord>();

    public DbSet<CursorRecord> Cursors => Set<CursorRecord>();

    public DbSet<ChildSiteRecord> ChildSites => Set<ChildSiteRecord>();

    public DbSet<ReceivedAlarm> Alarms => Set<ReceivedAlarm>();

    public DbSet<ReceivedEvent> Events => Set<ReceivedEvent>();

    public DbSet<ReceivedState> States => Set<ReceivedState>();

    public DbSet<ReceivedDevice> Devices => Set<ReceivedDevice>();

    public DbSet<ReceivedLocation> Locations => Set<ReceivedLocation>();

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
            b.Property(e => e.Filter).HasColumnName("filter");
            if (postgres)
            {
                b.Property(e => e.Addresses).HasColumnType("jsonb");
                b.Property(e => e.Filter).HasColumnType("jsonb");
            }

            // One link between two sites: the database has the last word when two nodes pair at once.
            b.HasIndex(e => e.PeerSiteId).IsUnique().HasFilter("peer_site_id IS NOT NULL AND revoked_at IS NULL");
        });
        modelBuilder.Entity<LinkStateRecord>(b =>
        {
            b.ToTable("link_states");
            b.HasKey(e => e.LinkId);
            b.Property(e => e.LinkId).HasColumnName("link_id").ValueGeneratedNever();
            b.Property(e => e.Session).HasColumnName("session");
            b.Property(e => e.Node).HasColumnName("node").IsRequired();
            b.Property(e => e.Connected).HasColumnName("connected");
            b.Property(e => e.Since).HasColumnName("since");
            b.Property(e => e.SeenAt).HasColumnName("seen_at");
            b.Property(e => e.Reason).HasColumnName("reason");
            b.Property(e => e.Said).HasColumnName("said");
            b.Property(e => e.PeerVersion).HasColumnName("peer_version");
            b.Property(e => e.Protocol).HasColumnName("protocol");
            b.Property(e => e.ClockDifferenceMs).HasColumnName("clock_difference_ms");
            b.Property(e => e.Sites).HasColumnName("sites").IsRequired();
            b.HasOne<LinkRecord>().WithOne().HasForeignKey<LinkStateRecord>(e => e.LinkId).OnDelete(DeleteBehavior.Cascade);
            if (postgres)
            {
                b.Property(e => e.Sites).HasColumnType("jsonb");
            }
        });
        modelBuilder.Entity<ErasureRecord>(b =>
        {
            b.ToTable("erasures");
            b.HasKey(e => e.Id);
            b.Property(e => e.Id).HasColumnName("id").ValueGeneratedNever();
            b.Property(e => e.Before).HasColumnName("before");
            b.Property(e => e.Person).HasColumnName("person");
            b.Property(e => e.LinkId).HasColumnName("link_id");
            b.HasOne<LinkRecord>().WithMany().HasForeignKey(e => e.LinkId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<OpenErasureRecord>(b =>
        {
            b.ToTable("open_erasures");
            b.HasKey(e => new { e.ErasureId, e.LinkId });
            b.Property(e => e.ErasureId).HasColumnName("erasure_id");
            b.Property(e => e.LinkId).HasColumnName("link_id");
            b.HasOne<ErasureRecord>().WithMany().HasForeignKey(e => e.ErasureId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne<LinkRecord>().WithMany().HasForeignKey(e => e.LinkId).OnDelete(DeleteBehavior.Cascade);
        });
        Received.Build(modelBuilder);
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

    /// <summary>On the child: a <see cref="Contracts.FederationFilter"/>; <see langword="null"/> until somebody chose what is sent: nothing.</summary>
    public string? Filter { get; set; }

    public long RowVersion { get; set; }
}

/// <summary>How a link stands, written by the node that has its session; no configuration.</summary>
internal sealed class LinkStateRecord
{
    public Guid LinkId { get; set; }

    /// <summary>Counts the sessions: only the newest one may write for the link, here and in every table that its session fills.</summary>
    public long Session { get; set; }

    public string Node { get; set; } = string.Empty;

    public bool Connected { get; set; }

    /// <summary>Since when it is connected, or not.</summary>
    public DateTimeOffset Since { get; set; }

    /// <summary>When something last came from the other site.</summary>
    public DateTimeOffset? SeenAt { get; set; }

    /// <summary>The error code of why it is not connected.</summary>
    public string? Reason { get; set; }

    /// <summary>Whether the other site gave the reason itself.</summary>
    public bool Said { get; set; }

    public string? PeerVersion { get; set; }

    public int? Protocol { get; set; }

    /// <summary>The clock of the other site minus the one of this.</summary>
    public long? ClockDifferenceMs { get; set; }

    /// <summary>On the central: the child and the sites whose data reaches it, a JSON array; kept while the link is down.</summary>
    public string Sites { get; set; } = "[]";
}

/// <summary>Something that was erased at this site (spec FED §7).</summary>
internal sealed class ErasureRecord
{
    public Guid Id { get; set; }

    public DateTimeOffset Before { get; set; }

    /// <summary>The reference of the person, as long as a central may have to be told; <see langword="null"/> for all personal data.</summary>
    public string? Person { get; set; }

    /// <summary>The only link it is for.</summary>
    public Guid? LinkId { get; set; }
}

/// <summary>An erase that a central has not confirmed yet.</summary>
internal sealed class OpenErasureRecord
{
    public Guid ErasureId { get; set; }

    public Guid LinkId { get; set; }
}
