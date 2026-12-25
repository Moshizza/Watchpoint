using System.Linq.Expressions;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Watchpoint.Portal.Accounts;
using Watchpoint.Portal.Audit;
using Watchpoint.Portal.Orders;
using Watchpoint.Portal.SignIn;

namespace Watchpoint.Portal.Storage;

/// <summary>The portal's own database (spec LPT §2), schema <c>portal</c>. It shares nothing with the database of a site.</summary>
internal sealed class PortalDbContext(DbContextOptions<PortalDbContext> options) : IdentityUserContext<PortalUser, Guid>(options)
{
    public const string Schema = "portal";

    public DbSet<Organisation> Organisations => Set<Organisation>();

    public DbSet<PartnerCustomer> PartnerCustomers => Set<PartnerCustomer>();

    public DbSet<UserRole> UserRoles => Set<UserRole>();

    public DbSet<PortalSession> Sessions => Set<PortalSession>();

    public DbSet<ServiceAccount> ServiceAccounts => Set<ServiceAccount>();

    public DbSet<Product> Products => Set<Product>();

    public DbSet<Order> Orders => Set<Order>();

    public DbSet<OrderSite> OrderSites => Set<OrderSite>();

    public DbSet<AuditEntry> Audit => Set<AuditEntry>();

    /// <summary>Reads a person and locks the row until the transaction ends: what comes at the same moment counts one after the other.</summary>
    public async Task<PortalUser?> LockUserAsync(Expression<Func<PortalUser, bool>> which, CancellationToken ct)
    {
        var id = await Users.Where(which).Select(u => (Guid?)u.Id).SingleOrDefaultAsync(ct);
        return id is null
            ? null
            : await Users.FromSql($"SELECT * FROM portal.users WHERE id = {id} FOR UPDATE").Include(u => u.Organisation).Include(u => u.Roles).SingleAsync(ct);
    }

    /// <summary>The settings that the portal, the migrations and the tests share.</summary>
    public static void Configure(DbContextOptionsBuilder options, string? connectionString) => options
        .UseNpgsql(connectionString, npgsql => npgsql.MigrationsHistoryTable("migrations", Schema))
        .UseSnakeCaseNamingConvention()

        // The tables of Identity that the portal has no use for are left out on purpose.
        .ConfigureWarnings(warnings => warnings.Ignore(CoreEventId.MappedEntityTypeIgnoredWarning));

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.HasDefaultSchema(Schema);
        builder.Ignore<IdentityUserClaim<Guid>>();
        builder.Ignore<IdentityUserToken<Guid>>();

        builder.Entity<Organisation>(organisation =>
        {
            organisation.ToTable("organisations");
            organisation.Property(o => o.Kind).HasConversion<string>().HasMaxLength(20);
            organisation.Property(o => o.Reference).HasMaxLength(50);
            organisation.Property(o => o.Name).HasMaxLength(200);
            organisation.HasIndex(o => o.Reference).IsUnique();
        });
        builder.Entity<PartnerCustomer>(relation =>
        {
            relation.ToTable("partner_customers");
            relation.HasKey(p => new { p.PartnerId, p.CustomerId });
            relation.HasOne<Organisation>().WithMany().HasForeignKey(p => p.PartnerId).OnDelete(DeleteBehavior.Restrict);
            relation.HasOne<Organisation>().WithMany().HasForeignKey(p => p.CustomerId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<PortalUser>(user =>
        {
            user.ToTable("users");
            user.Ignore(u => u.PhoneNumber).Ignore(u => u.PhoneNumberConfirmed);
            user.Property(u => u.DisplayName).HasMaxLength(200);
            user.Property(u => u.Language).HasMaxLength(2);
            user.HasOne(u => u.Organisation).WithMany().HasForeignKey(u => u.OrganisationId).OnDelete(DeleteBehavior.Restrict);
            user.HasMany(u => u.Roles).WithOne().HasForeignKey(r => r.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<IdentityUserLogin<Guid>>().ToTable("user_logins");
        builder.Entity<UserRole>(role =>
        {
            role.ToTable("user_roles");
            role.HasKey(r => new { r.UserId, r.Role });
            role.Property(r => r.Role).HasMaxLength(30);
        });
        builder.Entity<PortalSession>(session =>
        {
            session.ToTable("sessions");
            session.Property(s => s.Stage).HasConversion<string>().HasMaxLength(20);
            session.HasOne<PortalUser>().WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Restrict);
            session.HasIndex(s => s.UserId);
            session.HasIndex(s => s.CreatedAt);
        });
        builder.Entity<ServiceAccount>(account =>
        {
            account.ToTable("service_accounts");
            account.Property(a => a.Name).HasMaxLength(200);
            account.HasIndex(a => a.TokenHash).IsUnique();
        });
        builder.Entity<Product>(product =>
        {
            product.ToTable("products");
            product.HasKey(p => p.Code);
            product.Property(p => p.Code).HasMaxLength(50);
            product.Property(p => p.Name).HasMaxLength(200);
            product.Property(p => p.Kind).HasConversion<string>().HasMaxLength(20);
            product.Property(p => p.Value).HasMaxLength(100);
        });
        builder.Entity<Order>(order =>
        {
            order.ToTable("orders");
            order.Property(o => o.Number).HasMaxLength(50);
            order.Property(o => o.Model).HasConversion<string>().HasMaxLength(20);
            order.HasIndex(o => o.Number).IsUnique();
            order.HasOne<Organisation>().WithMany().HasForeignKey(o => o.CustomerId).OnDelete(DeleteBehavior.Restrict);
            order.HasOne<Organisation>().WithMany().HasForeignKey(o => o.PartnerId).OnDelete(DeleteBehavior.Restrict);
            order.HasMany(o => o.Sites).WithOne().HasForeignKey(s => s.OrderId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<OrderSite>(site =>
        {
            site.ToTable("order_sites");
            site.Property(s => s.CodeEnding).HasMaxLength(5);
            site.Property(s => s.InstallationId).HasMaxLength(100);
            site.HasIndex(s => new { s.OrderId, s.Number }).IsUnique();
            site.HasIndex(s => s.CodeHash).IsUnique();
            site.HasMany(s => s.Items).WithOne().HasForeignKey(i => i.OrderSiteId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<OrderItem>(item =>
        {
            item.ToTable("order_items");
            item.Property(i => i.ProductCode).HasMaxLength(50);
            item.Property(i => i.Kind).HasConversion<string>().HasMaxLength(20);
            item.Property(i => i.Value).HasMaxLength(100);
        });
        builder.Entity<AuditEntry>(audit =>
        {
            audit.ToTable("audit");
            audit.Property(a => a.Action).HasMaxLength(100);
            audit.Property(a => a.Details).HasColumnType("jsonb");
            audit.HasIndex(a => a.At);
        });
    }
}
