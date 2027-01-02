using System.Net;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Watchpoint.Licensing.Format;
using Xunit;
using static Watchpoint.PushRelay.Tests.TestSite;

namespace Watchpoint.PushRelay.Tests;

/// <summary>A site registers with the code of the licensing portal (spec PSH §3.1).</summary>
public sealed class RegistrationTests(RelayDatabase database)
{
    [Fact]
    public async Task PSH_U_001_A_site_registers_with_the_code_of_the_portal_and_keeps_its_id()
    {
        await using var relay = await RelayHarness.StartAsync(database);
        var site = new TestSite(relay);
        var code = relay.Code(site);

        var answer = await JsonAsync(await site.RegisterAsync($"  {code}\n"));
        Guid.TryParseExact(answer.GetProperty("siteId").GetString(), "D", out _).ShouldBeTrue();
        answer.GetProperty("endpoints").EnumerateArray().Select(e => e.GetString()).ShouldBe([RelayHarness.Address]);

        // The answer may get lost: the same code again, and a newer one, give the same site.
        var first = site.Id;
        relay.Time.Advance(TimeSpan.FromMinutes(1));
        (await site.RegisterAsync(code)).StatusCode.ShouldBe(HttpStatusCode.OK);
        site.Id.ShouldBe(first);
        (await site.RegisterAsync(relay.Code(site))).StatusCode.ShouldBe(HttpStatusCode.OK);
        site.Id.ShouldBe(first);
        (await relay.WithDbAsync(db => db.Sites.CountAsync(RelayHarness.Ct))).ShouldBe(1);
    }

    [Fact]
    public async Task PSH_U_001_A_code_that_the_portal_did_not_make_or_whose_time_is_over_is_refused()
    {
        await using var relay = await RelayHarness.StartAsync(database);
        var site = new TestSite(relay);
        var good = relay.Code(site);
        var (fields, signature) = (good[..good.LastIndexOf('.')], good[good.LastIndexOf('.')..]);
        var other = relay.Code(new TestSite(relay) { InstallationId = site.InstallationId });
        foreach (var code in new[]
        {
            relay.Code(site, portalKey: Signatures.NewKeyPair().PrivateKey),
            relay.Code(site, keyId: "another"),
            relay.Code(site, age: TimeSpan.FromDays(7)),
            other[..other.LastIndexOf('.')] + signature,
            fields,
            fields + ".",
            "WPPUSH1..",
            "WPPUSH1.!!.!!",
            "",
            new string('x', 5000),
        })
        {
            (await RefusalAsync(site.RegisterAsync(code))).ShouldBe((422, "relay.code.refused"), code);
        }

        (await relay.WithDbAsync(db => db.Sites.CountAsync(RelayHarness.Ct))).ShouldBe(0);
        (await site.RegisterAsync(good)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task PSH_U_001_A_code_is_of_use_to_its_own_installation_only()
    {
        await using var relay = await RelayHarness.StartAsync(database);
        var site = new TestSite(relay);
        var somebodyElse = new TestSite(relay);
        var sameName = new TestSite(relay) { InstallationId = site.InstallationId };
        var code = relay.Code(site);

        (await RefusalAsync(somebodyElse.RegisterAsync(code))).ShouldBe((401, "relay.signature.refused"));
        (await RefusalAsync(sameName.RegisterAsync(code))).ShouldBe((401, "relay.signature.refused"));
        (await site.RegisterAsync(code)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task PSH_U_001_A_new_key_takes_the_place_of_the_old_one_and_an_older_code_counts_no_more()
    {
        await using var relay = await RelayHarness.StartAsync(database);
        var before = await relay.RegisteredAsync();
        var oldCode = relay.Code(before);
        var phone = await before.AddPhoneAsync();

        relay.Time.Advance(TimeSpan.FromMinutes(2));
        var after = new TestSite(relay) { InstallationId = before.InstallationId };
        (await after.RegisterAsync(relay.Code(after))).StatusCode.ShouldBe(HttpStatusCode.OK);

        after.Id.ShouldBe(before.Id);
        (await after.UnknownAsync(phone)).ShouldBeEmpty("the phones stay");
        (await RefusalAsync(before.SendAsync(HttpMethod.Post, "/v1/tokens/renew", new { relayTokens = new[] { phone } }))).ShouldBe((401, "relay.signature.refused"));
        (await RefusalAsync(before.RegisterAsync(oldCode))).ShouldBe((422, "relay.code.refused"));
    }

    [Fact]
    public async Task PSH_U_001_Two_nodes_of_a_site_that_register_at_once_are_one_site()
    {
        await using var relay = await RelayHarness.StartAsync(database);
        await using var second = await relay.SecondAsync();
        var site = new TestSite(relay);
        var body = new { code = relay.Code(site) };
        var requests = Enumerable.Range(0, 8).Select(i => site.Request(HttpMethod.Post, "/v1/sites/register", body, site.InstallationId, TimeSpan.FromMilliseconds(i))).ToList();

        var answers = await Task.WhenAll(requests.Select(async (request, i) =>
        {
            using var client = (i % 2 == 0 ? relay : second).Client();
            return await JsonAsync(await client.SendAsync(request, RelayHarness.Ct));
        }));
        answers.Select(a => a.GetProperty("siteId").GetString()).Distinct().Count().ShouldBe(1);
    }
}
