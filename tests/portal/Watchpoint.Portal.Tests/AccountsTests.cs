using System.Net;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Shouldly;
using Watchpoint.Portal.Accounts;
using Watchpoint.Portal.Audit;
using Xunit;

namespace Watchpoint.Portal.Tests;

/// <summary>Who may do and see what (spec LPT §4).</summary>
public sealed class AccountsTests(PortalDatabase database)
{
    // The table of LPT §4.1, written out a second time on purpose.
    [Theory]
    [InlineData("customer.admin", "ReadSites ReadLicences ReadRequests CreateRequests ReadUsers WriteUsers")]
    [InlineData("customer.user", "ReadSites ReadLicences ReadRequests CreateRequests")]
    [InlineData("partner.admin", "ReadOrganisations ReadOrders ReadSites ReadLicences ReadRequests CreateRequests ReadUsers WriteUsers")]
    [InlineData("partner.user", "ReadOrganisations ReadOrders ReadSites ReadLicences ReadRequests CreateRequests")]
    [InlineData("staff.sales", "ReadOrganisations WriteOrganisations ReadUsers WriteUsers ReadOrders WriteOrders ImportOrders ReadSites ReadLicences ReadRequests ReadReports")]
    [InlineData("staff.licensing", "ReadOrganisations ReadOrders ReadSites ReadLicences ReadRequests ReviewRequests IssueLicences ReadReports")]
    [InlineData("staff.admin", "ReadOrganisations ReadUsers WriteStaff ReadOrders ReadSites ReadLicences ReadRequests ReadReports WriteSettings ReadAudit")]
    [InlineData("staff.viewer", "ReadOrganisations ReadOrders ReadSites ReadLicences ReadRequests ReadReports")]
    public void LPT_U_001_Each_role_has_exactly_the_permissions_of_the_table(string role, string permissions) =>
        Roles.Matrix[role].Select(p => p.ToString()).Order().ShouldBe(permissions.Split(' ').Order());

    [Fact]
    public async Task LPT_U_002_Every_endpoint_asks_for_a_permission_or_is_for_everybody_on_purpose()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        var open = portal.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.Metadata.GetMetadata<IAllowAnonymous>() is not null || !Enum.TryParse<Permission>(e.Metadata.GetMetadata<IAuthorizeData>()?.Policy, out _))
            .Select(e => e.RoutePattern.RawText!).ToList();
        open.ShouldAllBe(path => path.StartsWith("/api/v1/session", StringComparison.Ordinal) || path.StartsWith("/health/", StringComparison.Ordinal)
            || path == "/api/v1/requests" || path == "/api/v1/requests/{id:guid}" || path == "/api/v1/checkin" || path == "/api/v1/time"
            // The two pages, which hold nothing of anybody.
            || path == "/staff" || path == "/staff/{**page}" || path == "/{**page}");

        using var nobody = portal.Browser();
        (await nobody.StatusAsync(HttpMethod.Get, "organisations")).ShouldBe(HttpStatusCode.Unauthorized);
        using var viewer = await portal.SignedInAsync(null, Roles.StaffViewer);
        (await viewer.StatusAsync(HttpMethod.Get, "organisations")).ShouldBe(HttpStatusCode.OK);
        (await viewer.StatusAsync(HttpMethod.Post, "organisations", new { kind = "customer", reference = "C-1", name = "Bank", requireSecondFactor = false })).ShouldBe(HttpStatusCode.Forbidden);
        (await viewer.StatusAsync(HttpMethod.Get, "audit")).ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task LPT_U_003_A_partner_sees_itself_and_its_customers_and_nothing_of_anybody_else()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        var mine = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        var other = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        var partner = await portal.AddOrganisationAsync(OrganisationKind.Partner, false, mine);
        var rival = await portal.AddOrganisationAsync(OrganisationKind.Partner, false, mine, other);
        var customerUser = await portal.AddUserAsync(mine, Roles.CustomerUser);

        using var browser = await portal.SignedInAsync(partner, Roles.PartnerAdmin);
        (await browser.JsonAsync(HttpMethod.Get, "organisations")).EnumerateArray().Select(o => o.GetProperty("id").GetGuid()).ShouldBe([mine.Id, partner.Id], ignoreOrder: true);
        (await browser.StatusAsync(HttpMethod.Get, $"organisations/{mine.Id}")).ShouldBe(HttpStatusCode.OK);

        // Somebody else's and one that does not exist are the same answer.
        var foreign = await browser.RefusalAsync(HttpMethod.Get, $"organisations/{other.Id}");
        foreign.ShouldBe((HttpStatusCode.NotFound, "portal.not_found"));
        (await browser.RefusalAsync(HttpMethod.Get, $"organisations/{rival.Id}")).ShouldBe(foreign);
        (await browser.RefusalAsync(HttpMethod.Get, $"organisations/{Guid.NewGuid()}")).ShouldBe(foreign);

        // The accounts of its customers are not its own.
        (await browser.JsonAsync(HttpMethod.Get, "users")).GetArrayLength().ShouldBe(1);
        (await browser.StatusAsync(HttpMethod.Put, $"users/{customerUser.Id}", Change(Roles.CustomerAdmin))).ShouldBe(HttpStatusCode.NotFound);
        (await browser.StatusAsync(HttpMethod.Delete, $"users/{customerUser.Id}/second-factor")).ShouldBe(HttpStatusCode.NotFound);
        (await browser.StatusAsync(HttpMethod.Post, "users", NewUser(mine, "new@example.com", Roles.CustomerUser))).ShouldBe(HttpStatusCode.NotFound);

        // The relation ends: so does the view.
        using var sales = await portal.SignedInAsync(null, Roles.StaffSales);
        (await sales.StatusAsync(HttpMethod.Delete, $"organisations/{partner.Id}/customers/{mine.Id}")).ShouldBe(HttpStatusCode.NoContent);
        (await browser.StatusAsync(HttpMethod.Get, $"organisations/{mine.Id}")).ShouldBe(HttpStatusCode.NotFound);
        (await sales.StatusAsync(HttpMethod.Put, $"organisations/{partner.Id}/customers/{mine.Id}")).ShouldBe(HttpStatusCode.NoContent);
        (await browser.StatusAsync(HttpMethod.Get, $"organisations/{mine.Id}")).ShouldBe(HttpStatusCode.OK);
        (await portal.AuditAsync(mine.Id)).ShouldBe(["partner.customerRemoved", "partner.customerAdded"]);
    }

    [Fact]
    public async Task LPT_U_117_One_account_is_shown_only_to_who_may_see_its_organisation()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        var bank = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        var partner = await portal.AddOrganisationAsync(OrganisationKind.Partner, false, bank);
        var clerk = await portal.AddUserAsync(bank, Roles.CustomerUser);

        using var administrator = await portal.SignedInAsync(bank, Roles.CustomerAdmin);
        var shown = await administrator.JsonAsync(HttpMethod.Get, $"users/{clerk.Id}");
        shown.GetProperty("email").GetString().ShouldBe(clerk.Email);
        shown.GetProperty("organisationId").GetGuid().ShouldBe(bank.Id);

        // Somebody else's, also a customer's for its partner, and one that does not exist are the same answer.
        using var other = await portal.SignedInAsync(partner, Roles.PartnerAdmin);
        (await other.RefusalAsync(HttpMethod.Get, $"users/{clerk.Id}")).ShouldBe((HttpStatusCode.NotFound, "portal.not_found"));
        (await other.RefusalAsync(HttpMethod.Get, $"users/{Guid.NewGuid()}")).ShouldBe((HttpStatusCode.NotFound, "portal.not_found"));
        using var user = await portal.SignedInAsync(bank, Roles.CustomerUser);
        (await user.StatusAsync(HttpMethod.Get, $"users/{clerk.Id}")).ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task LPT_U_076_An_administrator_manages_the_accounts_of_the_own_organisation_only()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        var bank = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        var other = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        var stranger = await portal.AddUserAsync(other, Roles.CustomerUser);
        var admin = await portal.AddUserAsync(bank, Roles.CustomerAdmin);
        using var browser = await portal.SignedInAsync(admin);

        var created = await browser.JsonAsync(HttpMethod.Post, "users", NewUser(bank, "amina@example.com", Roles.CustomerUser));
        var id = created.GetProperty("id").GetGuid();
        var (mail, invited, _) = portal.Mails.Next();
        (mail.To, invited).ShouldBe(("amina@example.com", id));
        mail.Subject.ShouldBe("Votre compte du portail de licences Watchpoint");
        (await portal.AuditAsync(id)).ShouldBe(["account.created"]);

        // An address that has an account at somebody else's: refused without the reason.
        (await browser.RefusalAsync(HttpMethod.Post, "users", NewUser(bank, stranger.Email!.ToUpperInvariant(), Roles.CustomerUser)))
            .ShouldBe((HttpStatusCode.Conflict, "portal.user.not_created"));
        (await browser.StatusAsync(HttpMethod.Post, "users", NewUser(other, "x@example.com", Roles.CustomerUser))).ShouldBe(HttpStatusCode.NotFound);

        // No role of a partner or of the staff, and no change of the own rights.
        foreach (var role in new[] { Roles.PartnerAdmin, Roles.StaffAdmin, "customer.owner" })
        {
            (await browser.RefusalAsync(HttpMethod.Put, $"users/{id}", Change(role))).ShouldBe((HttpStatusCode.BadRequest, "portal.role.not_allowed"));
        }

        (await browser.RefusalAsync(HttpMethod.Put, $"users/{admin.Id}", Change(Roles.CustomerUser))).ShouldBe((HttpStatusCode.Conflict, "portal.user.own_account"));
        (await browser.StatusAsync(HttpMethod.Put, $"users/{id}", Change(Roles.CustomerAdmin))).ShouldBe(HttpStatusCode.OK);
        (await browser.JsonAsync(HttpMethod.Get, "users")).EnumerateArray().Select(u => u.GetProperty("roles")[0].GetString()).ShouldBe([Roles.CustomerAdmin, Roles.CustomerAdmin]);
    }

    [Fact]
    public async Task LPT_U_077_Staff_roles_are_given_by_a_staff_administrator_and_one_always_stays()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        var first = await portal.AddUserAsync(null, Roles.StaffAdmin);
        var second = await portal.AddUserAsync(null);
        using var sales = await portal.SignedInAsync(null, Roles.StaffSales);
        (await sales.StatusAsync(HttpMethod.Put, $"users/{second.Id}", Change(Roles.StaffSales))).ShouldBe(HttpStatusCode.NotFound);

        using var browser = await portal.SignedInAsync(first);
        (await browser.StatusAsync(HttpMethod.Put, $"users/{second.Id}", Change(Roles.StaffAdmin, Roles.StaffLicensing))).ShouldBe(HttpStatusCode.OK);
        (await browser.RefusalAsync(HttpMethod.Put, $"users/{second.Id}", Change(Roles.CustomerUser))).ShouldBe((HttpStatusCode.BadRequest, "portal.role.not_allowed"));

        // Both take the other's role at the same moment: one of them keeps it. The test holds the lock until both changes wait for it.
        using var other = await portal.SignedInAsync(second);
        await using (var gate = new NpgsqlConnection(portal.Owner))
        {
            await gate.OpenAsync(PortalHarness.Ct);
            await ScalarAsync(gate, "SELECT pg_advisory_lock(6041)::text");
            var changes = Task.WhenAll(
                browser.StatusAsync(HttpMethod.Put, $"users/{second.Id}", Change(Roles.StaffViewer)),
                other.StatusAsync(HttpMethod.Put, $"users/{first.Id}", Change(Roles.StaffViewer)));
            const string waiting = "SELECT count(*)::text FROM pg_locks WHERE locktype = 'advisory' AND NOT granted AND database = (SELECT oid FROM pg_database WHERE datname = current_database())";
            while (await ScalarAsync(gate, waiting) != "2")
            {
                changes.IsCompleted.ShouldBeFalse("both changes wait for each other");
                await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, PortalHarness.Ct);
            }

            await ScalarAsync(gate, "SELECT pg_advisory_unlock(6041)::text");
            (await changes).ShouldBe([HttpStatusCode.OK, HttpStatusCode.Conflict], ignoreOrder: true);
        }

        (await portal.WithDbAsync(db => db.UserRoles.CountAsync(r => r.Role == Roles.StaffAdmin, PortalHarness.Ct))).ShouldBe(1);
    }

    [Fact]
    public async Task LPT_U_123_Organisations_are_found_by_name_or_reference_and_kind()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        using var sales = await portal.SignedInAsync(null, Roles.StaffSales);
        var ids = new Dictionary<string, Guid>();
        foreach (var (kind, reference, name) in new[] { ("customer", "C-1", "Example Bank"), ("customer", "C-10", "Museum"), ("partner", "P-1", "Bank Integrators") })
        {
            ids[reference] = (await sales.JsonAsync(HttpMethod.Post, "organisations", new { kind, reference, name, requireSecondFactor = false })).GetProperty("id").GetGuid();
        }

        (await FoundAsync(sales, "search=bank")).ShouldBe(["C-1", "P-1"], ignoreOrder: true);
        (await FoundAsync(sales, "search=%20c-1%20")).ShouldBe(["C-1", "C-10"], ignoreOrder: true);
        (await FoundAsync(sales, "search=bank&kind=partner")).ShouldBe(["P-1"]);
        (await FoundAsync(sales, "search=C_1")).ShouldBeEmpty();
        (await sales.StatusAsync(HttpMethod.Get, "organisations?kind=company")).ShouldBe(HttpStatusCode.BadRequest);
        (await sales.StatusAsync(HttpMethod.Get, "organisations?kind=1")).ShouldBe(HttpStatusCode.BadRequest);

        // The whole reference finds the one, however many have it as a part of theirs.
        await portal.WithDbAsync(async db =>
        {
            db.Organisations.AddRange(Enumerable.Range(100, 101).Select(i => new Organisation { Id = new Guid(i, 0, 0, new byte[8]), Kind = OrganisationKind.Customer, Reference = $"C-1{i}", Name = "Shop" }));
            return await db.SaveChangesAsync(PortalHarness.Ct);
        });
        (await FoundAsync(sales, "search=C-1")).ShouldNotContain("C-1");
        (await FoundAsync(sales, "reference=C-1&kind=customer")).ShouldBe(["C-1"]);
        (await FoundAsync(sales, "reference=C-1&kind=partner")).ShouldBeEmpty();
        (await FoundAsync(sales, "reference=C-")).ShouldBeEmpty();

        // A partner finds its own customers only, and sees them by name.
        (await sales.StatusAsync(HttpMethod.Put, $"organisations/{ids["P-1"]}/customers/{ids["C-1"]}")).ShouldBe(HttpStatusCode.NoContent);
        using var partner = await portal.SignedInAsync(await portal.WithDbAsync(db => db.Organisations.SingleAsync(o => o.Reference == "P-1", PortalHarness.Ct)), Roles.PartnerUser);
        (await FoundAsync(partner, "search=C-1")).ShouldBe(["C-1"]);
        (await FoundAsync(partner, "reference=C-10")).ShouldBeEmpty();
        var customer = (await partner.JsonAsync(HttpMethod.Get, $"organisations/{ids["P-1"]}")).GetProperty("customers").EnumerateArray().Single();
        (customer.GetProperty("id").GetGuid(), customer.GetProperty("reference").GetString(), customer.GetProperty("name").GetString()).ShouldBe((ids["C-1"], "C-1", "Example Bank"));

        static async Task<string?[]> FoundAsync(Browser browser, string query) =>
            [.. (await browser.JsonAsync(HttpMethod.Get, $"organisations?{query}")).EnumerateArray().Select(o => o.GetProperty("reference").GetString())];
    }

    [Fact]
    public async Task LPT_U_124_The_record_has_the_names_of_who_acted_and_of_the_organisation()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        using var administrator = await portal.SignedInAsync(null, Roles.StaffAdmin, Roles.StaffSales);
        await administrator.JsonAsync(HttpMethod.Post, "organisations", new { kind = "customer", reference = "C-1", name = "Bank", requireSecondFactor = false });
        await administrator.JsonAsync(HttpMethod.Put, "products", new { code = "WP-PRO", name = "Professional", kind = "edition", value = "professional", amount = 1, disabled = false });
        var token = (await administrator.JsonAsync(HttpMethod.Post, "service-accounts", new { name = "ERP" })).GetProperty("token").GetString();
        using var erp = new Browser(portal.Server) { Token = token };
        await erp.JsonAsync(HttpMethod.Post, "orders", new { number = "SO-1", customer = "C-1", model = "trial", until = DateOnly.FromDateTime(portal.Time.GetUtcNow().UtcDateTime), lines = new[] { new { product = "WP-PRO", quantity = 1 } } });
        await portal.WithDbAsync(async db =>
        {
            db.Record(portal.Time.GetUtcNow(), null, "request.received", null);
            return await db.SaveChangesAsync(PortalHarness.Ct);
        });

        (await administrator.JsonAsync(HttpMethod.Get, "audit")).EnumerateArray()
            .Select(a => $"{a.GetProperty("action")} {a.GetProperty("actorName")} {a.GetProperty("organisationName")}")
            .ShouldBe(["request.received  ", "order.created ERP Bank", "serviceAccount.created Somebody ", "product.set Somebody ", "organisation.created Somebody Bank"]);
    }

    [Fact]
    public async Task LPT_U_078_Organisations_are_checked_and_a_disabled_one_loses_its_sessions()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        using var sales = await portal.SignedInAsync(null, Roles.StaffSales);
        var created = await sales.JsonAsync(HttpMethod.Post, "organisations", new { kind = "customer", reference = "C-0456", name = " Example Bank ", requireSecondFactor = true });
        created.GetProperty("name").GetString().ShouldBe("Example Bank");
        (await sales.RefusalAsync(HttpMethod.Post, "organisations", new { kind = "partner", reference = "C-0456", name = "Again", requireSecondFactor = false }))
            .ShouldBe((HttpStatusCode.Conflict, "portal.organisation.reference_in_use"));
        (await sales.StatusAsync(HttpMethod.Post, "organisations", new { kind = "company", reference = "C-1", name = "x", requireSecondFactor = false })).ShouldBe(HttpStatusCode.BadRequest);
        (await sales.StatusAsync(HttpMethod.Post, "organisations", new { kind = "customer", reference = "C-1", name = "a\nb", requireSecondFactor = false })).ShouldBe(HttpStatusCode.BadRequest);
        (await sales.StatusAsync(HttpMethod.Post, "organisations", new { kind = "customer", reference = "C-1", name = "x", requireSecondFactor = false, id = Guid.NewGuid() })).ShouldBe(HttpStatusCode.BadRequest);

        var bank = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        using var user = await portal.SignedInAsync(bank, Roles.CustomerAdmin);
        (await user.StageAsync()).ShouldBe("complete");
        (await sales.StatusAsync(HttpMethod.Put, $"organisations/{bank.Id}", new { name = bank.Name, requireSecondFactor = false, disabled = true })).ShouldBe(HttpStatusCode.OK);
        (await user.StageAsync()).ShouldBe("none");
        (await portal.AuditAsync(bank.Id)).ShouldBe(["organisation.changed"]);
    }

    private static async Task<string?> ScalarAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return (string?)await command.ExecuteScalarAsync(PortalHarness.Ct);
    }

    private static object NewUser(Organisation organisation, string email, params string[] roles) =>
        new { organisationId = organisation.Id, email, displayName = "Amina", language = "fr", roles };

    private static object Change(params string[] roles) => new { displayName = "Somebody", language = "ar", roles, disabled = false };
}
