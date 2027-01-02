using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Watchpoint.Licensing.Format;
using Watchpoint.Portal.Accounts;
using Xunit;

namespace Watchpoint.Portal.Tests;

/// <summary>The daily check-in of the sites (spec LPT §8).</summary>
public sealed class CheckInTests(PortalDatabase database)
{
    [Fact]
    public async Task LPT_U_048_A_check_in_counts_with_the_registered_key_the_right_time_and_only_once()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        var (site, request) = await portal.KnownSiteAsync(await portal.AddOrganisationAsync(OrganisationKind.Customer));
        await portal.IssueAsync(site, request, "L-1");
        var body = site.Sign(site.CheckIn("L-1"));
        (await site.CheckInAsync(body)).Status.ShouldBe(HttpStatusCode.OK);
        (await site.CheckInAsync(body)).Answer.GetProperty("code").GetString().ShouldBe("portal.checkIn.refused");
        portal.Time.Advance(TimeSpan.FromMinutes(10));
        (await site.CheckInAsync(body)).Answer.GetProperty("code").GetString().ShouldBe("portal.checkIn.clock");
        (await site.CheckedInAsync("L-1", clock: TimeSpan.FromSeconds(301))).ShouldBe("portal.checkIn.clock");
        (await site.CheckedInAsync("L-1", clock: TimeSpan.FromSeconds(-302))).ShouldBe("portal.checkIn.clock");
        (await site.CheckedInAsync("L-1", clock: TimeSpan.FromSeconds(-290))).ShouldBe("ok");
        (await site.CheckedInAsync("L-1", clock: TimeSpan.FromSeconds(290))).ShouldBe("ok");
        (await site.CheckedInAsync("L-1")).ShouldBe("portal.checkIn.refused", "earlier than the last one");

        // Another key, another site, another licence: the same refusal, and only the first is for a person.
        portal.Time.Advance(TimeSpan.FromMinutes(10));
        using var copy = new TestSite(portal) { InstallationId = site.InstallationId };
        (await copy.CheckedInAsync("L-1")).ShouldBe("portal.checkIn.refused");
        using var stranger = new TestSite(portal);
        (await stranger.CheckedInAsync("L-1")).ShouldBe("portal.checkIn.refused");
        (await site.CheckedInAsync("L-2")).ShouldBe("portal.checkIn.refused");
        (await site.CheckedInAsync("L-1", version: 2)).ShouldBe("portal.checkIn.refused");
        (await portal.FlagsAsync(site)).ShouldBe(["""CheckInWithOtherKey {"version": 1, "licenceId": "L-1"}"""]);

        foreach (var (change, what) in new (Action<JsonObject>, string)[]
        {
            (c => c["extra"] = 1, "unknown field"),
            (c => c.Remove("usage"), "missing field"),
            (c => c["sentAt"] = "2026-12-25", "time"),
            (c => c["version"] = 0, "version"),
            (c => c.Remove("nonce"), "no nonce"),
            (c => c["nonce"] = "abc", "nonce"),
            (c => c["usage"]!["webSeats"] = -1, "usage"),
        })
        {
            var checkIn = site.CheckIn("L-1");
            change(checkIn);
            (await site.CheckInAsync(site.Sign(checkIn))).Answer.GetProperty("code").GetString().ShouldBe("portal.checkIn.invalid", what);
        }

        foreach (var wrong in new[] { site.Sign(site.CheckIn("L-1")).Replace("L-1", "L-9", StringComparison.Ordinal), "[]", "null", "{}", "x", " ", new string(' ', (16 * 1024) + 1) })
        {
            (await site.CheckInAsync(wrong)).Answer.GetProperty("code").GetString().ShouldBe("portal.checkIn.invalid");
        }

        (await site.CheckedInAsync("L-1")).ShouldBe("ok");
        var time = (await site.Http.JsonAsync(HttpMethod.Get, "time")).GetProperty("time").GetDateTimeOffset();
        time.ShouldBe(portal.Time.GetUtcNow(), TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public async Task LPT_U_049_A_licence_that_checks_in_too_often_is_a_flag_and_only_a_person_s_decision_reaches_the_site()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        var (site, request) = await portal.KnownSiteAsync(await portal.AddOrganisationAsync(OrganisationKind.Customer));
        await portal.IssueAsync(site, request, "L-1");
        async Task CheckInAsync(params double[] hoursLater)
        {
            foreach (var hours in hoursLater)
            {
                portal.Time.Advance(TimeSpan.FromHours(hours));
                var (status, answer) = await site.CheckInAsync(site.Sign(site.CheckIn("L-1")));
                (status, answer.GetProperty("duplicate").GetBoolean()).ShouldBe((HttpStatusCode.OK, false));
            }
        }

        // Every day, and twice an answer that was lost: one site.
        await CheckInAsync(24, 24, 1, 24, 23, 1, 24, 24);
        (await portal.FlagsAsync(site)).ShouldBeEmpty();

        // A copy, seven hours after the site. The third time in a week is the flag, and it holds the reason.
        await CheckInAsync(24 * 7, 7, 17, 7, 17);
        (await portal.FlagsAsync(site)).ShouldBeEmpty();
        await CheckInAsync(7, 17, 7);
        var flag = (await portal.FlagsAsync(site)).Single();
        flag.ShouldStartWith("CheckInsTooOften ");
        JsonDocument.Parse(flag[17..]).RootElement.GetProperty("checkIns").EnumerateArray().Select(c => c.GetProperty("minutesAfterTheOneBefore").GetInt32()).ShouldBe([420, 420, 420]);

        // A person closed it: what was before does not raise it again.
        await portal.WithDbAsync(db => db.Flags.ExecuteUpdateAsync(f => f.SetProperty(x => x.ClosedAt, portal.Time.GetUtcNow()), PortalHarness.Ct));
        await CheckInAsync(17, 7);
        (await portal.FlagsAsync(site)).Count.ShouldBe(1);

        await portal.WithDbAsync(db => db.Installations.ExecuteUpdateAsync(i => i.SetProperty(x => x.DuplicateSince, portal.Time.GetUtcNow()), PortalHarness.Ct));
        portal.Time.Advance(TimeSpan.FromHours(24));
        (await site.CheckInAsync(site.Sign(site.CheckIn("L-1")))).Answer.GetProperty("duplicate").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task LPT_U_093_A_check_in_brings_the_newer_licence_or_the_end_of_it()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        var bank = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        var (site, request) = await portal.KnownSiteAsync(bank);
        var (neighbour, other) = await portal.KnownSiteAsync(bank);
        await portal.IssueAsync(site, request, "L-1");
        await portal.IssueAsync(neighbour, other, "L-9");
        async Task<string> CheckInAsync(string licence, int version)
        {
            portal.Time.Advance(TimeSpan.FromHours(24));
            var answer = portal.Read((await site.CheckInAsync(site.Sign(site.CheckIn(licence, version)))).Answer.GetRawText()).Value;
            return $"{answer.Licence ?? "none"}, revoked {answer.Revoked}, duplicate {answer.Duplicate}";
        }

        (await site.CheckedInAsync("L-9")).ShouldBe("portal.checkIn.refused", "the licence of the neighbour");
        (await CheckInAsync("L-1", 1)).ShouldBe("none, revoked False, duplicate False");
        await portal.IssueAsync(site, request, "L-1", 2);
        (await CheckInAsync("L-1", 1)).ShouldBe("L-1 v2, revoked False, duplicate False");
        (await CheckInAsync("L-1", 2)).ShouldBe("none, revoked False, duplicate False");
        await portal.WithDbAsync(db => db.Licences.Where(l => l.LicenceId == "L-1" && l.Version == 2).ExecuteUpdateAsync(l => l.SetProperty(x => x.RevokedAt, portal.Time.GetUtcNow()), PortalHarness.Ct));
        (await CheckInAsync("L-1", 2)).ShouldBe("none, revoked True, duplicate False");
        (await CheckInAsync("L-1", 1)).ShouldBe("none, revoked True, duplicate False", "the version before is not a way out");
    }

    [Fact]
    public async Task LPT_U_135_The_answer_repeats_the_question_and_has_the_signature_of_the_key_for_answers()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        var (site, request) = await portal.KnownSiteAsync(await portal.AddOrganisationAsync(OrganisationKind.Customer));
        await portal.IssueAsync(site, request, "L-1");
        var asked = site.CheckIn("L-1");
        var (status, body) = await site.CheckInAsync(site.Sign(asked));

        status.ShouldBe(HttpStatusCode.OK);
        portal.Read(body.GetRawText()).Value.ShouldBe(new CheckInAnswer(site.InstallationId, "L-1", 1, (string)asked["sentAt"]!, (string)asked["nonce"]!, null, false, false));
        foreach (var (field, other) in new (string, JsonNode?)[] { ("revoked", true), ("duplicate", true), ("licence", "L-1 v2"), ("nonce", new string('0', 32)), ("sentAt", "2026-12-25T00:00:00Z"), ("version", 2), ("installationId", "other"), ("more", 1) })
        {
            var changed = JsonObject.Create(body)!;
            changed[field] = other;
            portal.Read(changed.ToJsonString()).IsSuccess.ShouldBeFalse(field);
        }
    }

    [Theory]
    [InlineData("no key")]
    [InlineData("no id")]
    [InlineData("not a key")]
    [InlineData("a key that the product does not have")]
    public async Task LPT_U_136_Without_a_key_that_the_product_accepts_no_check_in_is_answered_or_counted(string what)
    {
        Dictionary<string, string?> settings = what switch
        {
            "no key" => new() { ["Portal:CheckIn:Key"] = "" },
            "no id" => new() { ["Portal:CheckIn:KeyId"] = "" },
            "not a key" => new() { ["Portal:CheckIn:Key"] = "AAAA" },
            _ => new() { ["Portal:CheckIn:Key"] = Convert.ToBase64String(Signatures.NewKeyPair().PrivateKey) },
        };
        await using var portal = await PortalHarness.StartAsync(database, settings);
        var (site, request) = await portal.KnownSiteAsync(await portal.AddOrganisationAsync(OrganisationKind.Customer));
        await portal.IssueAsync(site, request, "L-1");

        var (status, answer) = await site.CheckInAsync(site.Sign(site.CheckIn("L-1")));
        (status, answer.GetProperty("code").GetString()).ShouldBe((HttpStatusCode.ServiceUnavailable, "portal.checkIn.unavailable"));
        (await portal.WithDbAsync(db => db.CheckIns.CountAsync(PortalHarness.Ct))).ShouldBe(0);
    }

    [Fact]
    public async Task LPT_U_094_Twenty_four_check_ins_a_day_and_the_last_thirty_are_kept()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        var (site, request) = await portal.KnownSiteAsync(await portal.AddOrganisationAsync(OrganisationKind.Customer));
        await portal.IssueAsync(site, request, "L-1");
        for (var i = 0; i < 24; i++)
        {
            portal.Time.Advance(TimeSpan.FromMinutes(1));
            (await site.CheckedInAsync("L-1")).ShouldBe("ok");
        }

        portal.Time.Advance(TimeSpan.FromMinutes(1));
        (await site.CheckedInAsync("L-1")).ShouldBe("portal.request.too_many");
        for (var i = 0; i < 10; i++)
        {
            portal.Time.Advance(TimeSpan.FromHours(24));
            (await site.CheckedInAsync("L-1")).ShouldBe("ok");
        }

        var kept = await portal.WithDbAsync(db => db.CheckIns.OrderBy(c => c.At).ToListAsync(PortalHarness.Ct));
        kept.Count.ShouldBe(30);
        kept[^1].At.ShouldBe(portal.Time.GetUtcNow(), TimeSpan.FromMilliseconds(1));
        (kept[^1].Address, JsonSerializer.Deserialize<RequestUsage>(kept[^1].Usage, JsonSerializerOptions.Web)!.DeviceUnits).ShouldBe(("192.0.2.1", 12.5m));
    }
}
