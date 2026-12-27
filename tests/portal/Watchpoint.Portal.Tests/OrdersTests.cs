using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Portal.Accounts;
using Watchpoint.Portal.Orders;
using Watchpoint.Portal.Storage;
using Xunit;

namespace Watchpoint.Portal.Tests;

/// <summary>Products, orders, their import and activation codes (spec LPT §5).</summary>
public sealed class OrdersTests(PortalDatabase database)
{
    [Fact]
    public async Task LPT_U_009_An_order_is_checked_and_every_wrong_line_is_named()
    {
        await using var portal = await StartAsync();
        using var sales = await portal.SignedInAsync(null, Roles.StaffSales);
        var today = DateOnly.FromDateTime(portal.Time.GetUtcNow().UtcDateTime);

        var good = await sales.JsonAsync(HttpMethod.Post, "orders", Order("SO-1", today.AddYears(10), Line("WP-PRO"), Line("WP-DU100", 3), Line("WP-SALTO"), Line("WP-ESS", site: 2)));
        good.GetProperty("sites").GetArrayLength().ShouldBe(2);
        var items = good.GetProperty("sites")[0].GetProperty("items").EnumerateArray().Select(i => $"{i.GetProperty("kind")} {i.GetProperty("value")} {i.GetProperty("quantity")}");
        items.ShouldBe(["edition professional 1", "deviceUnits  300", "feature int.salto 1"]);

        var refused = new (object Order, string Lines)[]
        {
            (Order("SO-1", today, Line("WP-PRO")), "1 order"),
            (Order("SO 2", today, Line("WP-PRO")), "1 order"),
            (Order("SO-2", today.AddDays(-1), Line("WP-PRO")), "1 until"),
            (Order("SO-2", today.AddYears(10).AddDays(1), Line("WP-PRO")), "1 until"),
            (Order("SO-2", today), "0 product"),
            (Order("SO-2", today, Line("WP-PRO"), Line("NOPE")), "2 product"),
            (Order("SO-2", today, Line("WP-PRO"), Line("WP-ESS")), "2 twice"),
            (Order("SO-2", today, Line("WP-SALTO"), Line("WP-SALTO")), "2 twice"),
            (Order("SO-2", today, Line("WP-PRO", 2), Line("WP-DU100", 0), Line("WP-DU100", 10_001), Line("WP-DU100", int.MaxValue)), "1 quantity, 2 quantity, 3 quantity, 4 quantity"),
            (Order("SO-2", today, Line("WP-PRO", site: 0), Line("WP-PRO", site: 101)), "1 site, 2 site"),
            (new { number = "SO-2", customer = "P-1", partner = "C-1", model = "trial", until = today, lines = new[] { Line("WP-PRO") } }, "1 customer, 1 partner"),
            (Order("SO-2", today, [.. Enumerable.Repeat(Line("WP-DU100"), 1001)]), "0 size"),
        };
        foreach (var (order, lines) in refused)
        {
            (await RefusedLinesAsync(sales, "orders", order)).ShouldBe(("portal.order.invalid", lines));
        }

        // The codes go into a CSV file with the number as it is: nothing in it moves a column or is a formula.
        foreach (var number in new[] { "SO,2", "SO;2", "SO\"2", "SO\n2", "SO-2\n", "SO\t2", "=2", "+2", "-2", "@2", "'2", "" })
        {
            (await RefusedLinesAsync(sales, "orders", Order(number, today, Line("WP-PRO")))).ShouldBe(("portal.order.invalid", "1 order"), number);
        }

        foreach (var countries in new[] { "Morocco", "ma", "MA,FR", "M1" })
        {
            (await RefusedLinesAsync(sales, "orders", new { number = "SO-2", customer = "C-1", model = "trial", until = today, countries, lines = new[] { Line("WP-PRO") } })).ShouldBe(("portal.order.invalid", "1 countries"));
        }

        (await sales.StatusAsync(HttpMethod.Post, "orders", new { number = "SO-2", customer = "C-1", partner = "P-1", model = "rented", until = today, lines = new[] { Line("WP-PRO") } })).ShouldBe(HttpStatusCode.BadRequest);
        (await portal.WithDbAsync(db => db.Orders.CountAsync(PortalHarness.Ct))).ShouldBe(1);
    }

    [Fact]
    public async Task LPT_U_010_A_csv_file_of_the_erp_becomes_orders_with_the_meaning_of_the_product_table()
    {
        await using var portal = await StartAsync();
        using var sales = await portal.SignedInAsync(null, Roles.StaffSales);

        // As a French Excel writes it: byte order mark, semicolons, quotes, Windows line ends, an empty line, columns in another order.
        var file = "\uFEFFOrder;Customer;Partner;Site;Product;Quantity;Model;Until\r\n"
            + "SO-1;C-1;P-1;1;WP-PRO;1;Perpetual;2030-06-30\r\n"
            + "SO-2;\"C-1\";;;\"WP-ESS\";1;subscription;2029-01-31\r\n\r\n"
            + "SO-1;C-1;P-1;1;WP-DU100;2;Perpetual;2030-06-30";
        var orders = (await sales.JsonAsync(HttpMethod.Post, "orders/import", file)).EnumerateArray().ToList();
        orders.Select(o => $"{o.GetProperty("number")} {o.GetProperty("model")} {o.GetProperty("until")} {o.GetProperty("partnerId").ValueKind}")
            .ShouldBe(["SO-1 perpetual 2030-06-30 String", "SO-2 subscription 2029-01-31 Null"]);
        orders[0].GetProperty("sites")[0].GetProperty("items").EnumerateArray().Select(i => (i.GetProperty("line").GetInt32(), i.GetProperty("quantity").GetInt32())).ShouldBe([(2, 1), (5, 200)]);

        // The countries are the only column that may be missing.
        var limited = await sales.JsonAsync(HttpMethod.Post, "orders/import", "order,customer,partner,model,until,site,product,quantity,countries\nSO-3,C-1,,nfr,2030-06-30,1,WP-PRO,1,MA FR MA");
        limited[0].GetProperty("countries").EnumerateArray().Select(c => c.GetString()).ShouldBe(["MA", "FR"]);

        // The table changes for the orders to come, not for those that are there.
        await sales.JsonAsync(HttpMethod.Put, "products", new { code = "WP-DU100", name = "Units", kind = "deviceUnits", amount = 50, value = (string?)null, disabled = false });
        var id = orders[0].GetProperty("id").GetGuid();
        (await sales.JsonAsync(HttpMethod.Get, $"orders/{id}")).GetProperty("sites")[0].GetProperty("items")[1].GetProperty("quantity").GetInt32().ShouldBe(200);
        (await portal.AuditAsync(id)).ShouldBe(["order.created"]);
    }

    [Fact]
    public async Task LPT_U_011_A_file_with_any_mistake_changes_nothing_and_names_its_lines()
    {
        await using var portal = await StartAsync();
        using var sales = await portal.SignedInAsync(null, Roles.StaffSales);
        const string header = "order,customer,partner,model,until,site,product,quantity\n";
        (await RefusedLinesAsync(sales, "orders/import", header + "SO-1,C-1,P-1,perpetual,2030-06-30,1,WP-PRO,1\nSO-2,C-9,P-1,perpetual,2030-06-30,1,WP-PRO,1\nSO-1,C-1,P-1,perpetual,2030-06-30,1,NOPE,1"))
            .ShouldBe(("portal.order.invalid", "4 product, 3 customer"));
        foreach (var (rows, lines) in new[]
        {
            ("SO-1,C-1,,perpetual,30/06/2030,1,WP-PRO,1", "2 until"),
            ("SO-1,C-1,,2,2030-06-30,1,WP-PRO,1\nSO-1,C-1,,+1,2030-06-30,1,WP-PRO,1", "2 model, 3 model"),
            ("SO-1,C-1,,perpetual,2030-06-30,1,WP-PRO,1.5\nSO-1,C-1,,perpetual,2030-06-30,x,WP-PRO,-1", "2 quantity, 3 quantity"),
            ("\"SO-1\nx\",C-1,,perpetual,2030-06-30,a,WP-PRO,1\nSO-1,C-1", "2 site, 4 columns"),
            ("SO-1,C-1,,perpetual,2030-06-30,1,WP-PRO,1\nSO-1,C-1,P-1,perpetual,2030-06-30,1,WP-DU100,1", "3 order"),
        })
        {
            (await RefusedLinesAsync(sales, "orders/import", header + rows)).ShouldBe(("portal.order.csv_invalid", lines));
        }

        (await RefusedLinesAsync(sales, "orders/import", "order,customer\nSO-1,C-1")).ShouldBe(("portal.order.csv_invalid", "1 columns"));
        (await RefusedLinesAsync(sales, "orders/import", header.Replace("\n", ",colour\n", StringComparison.Ordinal) + "SO-1,C-1,,perpetual,2030-06-30,1,WP-PRO,1,red")).ShouldBe(("portal.order.csv_invalid", "1 columns"));
        (await sales.StatusAsync(HttpMethod.Post, "orders/import", "")).ShouldBe(HttpStatusCode.BadRequest);
        (await sales.StatusAsync(HttpMethod.Post, "orders/import", header)).ShouldBe(HttpStatusCode.BadRequest);
        (await portal.WithDbAsync(db => db.Orders.CountAsync(PortalHarness.Ct))).ShouldBe(0);
    }

    [Fact]
    public async Task LPT_U_012_A_service_account_brings_orders_and_can_do_nothing_else()
    {
        await using var portal = await StartAsync();
        using var admin = await portal.SignedInAsync(null, Roles.StaffAdmin);
        var account = await admin.JsonAsync(HttpMethod.Post, "service-accounts", new { name = "ERP" });
        var token = account.GetProperty("token").GetString()!;
        (await admin.JsonAsync(HttpMethod.Get, "service-accounts"))[0].GetProperty("token").ValueKind.ShouldBe(JsonValueKind.Null);

        using var erp = new Browser(portal.Server) { Token = token };
        var order = await erp.JsonAsync(HttpMethod.Post, "orders", Order("SO-1", Until(portal), Line("WP-PRO")));
        var createdBy = await portal.WithDbAsync(db => db.Orders.Select(o => o.CreatedBy).SingleAsync(PortalHarness.Ct));
        createdBy.ShouldBe(account.GetProperty("id").GetGuid());
        foreach (var path in new[] { "orders", $"orders/{order.GetProperty("id")}", "organisations", "users", "products", "service-accounts", "audit" })
        {
            (await erp.StatusAsync(HttpMethod.Get, path)).ShouldBe(HttpStatusCode.Forbidden, path);
        }

        (await erp.StatusAsync(HttpMethod.Post, $"orders/{order.GetProperty("id")}/cancel")).ShouldBe(HttpStatusCode.Forbidden);

        // A wrong token is nobody, also in a browser in which somebody is signed in.
        using var wrong = new Browser(portal.Server) { Token = token[..^1] + (token[^1] == '0' ? '1' : '0') };
        wrong.Cookies.Add(admin.Cookies.GetCookies(new Uri(PortalHarness.Address)));
        (await wrong.StatusAsync(HttpMethod.Get, "service-accounts")).ShouldBe(HttpStatusCode.Unauthorized);

        (await admin.StatusAsync(HttpMethod.Delete, $"service-accounts/{account.GetProperty("id")}")).ShouldBe(HttpStatusCode.NoContent);
        (await erp.StatusAsync(HttpMethod.Post, "orders", Order("SO-2", Until(portal), Line("WP-PRO")))).ShouldBe(HttpStatusCode.Unauthorized);
        (await portal.AuditAsync(createdBy)).ShouldBe(["serviceAccount.created", "serviceAccount.disabled"]);
    }

    [Fact]
    public void LPT_U_013_A_code_finds_every_wrong_character_and_every_swap()
    {
        const string alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
        for (var round = 0; round < 50; round++)
        {
            var code = ActivationCode.Create();
            code.ShouldMatch("^[0-9A-HJKMNP-TV-Z]{5}(-[0-9A-HJKMNP-TV-Z]{5}){3}$");
            var normal = ActivationCode.Normalize(code)!;
            normal.ShouldBe(code.Replace("-", "", StringComparison.Ordinal));
            ActivationCode.Normalize(" " + code.ToLowerInvariant().Replace('0', 'o').Replace('1', 'l').Replace('-', ' ')).ShouldBe(normal);
            for (var i = 0; i < normal.Length; i++)
            {
                foreach (var c in alphabet.Where(c => c != normal[i]))
                {
                    ActivationCode.Normalize(normal[..i] + c + normal[(i + 1)..]).ShouldBeNull();
                }

                for (var j = i + 1; j < normal.Length; j++)
                {
                    var swapped = normal.ToCharArray();
                    (swapped[i], swapped[j]) = (swapped[j], swapped[i]);
                    (ActivationCode.Normalize(new string(swapped)) is null).ShouldBe(normal[i] != normal[j]);
                }
            }
        }

        foreach (var wrong in new[] { "", "0", new string('0', 19), new string('0', 21), new string('U', 20), new string('é', 20), new string('0', 5000) })
        {
            ActivationCode.Normalize(wrong).ShouldBeNull();
        }

        Enumerable.Range(0, 1000).Select(_ => ActivationCode.Create()).Distinct().Count().ShouldBe(1000);
    }

    [Fact]
    public async Task LPT_U_014_A_code_is_shown_once_is_not_kept_and_a_new_one_ends_it()
    {
        await using var portal = await StartAsync();
        using var sales = await portal.SignedInAsync(null, Roles.StaffSales);
        var created = await sales.JsonAsync(HttpMethod.Post, "orders", Order("SO-1", Until(portal), Line("WP-PRO"), Line("WP-ESS", site: 7)));
        var id = created.GetProperty("id").GetGuid();
        var codes = created.GetProperty("sites").EnumerateArray().Select(s => s.GetProperty("code").GetString()!).ToList();
        codes.Distinct().Count().ShouldBe(2);

        var again = await sales.JsonAsync(HttpMethod.Get, $"orders/{id}");
        again.GetProperty("sites").EnumerateArray().ShouldAllBe(s => s.GetProperty("code").ValueKind == JsonValueKind.Null);
        again.GetProperty("sites")[0].GetProperty("codeEnding").GetString().ShouldBe(codes[0][^5..]);
        (await portal.WithDbAsync(db => db.Audit.Select(a => a.Details).ToListAsync(PortalHarness.Ct))).ShouldAllBe(d => !codes.Any(d.Contains));

        (await UseAsync(portal, codes[0], "site-a")).ShouldBe(1);
        var replaced = (await sales.JsonAsync(HttpMethod.Post, $"orders/{id}/sites/1/code")).GetProperty("code").GetString()!;
        (await UseAsync(portal, codes[0], "site-a")).ShouldBeNull();
        (await UseAsync(portal, replaced, "site-b")).ShouldBeNull("the site that used the old code stays the only one");
        (await UseAsync(portal, replaced, "site-a")).ShouldBe(1);
        (await sales.StatusAsync(HttpMethod.Post, $"orders/{id}/sites/2/code")).ShouldBe(HttpStatusCode.NotFound);
        (await portal.AuditAsync(id)).ShouldBe(["order.created", "order.codeReplaced"]);
    }

    [Fact]
    public async Task LPT_U_015_A_code_is_for_the_first_installation_that_uses_it_and_ends_with_its_order()
    {
        await using var portal = await StartAsync();
        using var sales = await portal.SignedInAsync(null, Roles.StaffSales);
        var created = await sales.JsonAsync(HttpMethod.Post, "orders", Order("SO-1", Until(portal), Line("WP-PRO"), Line("WP-ESS", site: 2)));
        var codes = created.GetProperty("sites").EnumerateArray().Select(s => s.GetProperty("code").GetString()!).ToList();

        // Eight installations at the same moment: one has it, and has it again for its next request.
        var sites = Enumerable.Range(0, 8).Select(i => $"site-{i}").ToList();
        var results = await Task.WhenAll(sites.Select(site => UseAsync(portal, codes[0], site)));
        results.Count(r => r == 1).ShouldBe(1);
        (await UseAsync(portal, codes[0], sites[Array.IndexOf(results, 1)])).ShouldBe(1);
        (await UseAsync(portal, codes[0], "another")).ShouldBeNull();
        (await UseAsync(portal, ActivationCode.Create(), "another")).ShouldBeNull();
        (await UseAsync(portal, "nonsense", "another")).ShouldBeNull();

        var id = created.GetProperty("id").GetGuid();
        (await sales.JsonAsync(HttpMethod.Post, $"orders/{id}/cancel")).GetProperty("cancelled").GetBoolean().ShouldBeTrue();
        (await UseAsync(portal, codes[0], sites[Array.IndexOf(results, 1)])).ShouldBeNull();
        (await UseAsync(portal, codes[1], "another")).ShouldBeNull();
        (await sales.StatusAsync(HttpMethod.Post, $"orders/{id}/sites/1/code")).ShouldBe(HttpStatusCode.NotFound);
        await sales.JsonAsync(HttpMethod.Post, $"orders/{id}/cancel");
        (await portal.AuditAsync(id)).ShouldBe(["order.created", "order.cancelled"]);
    }

    [Fact]
    public async Task LPT_U_089_A_partner_sees_the_orders_it_placed_and_never_a_code()
    {
        await using var portal = await StartAsync();
        using var sales = await portal.SignedInAsync(null, Roles.StaffSales);
        var mine = await sales.JsonAsync(HttpMethod.Post, "orders", Order("SO-1", Until(portal), Line("WP-PRO")));
        var direct = await sales.JsonAsync(HttpMethod.Post, "orders", new { number = "SO-2", customer = "C-1", model = "trial", until = Until(portal), lines = new[] { Line("WP-PRO") } });

        using var partner = await portal.SignedInAsync(await portal.WithDbAsync(db => db.Organisations.SingleAsync(o => o.Reference == "P-1", PortalHarness.Ct)), Roles.PartnerUser);
        var seen = await partner.JsonAsync(HttpMethod.Get, "orders");
        seen.EnumerateArray().Select(o => o.GetProperty("number").GetString()).ShouldBe(["SO-1"]);
        var names = await portal.WithDbAsync(db => db.Organisations.ToDictionaryAsync(o => o.Reference, o => o.Name, PortalHarness.Ct));
        (seen[0].GetProperty("customerName").GetString(), seen[0].GetProperty("partnerName").GetString()).ShouldBe((names["C-1"], names["P-1"]));
        seen[0].GetProperty("sites")[0].GetProperty("code").ValueKind.ShouldBe(JsonValueKind.Null);
        (await partner.StatusAsync(HttpMethod.Get, $"orders/{direct.GetProperty("id")}")).ShouldBe(HttpStatusCode.NotFound);
        (await partner.StatusAsync(HttpMethod.Post, $"orders/{mine.GetProperty("id")}/sites/1/code")).ShouldBe(HttpStatusCode.Forbidden);

        using var customer = await portal.SignedInAsync(await portal.WithDbAsync(db => db.Organisations.SingleAsync(o => o.Reference == "C-1", PortalHarness.Ct)), Roles.CustomerAdmin);
        (await customer.StatusAsync(HttpMethod.Get, "orders")).ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task LPT_U_123_Orders_come_newest_first_and_are_found_by_number_or_customer()
    {
        await using var portal = await StartAsync();
        using var sales = await portal.SignedInAsync(null, Roles.StaffSales);
        await portal.WithDbAsync(db => db.Organisations.Where(o => o.Reference == "C-1").ExecuteUpdateAsync(o => o.SetProperty(x => x.Name, "Bank 100%"), PortalHarness.Ct));
        for (var i = 1; i <= 101; i++)
        {
            await sales.JsonAsync(HttpMethod.Post, "orders", new { number = $"SO-{i}", customer = "C-1", model = "trial", until = Until(portal), lines = new[] { Line("WP-PRO") } });
            portal.Time.Advance(TimeSpan.FromMilliseconds(5));
        }

        var first = (await sales.JsonAsync(HttpMethod.Get, "orders")).EnumerateArray().ToList();
        (first.Count, first[0].GetProperty("number").GetString(), first[^1].GetProperty("number").GetString()).ShouldBe((100, "SO-101", "SO-2"));
        (await NumbersAsync($"after={first[^1].GetProperty("id")}")).ShouldBe(["SO-1"]);
        (await NumbersAsync("search=so-10")).ShouldBe(["SO-101", "SO-100", "SO-10"]);
        (await NumbersAsync("search=bank%20100%25")).Length.ShouldBe(100);
        (await NumbersAsync("search=SO_1")).ShouldBeEmpty("the signs of a pattern are only signs");
        (await NumbersAsync("search=%5C")).ShouldBeEmpty();

        // Who does not see an order does not find it either.
        using var partner = await portal.SignedInAsync(await portal.WithDbAsync(db => db.Organisations.SingleAsync(o => o.Reference == "P-1", PortalHarness.Ct)), Roles.PartnerUser);
        (await partner.JsonAsync(HttpMethod.Get, "orders?search=SO-1")).GetArrayLength().ShouldBe(0);

        async Task<string?[]> NumbersAsync(string query) => [.. (await sales.JsonAsync(HttpMethod.Get, $"orders?{query}")).EnumerateArray().Select(o => o.GetProperty("number").GetString())];
    }

    [Theory]
    [InlineData("WP 1", "edition", "professional", 1, true)]
    [InlineData("WP-1", "edition", "platinum", 1, false)]
    [InlineData("WP-1", "edition", "professional", 2, false)]
    [InlineData("WP-1", "feature", "opt.reports.scheduled", 1, true)]
    [InlineData("WP-1", "feature", "reports", 1, false)]
    [InlineData("WP-1", "feature", "int.Salto", 1, false)]
    [InlineData("WP-1", "webSeats", null, 25, true)]
    [InlineData("WP-1", "webSeats", "x", 25, false)]
    [InlineData("WP-1", "webSeats", null, 0, false)]
    [InlineData("-WP", "webSeats", null, 1, false)]
    public async Task LPT_U_090_A_product_code_means_something_that_a_licence_can_hold(string code, string kind, string? value, int amount, bool good)
    {
        await using var portal = await PortalHarness.StartAsync(database);
        using var sales = await portal.SignedInAsync(null, Roles.StaffSales);
        (await sales.StatusAsync(HttpMethod.Put, "products", new { code, name = "Something", kind, value, amount, disabled = false })).ShouldBe(good ? HttpStatusCode.OK : HttpStatusCode.BadRequest);
        (await sales.JsonAsync(HttpMethod.Get, "products")).GetArrayLength().ShouldBe(good ? 1 : 0);
        (await sales.JsonAsync(HttpMethod.Get, $"products?after={Uri.EscapeDataString(code)}")).GetArrayLength().ShouldBe(0);
    }

    // C-1 and its partner P-1, and five products of which one is not sold any more.
    private async Task<PortalHarness> StartAsync()
    {
        var portal = await PortalHarness.StartAsync(database);
        await portal.WithDbAsync(db =>
        {
            var at = portal.Time.GetUtcNow();
            db.Organisations.Add(new Organisation { Id = Guid.CreateVersion7(), Kind = OrganisationKind.Customer, Reference = "C-1", Name = "Bank", CreatedAt = at });
            db.Organisations.Add(new Organisation { Id = Guid.CreateVersion7(), Kind = OrganisationKind.Partner, Reference = "P-1", Name = "Partner", CreatedAt = at });
            db.Products.Add(new Product { Code = "WP-PRO", Name = "Professional", Kind = ItemKind.Edition, Value = "professional", Amount = 1 });
            db.Products.Add(new Product { Code = "WP-ESS", Name = "Essential", Kind = ItemKind.Edition, Value = "essential", Amount = 1 });
            db.Products.Add(new Product { Code = "WP-DU100", Name = "100 units", Kind = ItemKind.DeviceUnits, Amount = 100 });
            db.Products.Add(new Product { Code = "WP-SALTO", Name = "Salto", Kind = ItemKind.Feature, Value = "int.salto", Amount = 1 });
            db.Products.Add(new Product { Code = "NOPE", Name = "Not sold any more", Kind = ItemKind.Nodes, Amount = 1, DisabledAt = at });
            return db.SaveChangesAsync(PortalHarness.Ct);
        });
        return portal;
    }

    private static DateOnly Until(PortalHarness portal) => DateOnly.FromDateTime(portal.Time.GetUtcNow().UtcDateTime).AddYears(1);

    private static object Order(string number, DateOnly until, params object[] lines) => new { number, customer = "C-1", partner = "P-1", model = "perpetual", until, lines };

    private static object Line(string product, int quantity = 1, int site = 1) => new { product, quantity, site };

    /// <summary>The number of the order's site that the code opened, or nothing.</summary>
    private static async Task<int?> UseAsync(PortalHarness portal, string code, string installation)
    {
        await using var scope = portal.Services.CreateAsyncScope();
        var orders = scope.ServiceProvider.GetRequiredService<OrderService>();
        return await orders.FindCodeAsync(code, installation, PortalHarness.Ct) is { } good && await orders.BindCodeAsync(good, installation, PortalHarness.Ct)
            ? await scope.ServiceProvider.GetRequiredService<PortalDbContext>().OrderSites.Where(s => s.Id == good.OrderSiteId).Select(s => (int?)s.Number).SingleAsync(PortalHarness.Ct)
            : null;
    }

    private static async Task<(string? Code, string Lines)> RefusedLinesAsync(Browser browser, string path, object body)
    {
        using var response = await browser.SendAsync(HttpMethod.Post, path, body);
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(PortalHarness.Ct)).RootElement;
        return (problem.GetProperty("code").GetString(), string.Join(", ", problem.GetProperty("lines").EnumerateArray().Select(l => $"{l.GetProperty("line")} {l.GetProperty("what").GetString()}")));
    }
}
