using System.Linq.Expressions;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Watchpoint.Portal.Accounts;
using Watchpoint.Portal.Audit;
using Watchpoint.Portal.CheckIn;
using Watchpoint.Portal.Issuance;
using Watchpoint.Portal.Orders;
using Watchpoint.Portal.Renewals;
using Watchpoint.Portal.Requests;
using Watchpoint.Portal.Review;
using Watchpoint.Portal.SignIn;
using Watchpoint.Portal.Sites;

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

    public DbSet<Installation> Installations => Set<Installation>();

    public DbSet<SiteFlag> Flags => Set<SiteFlag>();

    public DbSet<IssuedLicence> Licences => Set<IssuedLicence>();

    public DbSet<LicenceDraft> LicenceDrafts => Set<LicenceDraft>();

    public DbSet<LicenceRequest> Requests => Set<LicenceRequest>();

    public DbSet<RequestLine> RequestLines => Set<RequestLine>();

    public DbSet<RequestComment> RequestComments => Set<RequestComment>();

    public DbSet<RequestHardware> RequestHardware => Set<RequestHardware>();

    public DbSet<CheckInEntry> CheckIns => Set<CheckInEntry>();

    public DbSet<Reminder> Reminders => Set<Reminder>();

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
            user.Property(u => u.RenewalMails).HasDefaultValue(true).HasSentinel(true);
            user.Property(u => u.LicenceMails).HasDefaultValue(true).HasSentinel(true);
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
        builder.Entity<Installation>(installation =>
        {
            installation.ToTable("installations");
            installation.Property(i => i.Id).HasMaxLength(100);
            installation.Property(i => i.Name).HasMaxLength(200);
            installation.Property(i => i.Country).HasMaxLength(2);
            installation.Property(i => i.WatchpointVersion).HasMaxLength(50);
            installation.HasOne<Organisation>().WithMany().HasForeignKey(i => i.CustomerId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<SiteFlag>(flag =>
        {
            flag.ToTable("site_flags");
            flag.Property(f => f.Kind).HasConversion<string>().HasMaxLength(30);
            flag.Property(f => f.Details).HasColumnType("jsonb");
            flag.Property(f => f.Remark).HasMaxLength(500);
            flag.HasOne<Installation>().WithMany().HasForeignKey(f => f.InstallationId).OnDelete(DeleteBehavior.Restrict);
            flag.HasIndex(f => new { f.InstallationId, f.Kind }).IsUnique().HasFilter("closed_at IS NULL");
        });
        builder.Entity<LicenceRequest>(request =>
        {
            request.ToTable("requests");
            request.Property(r => r.Kind).HasConversion<string>().HasMaxLength(20);
            request.Property(r => r.Status).HasConversion<string>().HasMaxLength(20);
            request.Property(r => r.LicenceType).HasConversion<string>().HasMaxLength(20);
            request.Property(r => r.Message).HasMaxLength(2000);
            request.Property(r => r.Revision).IsConcurrencyToken();
            request.HasOne<Installation>().WithMany().HasForeignKey(r => r.InstallationId).OnDelete(DeleteBehavior.Restrict);
            request.HasOne<OrderSite>().WithMany().HasForeignKey(r => r.OrderSiteId).OnDelete(DeleteBehavior.Restrict);
            request.HasIndex(r => new { r.InstallationId, r.ReceivedAt });
            request.HasIndex(r => new { r.Status, r.ReceivedAt });
        });
        builder.Entity<RequestLine>(line =>
        {
            line.ToTable("request_lines");
            line.HasKey(l => new { l.RequestId, l.OrderItemId });
            line.HasOne<LicenceRequest>().WithMany().HasForeignKey(l => l.RequestId).OnDelete(DeleteBehavior.Restrict);
            line.HasOne<OrderItem>().WithMany().HasForeignKey(l => l.OrderItemId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<RequestComment>(comment =>
        {
            comment.ToTable("request_comments");
            comment.Property(c => c.Text).HasMaxLength(2000);
            comment.HasOne<LicenceRequest>().WithMany().HasForeignKey(c => c.RequestId).OnDelete(DeleteBehavior.Restrict);
            comment.HasOne<PortalUser>().WithMany().HasForeignKey(c => c.AuthorId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<RequestHardware>(hardware =>
        {
            hardware.ToTable("request_hardware");
            hardware.HasKey(h => new { h.RequestId, h.NodeId, h.Component });
            hardware.Property(h => h.NodeId).HasMaxLength(100);
            hardware.Property(h => h.Component).HasMaxLength(10);
            hardware.Property(h => h.Hash).HasMaxLength(32);
            hardware.HasOne<LicenceRequest>().WithMany().HasForeignKey(h => h.RequestId).OnDelete(DeleteBehavior.Restrict);
            hardware.HasIndex(h => new { h.Hash, h.Component });
        });
        builder.Entity<IssuedLicence>(licence =>
        {
            licence.ToTable("licences");
            licence.HasKey(l => new { l.LicenceId, l.Version });
            licence.Property(l => l.LicenceId).HasMaxLength(100);
            licence.Property(l => l.Edition).HasMaxLength(50);
            licence.Property(l => l.Model).HasConversion<string>().HasMaxLength(20);
            licence.HasIndex(l => l.Until);
            licence.HasOne<Installation>().WithMany().HasForeignKey(l => l.InstallationId).OnDelete(DeleteBehavior.Restrict);
            licence.HasIndex(l => l.RequestId).IsUnique();
            licence.HasOne<LicenceRequest>().WithMany().HasForeignKey(l => l.RequestId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<LicenceDraft>(draft =>
        {
            draft.ToTable("licence_drafts");
            draft.HasKey(d => d.RequestId);
            draft.Property(d => d.LicenceId).HasMaxLength(100);
            draft.HasOne<LicenceRequest>().WithOne().HasForeignKey<LicenceDraft>(d => d.RequestId).OnDelete(DeleteBehavior.Restrict);
            draft.HasOne<Installation>().WithMany().HasForeignKey(d => d.InstallationId).OnDelete(DeleteBehavior.Restrict);
            draft.HasIndex(d => new { d.LicenceId, d.Version }).IsUnique();
        });
        builder.Entity<CheckInEntry>(checkIn =>
        {
            checkIn.ToTable("check_ins");
            checkIn.Property(c => c.LicenceId).HasMaxLength(100);
            checkIn.Property(c => c.Usage).HasColumnType("jsonb");
            checkIn.Property(c => c.Address).HasMaxLength(50);
            checkIn.HasOne<Installation>().WithMany().HasForeignKey(c => c.InstallationId).OnDelete(DeleteBehavior.Restrict);
            checkIn.HasIndex(c => new { c.InstallationId, c.At });
        });
        builder.Entity<Reminder>(reminder =>
        {
            reminder.ToTable("reminders");
            reminder.HasKey(r => new { r.UserId, r.LicenceId, r.Version, r.Days });
            reminder.Property(r => r.LicenceId).HasMaxLength(100);
            reminder.HasOne<IssuedLicence>().WithMany().HasForeignKey(r => new { r.LicenceId, r.Version }).OnDelete(DeleteBehavior.Restrict);
            reminder.HasOne<PortalUser>().WithMany().HasForeignKey(r => r.UserId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<AuditEntry>(audit =>
        {
            audit.ToTable("audit");
            audit.Property(a => a.Action).HasMaxLength(100);
            audit.Property(a => a.Details).HasColumnType("jsonb");
            audit.HasIndex(a => a.At);
            audit.HasIndex(a => a.SubjectId);
        });
    }
}
