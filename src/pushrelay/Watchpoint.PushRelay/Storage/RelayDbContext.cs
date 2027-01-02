using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Watchpoint.PushRelay.Push;
using Watchpoint.PushRelay.Requests;
using Watchpoint.PushRelay.Sites;
using Watchpoint.PushRelay.Tokens;

namespace Watchpoint.PushRelay.Storage;

/// <summary>The relay's own database, schema <c>relay</c>. No message is ever in it.</summary>
internal sealed class RelayDbContext(DbContextOptions<RelayDbContext> options) : DbContext(options)
{
    public const string Schema = "relay";

    public DbSet<Site> Sites => Set<Site>();

    public DbSet<PhoneToken> Tokens => Set<PhoneToken>();

    public DbSet<RevokedLicence> RevokedLicences => Set<RevokedLicence>();

    public DbSet<QuotaUse> QuotaUses => Set<QuotaUse>();

    public DbSet<TakenRequest> TakenRequests => Set<TakenRequest>();

    /// <summary>The settings that the relay, the migrations and the tests share.</summary>
    public static void Configure(DbContextOptionsBuilder options, string? connectionString) => options
        .UseNpgsql(connectionString, npgsql => npgsql.MigrationsHistoryTable("migrations", Schema))
        .UseSnakeCaseNamingConvention();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);
        modelBuilder.Entity<Site>(site =>
        {
            site.ToTable("sites");
            site.Property(s => s.InstallationId).HasMaxLength(100);
            site.Property(s => s.LicenceId).HasMaxLength(100);
            site.HasIndex(s => s.InstallationId).IsUnique();
            site.HasIndex(s => s.LicenceId);
        });
        modelBuilder.Entity<PhoneToken>(token =>
        {
            token.ToTable("tokens");
            token.Property(t => t.Platform).HasConversion<string>().HasMaxLength(10);
            token.Property(t => t.App).HasMaxLength(200);
            token.Property(t => t.Language).HasMaxLength(2);
            token.HasIndex(t => new { t.SiteId, t.Lookup }).IsUnique();
            token.HasIndex(t => t.UsedAt);
            token.HasOne<Site>().WithMany().HasForeignKey(t => t.SiteId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<RevokedLicence>(licence =>
        {
            licence.ToTable("revoked_licences");
            licence.HasKey(l => l.LicenceId);
            licence.Property(l => l.LicenceId).HasMaxLength(100);
        });
        modelBuilder.Entity<QuotaUse>(use =>
        {
            use.ToTable("quota_uses");
            use.HasKey(u => new { u.SiteId, u.Critical, u.Daily, u.Since });
            use.HasIndex(u => u.Since);
            use.HasOne<Site>().WithMany().HasForeignKey(u => u.SiteId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<TakenRequest>(taken =>
        {
            taken.ToTable("taken_requests");
            taken.HasKey(t => t.Hash);
            taken.HasIndex(t => t.ExpiresAt);
        });
    }
}

/// <summary>For <c>dotnet ef</c> only.</summary>
internal sealed class RelayDbContextFactory : IDesignTimeDbContextFactory<RelayDbContext>
{
    public RelayDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<RelayDbContext>();
        RelayDbContext.Configure(options, "Host=localhost");
        return new RelayDbContext(options.Options);
    }
}
