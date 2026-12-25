using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Watchpoint.Portal.Accounts;
using Watchpoint.Portal.SignIn;
using Xunit;

namespace Watchpoint.Portal.Tests;

/// <summary>Password, second factor and sessions (spec LPT §4).</summary>
public sealed class SignInTests(PortalDatabase database)
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    [Fact]
    public async Task LPT_U_004_A_partner_cannot_finish_the_sign_in_without_a_second_factor()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        var partner = await portal.AddOrganisationAsync(OrganisationKind.Partner);
        var user = await portal.AddUserAsync(partner, Roles.PartnerAdmin);
        using var browser = portal.Browser();

        (await PasswordAsync(browser, user)).ShouldBe("secondFactorSetup");
        (await browser.StatusAsync(HttpMethod.Get, "organisations")).ShouldBe(HttpStatusCode.Unauthorized);
        var secret = (await browser.JsonAsync(HttpMethod.Post, "session/second-factor/setup")).GetProperty("secret").GetString()!;
        (await browser.RefusalAsync(HttpMethod.Post, "session/second-factor/confirm", new { code = "abcdef" })).ShouldBe((HttpStatusCode.BadRequest, "portal.secondFactor.code_wrong"));
        var codes = (await browser.JsonAsync(HttpMethod.Post, "session/second-factor/confirm", new { code = Code(portal, secret) })).GetProperty("codes");
        codes.GetArrayLength().ShouldBe(10);
        (await browser.StatusAsync(HttpMethod.Get, "organisations")).ShouldBe(HttpStatusCode.OK);

        // From now on the code is asked every time, and the one just used is not good a second time.
        using var again = portal.Browser();
        (await PasswordAsync(again, user)).ShouldBe("secondFactor");
        (await again.StatusAsync(HttpMethod.Get, "organisations")).ShouldBe(HttpStatusCode.Unauthorized);
        (await again.StatusAsync(HttpMethod.Post, "session/second-factor/setup")).ShouldBe(HttpStatusCode.Conflict);
        (await again.StatusAsync(HttpMethod.Post, "session/second-factor", new { code = Code(portal, secret) })).ShouldBe(HttpStatusCode.Unauthorized);
        portal.Time.Advance(TimeSpan.FromSeconds(30));
        (await again.StatusAsync(HttpMethod.Post, "session/second-factor", new { code = Code(portal, secret) })).ShouldBe(HttpStatusCode.OK);
        (await again.StatusAsync(HttpMethod.Get, "organisations")).ShouldBe(HttpStatusCode.OK);

        // A recovery code replaces the app once.
        var recovery = codes[3].GetString()!;
        using var third = portal.Browser();
        await PasswordAsync(third, user);
        (await third.StatusAsync(HttpMethod.Post, "session/second-factor", new { code = recovery.ToLowerInvariant() })).ShouldBe(HttpStatusCode.OK);
        using var fourth = portal.Browser();
        await PasswordAsync(fourth, user);
        (await fourth.StatusAsync(HttpMethod.Post, "session/second-factor", new { code = recovery })).ShouldBe(HttpStatusCode.Unauthorized);
        (await portal.AuditAsync(user.Id)).ShouldBe(["account.secondFactorOn", "account.signedIn", "account.signInFailed", "account.signedIn", "account.signedIn", "account.signInFailed"]);
    }

    [Theory]
    [InlineData(false, "complete")]
    [InlineData(true, "secondFactorSetup")]
    public async Task LPT_U_005_A_customer_decides_whether_its_users_need_a_second_factor(bool required, string stage)
    {
        await using var portal = await PortalHarness.StartAsync(database);
        var user = await portal.AddUserAsync(await portal.AddOrganisationAsync(OrganisationKind.Customer, required), Roles.CustomerUser);
        using var browser = portal.Browser();
        (await PasswordAsync(browser, user)).ShouldBe(stage);
        (await browser.StageAsync()).ShouldBe(stage);

        // Who has one uses it, whatever the organisation says.
        var secret = (await browser.JsonAsync(HttpMethod.Post, "session/second-factor/setup")).GetProperty("secret").GetString()!;
        await browser.JsonAsync(HttpMethod.Post, "session/second-factor/confirm", new { code = Code(portal, secret) });
        using var again = portal.Browser();
        (await PasswordAsync(again, user)).ShouldBe("secondFactor");
    }

    [Fact]
    public async Task LPT_U_006_A_session_ends_after_30_minutes_without_a_request_and_after_8_hours()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        var bank = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        using var idle = await portal.SignedInAsync(bank, Roles.CustomerUser);
        using var busy = await portal.SignedInAsync(bank, Roles.CustomerUser);
        portal.Time.Advance(TimeSpan.FromMinutes(29));
        (await busy.StageAsync()).ShouldBe("complete");
        portal.Time.Advance(TimeSpan.FromMinutes(1));
        (await idle.StageAsync()).ShouldBe("none");
        for (var minutes = 30; minutes < 8 * 60 - 25; minutes += 25)
        {
            (await busy.StageAsync()).ShouldBe("complete", $"after {minutes} minutes");
            portal.Time.Advance(TimeSpan.FromMinutes(25));
        }

        portal.Time.Advance(TimeSpan.FromMinutes(25));
        (await busy.StageAsync()).ShouldBe("none");

        // A sign-in that stops half way is over after 10 minutes.
        var user = await portal.AddUserAsync(await portal.AddOrganisationAsync(OrganisationKind.Partner), Roles.PartnerUser);
        using var half = portal.Browser();
        await PasswordAsync(half, user);
        portal.Time.Advance(TimeSpan.FromMinutes(10));
        (await half.StageAsync()).ShouldBe("none");
    }

    [Fact]
    public async Task LPT_U_007_A_lost_role_a_disabled_account_and_signing_out_count_at_once()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        var partner = await portal.AddOrganisationAsync(OrganisationKind.Partner);
        var user = await portal.AddUserAsync(partner, Roles.PartnerAdmin);
        using var admin = await portal.SignedInAsync(partner, Roles.PartnerAdmin);
        using var browser = await portal.SignedInAsync(user);
        (await browser.StatusAsync(HttpMethod.Get, "users")).ShouldBe(HttpStatusCode.OK);

        await admin.JsonAsync(HttpMethod.Put, $"users/{user.Id}", new { displayName = "x", language = "en", roles = new[] { Roles.PartnerUser }, disabled = false });
        (await browser.StatusAsync(HttpMethod.Get, "users")).ShouldBe(HttpStatusCode.Forbidden);
        await admin.JsonAsync(HttpMethod.Put, $"users/{user.Id}", new { displayName = "x", language = "en", roles = new[] { Roles.PartnerUser }, disabled = true });
        (await browser.StageAsync()).ShouldBe("none");

        // Enabled again, the old session stays over.
        await admin.JsonAsync(HttpMethod.Put, $"users/{user.Id}", new { displayName = "x", language = "en", roles = new[] { Roles.PartnerUser }, disabled = false });
        (await browser.StageAsync()).ShouldBe("none");

        // Signing out ends it on the server too, not only in the browser.
        var cookie = admin.Cookies.GetCookies(new Uri(PortalHarness.Address))[SessionStore.Cookie]!.Value;
        (await admin.StatusAsync(HttpMethod.Delete, "session")).ShouldBe(HttpStatusCode.NoContent);
        using var copy = portal.Browser();
        copy.Cookies.Add(new Uri(PortalHarness.Address), new Cookie(SessionStore.Cookie, cookie) { Secure = true, Path = "/" });
        (await copy.StageAsync()).ShouldBe("none");
    }

    [Fact]
    public async Task LPT_U_008_Every_refused_sign_in_is_the_same_answer_and_five_lock_the_account()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        var bank = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        var user = await portal.AddUserAsync(bank, Roles.CustomerUser);
        var disabled = await portal.AddUserAsync(bank, Roles.CustomerUser);
        await portal.WithDbAsync(db => db.Users.Where(u => u.Id == disabled.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.DisabledAt, portal.Time.GetUtcNow()), PortalHarness.Ct));
        var staff = await portal.AddUserAsync(null, Roles.StaffAdmin);
        using var browser = portal.Browser();

        var answers = new List<string>();
        foreach (var (name, password) in new[]
        {
            (user.Email!, "wrong"), ("nobody@example.com", PortalHarness.Password), (disabled.Email!, PortalHarness.Password),
            (staff.Email!, PortalHarness.Password), (staff.UserName!, PortalHarness.Password), ("", ""), (new string('a', 5000), "x"),
        })
        {
            using var response = await browser.SendAsync(HttpMethod.Post, "session", new { email = name, password });
            response.Headers.Contains("Set-Cookie").ShouldBeFalse();
            var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(PortalHarness.Ct)).RootElement.EnumerateObject().Where(p => p.Name != "traceId");
            answers.Add($"{(int)response.StatusCode} {string.Join(' ', body.Select(p => p.ToString()))}");
        }

        answers.Distinct().Count().ShouldBe(1, string.Join('\n', answers));
        answers[0].ShouldContain("portal.signIn.refused");

        // Four more, all at the same moment: every one counts, and then the right password is refused too.
        await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            using var attacker = portal.Browser();
            (await attacker.StatusAsync(HttpMethod.Post, "session", new { email = user.Email, password = "wrong" })).ShouldBe(HttpStatusCode.Unauthorized);
        }));
        (await browser.StatusAsync(HttpMethod.Post, "session", new { email = user.Email, password = PortalHarness.Password })).ShouldBe(HttpStatusCode.Unauthorized);

        // A new password by e-mail opens it again.
        (await browser.StatusAsync(HttpMethod.Post, "session/password/forgotten", new { email = user.Email })).ShouldBe(HttpStatusCode.Accepted);
        var (_, id, token) = portal.Mails.Next();
        (await browser.StatusAsync(HttpMethod.Post, "session/password", new { userId = id, token, password = "another long password" })).ShouldBe(HttpStatusCode.NoContent);
        (await browser.StatusAsync(HttpMethod.Post, "session", new { email = user.Email, password = "another long password" })).ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task LPT_U_079_A_password_link_works_once_and_a_new_password_ends_every_session()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        var bank = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        var user = await portal.AddUserAsync(bank, Roles.CustomerUser);
        using var signedIn = await portal.SignedInAsync(user);
        using var browser = portal.Browser();
        foreach (var email in new[] { "nobody@example.com", user.Email! })
        {
            using var response = await browser.SendAsync(HttpMethod.Post, "session/password/forgotten", new { email });
            response.StatusCode.ShouldBe(HttpStatusCode.Accepted);
            (await response.Content.ReadAsStringAsync(PortalHarness.Ct)).ShouldBeEmpty();
        }

        var (mail, id, token) = portal.Mails.Next();
        (mail.To, id).ShouldBe((user.Email, user.Id));
        portal.Mails.Count.ShouldBe(0);
        mail.Body.ShouldContain($"{PortalHarness.Address}/set-password#");

        (await browser.RefusalAsync(HttpMethod.Post, "session/password", new { userId = id, token, password = "short" })).ShouldBe((HttpStatusCode.BadRequest, "portal.password.too_weak"));
        (await browser.RefusalAsync(HttpMethod.Post, "session/password", new { userId = Guid.NewGuid(), token, password = "a new long password" })).ShouldBe((HttpStatusCode.BadRequest, "portal.password.link_invalid"));
        (await browser.StatusAsync(HttpMethod.Post, "session/password", new { userId = id, token, password = "a new long password" })).ShouldBe(HttpStatusCode.NoContent);
        (await browser.RefusalAsync(HttpMethod.Post, "session/password", new { userId = id, token, password = "another new password" })).ShouldBe((HttpStatusCode.BadRequest, "portal.password.link_invalid"));
        (await signedIn.StageAsync()).ShouldBe("none");
    }

    [Fact]
    public async Task LPT_U_086_After_a_reset_of_the_second_factor_the_old_password_opens_nothing()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        var partner = await portal.AddOrganisationAsync(OrganisationKind.Partner);
        var user = await portal.AddUserAsync(partner, Roles.PartnerUser);
        using var admin = await portal.SignedInAsync(partner, Roles.PartnerAdmin);
        (await admin.RefusalAsync(HttpMethod.Delete, $"users/{user.Id}/second-factor")).ShouldBe((HttpStatusCode.Conflict, "portal.secondFactor.not_open"));

        using var browser = portal.Browser();
        await PasswordAsync(browser, user);
        var secret = (await browser.JsonAsync(HttpMethod.Post, "session/second-factor/setup")).GetProperty("secret").GetString()!;
        await browser.JsonAsync(HttpMethod.Post, "session/second-factor/confirm", new { code = Code(portal, secret) });

        // A link that was sent before the reset is over with it.
        await browser.StatusAsync(HttpMethod.Post, "session/password/forgotten", new { email = user.Email });
        var before = portal.Mails.Next();
        (await admin.StatusAsync(HttpMethod.Delete, $"users/{user.Id}/second-factor")).ShouldBe(HttpStatusCode.NoContent);
        (await browser.StageAsync()).ShouldBe("none");
        (await browser.StatusAsync(HttpMethod.Post, "session", new { email = user.Email, password = PortalHarness.Password })).ShouldBe(HttpStatusCode.Unauthorized);
        (await browser.StatusAsync(HttpMethod.Post, "session/password", new { userId = user.Id, token = before.Token, password = "a new long password" })).ShouldBe(HttpStatusCode.BadRequest);

        var (mail, id, token) = portal.Mails.Next();
        (mail.To, id).ShouldBe((user.Email, user.Id));
        (await browser.StatusAsync(HttpMethod.Post, "session/password", new { userId = id, token, password = "a new long password" })).ShouldBe(HttpStatusCode.NoContent);
        (await browser.JsonAsync(HttpMethod.Post, "session", new { email = user.Email, password = "a new long password" })).GetProperty("stage").GetString().ShouldBe("secondFactorSetup");
    }

    [Fact]
    public async Task LPT_U_087_When_an_organisation_asks_for_the_second_factor_sessions_without_one_end()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        var bank = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        using var without = await portal.SignedInAsync(bank, Roles.CustomerUser);
        using var with = await portal.SignedInAsync(bank, Roles.CustomerUser);
        var secret = (await with.JsonAsync(HttpMethod.Post, "session/second-factor/setup")).GetProperty("secret").GetString()!;
        await with.JsonAsync(HttpMethod.Post, "session/second-factor/confirm", new { code = Code(portal, secret) });
        using var elsewhere = await portal.SignedInAsync(await portal.AddOrganisationAsync(OrganisationKind.Customer), Roles.CustomerUser);

        using var sales = await portal.SignedInAsync(null, Roles.StaffSales);
        await sales.JsonAsync(HttpMethod.Put, $"organisations/{bank.Id}", new { name = "Bank", requireSecondFactor = true, disabled = false });
        (await without.StageAsync()).ShouldBe("none");
        (await with.StageAsync()).ShouldBe("complete");
        (await elsewhere.StageAsync()).ShouldBe("complete");

        // A sign-in that read the old setting and ended just after the change opens nothing either.
        using var late = await portal.SignedInAsync(bank, Roles.CustomerUser);
        (await late.StageAsync()).ShouldBe("none");

        // Taking it back does not bring an ended session back.
        await sales.JsonAsync(HttpMethod.Put, $"organisations/{bank.Id}", new { name = "Bank", requireSecondFactor = false, disabled = false });
        (await without.StageAsync()).ShouldBe("none");
    }

    [Fact]
    public async Task LPT_U_088_An_account_gets_one_link_in_five_minutes_and_five_a_day()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        var bank = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        var user = await portal.AddUserAsync(bank, Roles.CustomerUser);
        var marker = await portal.AddUserAsync(bank, Roles.CustomerUser);
        using var browser = portal.Browser();
        Task<HttpStatusCode> AskAsync(PortalUser who) => browser.StatusAsync(HttpMethod.Post, "session/password/forgotten", new { email = who.Email });

        // Ten at the same moment: every answer is the same and one e-mail goes out. The marker's comes after all of them.
        (await Task.WhenAll(Enumerable.Range(0, 10).Select(async _ =>
        {
            using var other = portal.Browser();
            return await other.StatusAsync(HttpMethod.Post, "session/password/forgotten", new { email = user.Email });
        }))).ShouldAllBe(status => status == HttpStatusCode.Accepted);
        await AskAsync(marker);
        portal.Mails.Next().UserId.ShouldBe(user.Id);
        portal.Mails.Next().UserId.ShouldBe(marker.Id);

        for (var sent = 2; sent <= 5; sent++)
        {
            portal.Time.Advance(TimeSpan.FromMinutes(5));
            await AskAsync(user);
            portal.Mails.Next().UserId.ShouldBe(user.Id);
        }

        // The sixth of the day is not sent. An administrator is told so; whoever is not signed in is not.
        portal.Time.Advance(TimeSpan.FromMinutes(5));
        (await AskAsync(user)).ShouldBe(HttpStatusCode.Accepted);
        using var admin = await portal.SignedInAsync(bank, Roles.CustomerAdmin);
        (await admin.RefusalAsync(HttpMethod.Post, $"users/{user.Id}/invitation")).ShouldBe((HttpStatusCode.TooManyRequests, "portal.user.too_many_links"));
        await AskAsync(marker);
        portal.Mails.Next().UserId.ShouldBe(marker.Id);

        portal.Time.Advance(TimeSpan.FromHours(24));
        await AskAsync(user);
        portal.Mails.Next().UserId.ShouldBe(user.Id);
    }

    // RFC 6238, appendix B (SHA-1), the last six of the eight digits.
    [Theory]
    [InlineData(59, "287082")]
    [InlineData(1111111109, "081804")]
    [InlineData(1234567890, "005924")]
    [InlineData(20000000000, "353130")]
    public void LPT_U_080_Codes_are_those_of_the_standard_one_step_around_now_and_never_twice(long seconds, string code)
    {
        var secret = "12345678901234567890"u8.ToArray();
        var at = DateTimeOffset.FromUnixTimeSeconds(seconds);
        var step = seconds / 30;
        Authenticator.Code(secret, step).ShouldBe(code);
        Authenticator.Match(secret, code, at, 0).ShouldBe(step);
        Authenticator.Match(secret, code, at.AddSeconds(30), 0).ShouldBe(step);
        Authenticator.Match(secret, code, at.AddSeconds(-30), 0).ShouldBe(step);
        Authenticator.Match(secret, code, at.AddSeconds(60), 0).ShouldBeNull();
        Authenticator.Match(secret, code, at, step).ShouldBeNull();
        Authenticator.Match(secret, null, at, 0).ShouldBeNull();
        Authenticator.Text(secret).ShouldBe("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ");
    }

    private static async Task<string?> PasswordAsync(Browser browser, PortalUser user) =>
        (await browser.JsonAsync(HttpMethod.Post, "session", new { email = user.Email, password = PortalHarness.Password })).GetProperty("stage").GetString();

    private static string Code(PortalHarness portal, string secret) => Authenticator.Code(Bytes(secret), Authenticator.StepAt(portal.Time.GetUtcNow()));

    private static byte[] Bytes(string base32)
    {
        var bits = string.Concat(base32.Select(c => Convert.ToString(Alphabet.IndexOf(c, StringComparison.Ordinal), 2).PadLeft(5, '0')));
        return [.. Enumerable.Range(0, bits.Length / 8).Select(i => Convert.ToByte(bits.Substring(i * 8, 8), 2))];
    }
}
