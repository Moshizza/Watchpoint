using System.Net;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shouldly;
using Watchpoint.Portal.Accounts;
using Watchpoint.Portal.Notifications;
using Watchpoint.Portal.Storage;
using Xunit;

namespace Watchpoint.Portal.Tests;

/// <summary>What keeps the portal safe on the internet (spec LPT §10).</summary>
public sealed class ProtectionTests(PortalDatabase database)
{
    [Theory]
    [InlineData("UPDATE portal.audit SET action = 'x'")]
    [InlineData("DELETE FROM portal.audit")]
    [InlineData("TRUNCATE portal.audit")]
    [InlineData("ALTER TABLE portal.audit ADD COLUMN x int")]
    [InlineData("DELETE FROM portal.migrations")]
    [InlineData("CREATE TABLE portal.x (id int)")]
    public async Task LPT_U_071_The_portal_s_login_cannot_change_the_audit_or_the_structure(string sql)
    {
        await using var portal = await PortalHarness.StartAsync(database);
        await portal.AddUserAsync(null);
        var error = await Should.ThrowAsync<PostgresException>(() => portal.WithDbAsync(db => db.Database.ExecuteSqlRawAsync(sql, PortalHarness.Ct)));
        error.SqlState.ShouldBe(PostgresErrorCodes.InsufficientPrivilege);
    }

    [Fact]
    public async Task LPT_U_072_The_portal_does_not_start_with_the_owner_s_login()
    {
        var (owner, _) = await database.CreateAsync(PortalHarness.Ct);
        (await Should.ThrowAsync<InvalidOperationException>(() => PortalHarness.StartAsync(database, new() { ["ConnectionStrings:Portal"] = owner })))
            .Message.ShouldContain("can change the audit");
        await Should.ThrowAsync<InvalidOperationException>(() => DatabaseSetup.RunAsync(PortalDatabase.Settings(owner, owner), PortalHarness.Ct));
    }

    [Fact]
    public async Task LPT_U_105_The_first_migrate_creates_the_login_of_the_portal_and_the_next_one_leaves_it()
    {
        var (owner, portal) = await database.CreateAsync(PortalHarness.Ct);
        var login = new NpgsqlConnectionStringBuilder(portal) { Username = "portal \"new\"", Password = "it's {0} \\ \"new\"", Pooling = false };
        await DatabaseSetup.RunAsync(PortalDatabase.Settings(owner, login.ConnectionString), PortalHarness.Ct);
        await using (var portalWithIt = await PortalHarness.StartAsync(database, new() { ["ConnectionStrings:Portal"] = login.ConnectionString }))
        {
        }

        var changed = new NpgsqlConnectionStringBuilder(login.ConnectionString) { Password = "another" };
        await DatabaseSetup.RunAsync(PortalDatabase.Settings(owner, changed.ConnectionString), PortalHarness.Ct);
        await using var first = new NpgsqlConnection(login.ConnectionString);
        await first.OpenAsync(PortalHarness.Ct);
        await using var second = new NpgsqlConnection(changed.ConnectionString);
        (await Should.ThrowAsync<PostgresException>(() => second.OpenAsync(PortalHarness.Ct))).SqlState.ShouldBe(PostgresErrorCodes.InvalidPassword);
    }

    [Fact]
    public async Task LPT_U_073_A_change_without_the_page_s_token_is_refused()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        using var sales = await portal.SignedInAsync(null, Roles.StaffSales);
        var body = new { kind = "customer", reference = "C-1", name = "Bank", requireSecondFactor = false };
        using (var refused = await sales.SendAsync(HttpMethod.Post, "organisations", body, csrf: false))
        {
            refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            (await refused.Content.ReadAsStringAsync(PortalHarness.Ct)).ShouldContain("portal.csrf");
        }

        using (var refused = await sales.SendAsync(HttpMethod.Delete, "session", csrf: false))
        {
            refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        }

        (await sales.StatusAsync(HttpMethod.Post, "organisations", body)).ShouldBe(HttpStatusCode.Created);
        (await portal.WithDbAsync(db => db.Organisations.CountAsync(PortalHarness.Ct))).ShouldBe(1);
    }

    [Fact]
    public async Task LPT_U_074_Sign_ins_and_requests_are_limited_for_each_address()
    {
        await using var portal = await PortalHarness.StartAsync(database, new()
        {
            ["Portal:SignInsPerMinute"] = "3",
            ["Portal:RequestsPerMinute"] = "20",
            ["Portal:KnownProxies:0"] = "10.0.0.1",
        });
        var wrong = new { email = "nobody@example.com", password = "x" };
        async Task<int> AcceptedAsync(params Browser[] browsers)
        {
            var accepted = 0;
            for (var i = 0; i < 8; i++)
            {
                accepted += await browsers[i % browsers.Length].StatusAsync(HttpMethod.Post, "session", wrong) == HttpStatusCode.TooManyRequests ? 0 : 1;
            }

            return accepted;
        }

        // Two people behind the proxy are two addresses. Whoever only claims to be a proxy is one, whatever it says.
        using var one = new Browser(portal.Server) { Peer = "10.0.0.1", ForwardedFor = "198.51.100.1" };
        using var two = new Browser(portal.Server) { Peer = "10.0.0.1", ForwardedFor = "198.51.100.2" };
        (await AcceptedAsync(one)).ShouldBe(3);
        (await AcceptedAsync(two)).ShouldBe(3);
        using var liar1 = new Browser(portal.Server) { Peer = "203.0.113.9", ForwardedFor = "198.51.100.3" };
        using var liar2 = new Browser(portal.Server) { Peer = "203.0.113.9", ForwardedFor = "198.51.100.4" };
        (await AcceptedAsync(liar1, liar2)).ShouldBe(3);

        // The addresses of one IPv6 network count together.
        using var six1 = new Browser(portal.Server) { Peer = "2001:db8:1:2::1" };
        using var six2 = new Browser(portal.Server) { Peer = "2001:db8:1:2:ffff::2" };
        (await AcceptedAsync(six1, six2)).ShouldBe(3);

        using var many = new Browser(portal.Server) { Peer = "192.0.2.7" };
        var answers = new List<HttpStatusCode>();
        for (var i = 0; i < 25; i++)
        {
            answers.Add(await many.StatusAsync(HttpMethod.Get, "session"));
        }

        answers.Count(a => a == HttpStatusCode.OK).ShouldBe(20);
    }

    [Fact]
    public async Task LPT_U_075_Answers_carry_the_protective_headers_and_another_host_name_is_refused()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        using var browser = portal.Browser();
        using var response = await browser.SendAsync(HttpMethod.Get, "session");
        response.Headers.GetValues("Content-Security-Policy").Single().ShouldStartWith("default-src 'none'");
        response.Headers.GetValues("X-Content-Type-Options").ShouldBe(["nosniff"]);
        response.Headers.GetValues("Referrer-Policy").ShouldBe(["no-referrer"]);
        response.Headers.GetValues("Strict-Transport-Security").Single().ShouldContain("max-age=31536000");
        response.Headers.CacheControl!.NoStore.ShouldBeTrue();
        response.Headers.GetValues("Set-Cookie").ShouldAllBe(c => c.StartsWith("__Host-", StringComparison.Ordinal) && c.Contains("httponly") && c.Contains("secure"));

        (await browser.StatusAsync(HttpMethod.Get, "https://other.example.com/api/v1/session")).ShouldBe(HttpStatusCode.MisdirectedRequest);
        (await browser.StatusAsync(HttpMethod.Get, "http://licensing.example.com/api/v1/session")).ShouldBe(HttpStatusCode.MisdirectedRequest);
        (await browser.StatusAsync(HttpMethod.Get, "/health/live")).ShouldBe(HttpStatusCode.OK);
        (await browser.StatusAsync(HttpMethod.Get, "/health/ready")).ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public void LPT_U_083_Every_e_mail_exists_in_every_language_and_has_its_link()
    {
        MailTexts.Languages.ShouldBe(["en", "fr", "ar"]);
        foreach (var kind in Enum.GetValues<MailKind>())
        {
            var texts = MailTexts.Languages.Select(language => MailTexts.For(kind, language)).ToList();
            texts.Select(t => t.Subject).Distinct().Count().ShouldBe(3);
            texts.ShouldAllBe(t => t.Body.Split("{0}", StringSplitOptions.None).Length == 2);
        }
    }
}
