using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Licensing.Format;
using Watchpoint.Portal.Accounts;
using Watchpoint.Portal.Issuance;
using Watchpoint.Portal.Orders;
using Watchpoint.Portal.Review;
using Xunit;
using static Watchpoint.Portal.Tests.ReviewTests;

namespace Watchpoint.Portal.Tests;

/// <summary>From an approved request to a licence that the product takes (spec LPT §7).</summary>
public sealed class IssuingTests(PortalDatabase database)
{
    [Fact]
    public async Task LPT_U_037_The_licence_has_what_the_order_and_the_request_say()
    {
        await using var signer = await SignerHarness.StartAsync();
        await using var portal = await StartAsync(signer);
        var bank = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        var integrator = await portal.AddOrganisationAsync(OrganisationKind.Partner, customers: bank);
        using var site = new TestSite(portal);
        var request = site.Request(await AddOrderAsync(portal, bank, ["MA", "FR"], partner: integrator));
        await site.SendAsync(request);
        using var team = await portal.SignedInAsync(null, Roles.StaffLicensing);
        await ApproveAsync(team, request.RequestId);

        var answer = await site.AnswerAsync(request.RequestId);
        answer.GetProperty("status").GetString().ShouldBe("issued");
        var licence = signer.Product.Read(answer.GetProperty("licence").GetString()!).Value.Payload;
        licence.LicenceId.ShouldMatch(@"^LIC-\d{4}-\d{9}$");
        licence.Version.ShouldBe(1);
        (portal.Time.GetUtcNow() - licence.IssuedAt).ShouldBeLessThan(TimeSpan.FromSeconds(1));
        licence.Customer.ShouldBe(new CustomerInfo(bank.Reference, bank.Name));
        licence.Partner.ShouldBe(new PartnerInfo(integrator.Reference, integrator.Name));
        licence.Site.ShouldBe(new SiteInfo("Head office", site.InstallationId));
        licence.Type.ShouldBe(LicenceType.HardwareBound);
        licence.Nodes.Select(n => n.NodeId).ShouldBe(["node-1"]);
        licence.Nodes[0].Footprint.Components.ShouldBe(request.Nodes[0].Footprint.Components, ignoreOrder: true);
        licence.Model.ShouldBe(new LicenceModel(LicenceModelKind.Perpetual, new DateOnly(2030, 1, 1)));
        licence.Edition.ShouldBe("professional");
        licence.Quotas.DeviceUnits.ShouldBe(600);
        licence.Features.ShouldContain("int.salto");
        licence.Constraints.Countries.ShouldBe(["FR", "MA"]);
        (await portal.AuditAsync(request.RequestId)).ShouldBe(["request.received", "request.assigned", "request.approved", "licence.issued"]);
    }

    [Fact]
    public async Task LPT_U_134_The_licence_names_the_key_of_the_chip_that_the_request_names()
    {
        await using var signer = await SignerHarness.StartAsync();
        await using var portal = await StartAsync(signer);
        using var team = await portal.SignedInAsync(null, Roles.StaffLicensing);
        var (site, _) = await SiteAsync(portal, await portal.AddOrganisationAsync(OrganisationKind.Customer));
        var key = NodeFootprint.ChipKeyOf([1, 2, 3]);
        var request = site.Request(null, RequestKind.Rehost);
        var node = request.Nodes[0];
        request = request with { Nodes = [node with { ChipKey = key }, node with { NodeId = "node-2" }] };
        (await site.SendAsync(request)).Status.ShouldBe(HttpStatusCode.OK);

        await ApproveAsync(team, request.RequestId);

        var licence = (await site.AnswerAsync(request.RequestId)).GetProperty("licence").GetString()!;
        signer.Product.Read(licence).Value.Payload.Nodes.Select(n => (n.NodeId, n.ChipKey)).ShouldBe([("node-1", key), ("node-2", null)]);
    }

    [Fact]
    public async Task LPT_U_038_The_next_licence_of_an_installation_keeps_the_number_and_has_the_next_version()
    {
        await using var signer = await SignerHarness.StartAsync();
        await using var portal = await StartAsync(signer);
        using var team = await portal.SignedInAsync(null, Roles.StaffLicensing);
        var bank = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        var (site, first) = await SiteAsync(portal, bank);
        var (_, other) = await SiteAsync(portal, bank);
        await ApproveAsync(team, first);

        // Approved while the signer is away: its number is taken all the same.
        await signer.StopAsync();
        var second = await SendAsync(site);
        await ApproveAsync(team, second);
        await signer.StartAgainAsync();
        var third = await SendAsync(site);
        await ApproveAsync(team, third);
        (await team.StatusAsync(HttpMethod.Post, $"requests/{second}/issue")).ShouldBe(HttpStatusCode.NoContent);
        await ApproveAsync(team, other, only: "edition");

        var issued = await portal.WithDbAsync(db => db.Licences.ToDictionaryAsync(l => l.RequestId, PortalHarness.Ct));
        issued.Count.ShouldBe(4);
        (issued[first].Version, issued[second].Version, issued[third].Version, issued[other].Version).ShouldBe((1, 2, 3, 1));
        (issued[second].LicenceId, issued[third].LicenceId).ShouldBe((issued[first].LicenceId, issued[first].LicenceId));
        issued[other].LicenceId.ShouldNotBe(issued[first].LicenceId);
    }

    [Fact]
    public async Task LPT_U_137_A_licence_replaces_the_one_that_the_site_has_from_another_installation_of_the_same_customer()
    {
        await using var signer = await SignerHarness.StartAsync();
        await using var portal = await StartAsync(signer);
        using var team = await portal.SignedInAsync(null, Roles.StaffLicensing);
        var bank = await portal.AddOrganisationAsync(OrganisationKind.Customer);

        // Installed anew twice: each time the site still has the licence of the installation before.
        var first = await LicensedAsync(bank, null);
        first.Licence.Replaces.ShouldBeNull();
        var second = await LicensedAsync(bank, first.Licence.LicenceId);
        second.Licence.Replaces.ShouldBe([first.Licence.LicenceId]);
        var third = await LicensedAsync(bank, second.Licence.LicenceId);
        third.Licence.Replaces.ShouldBe([second.Licence.LicenceId, first.Licence.LicenceId]);

        // The next version goes on with the list, and never names itself.
        var next = await IssuedAsync(third.Site, third.Licence.LicenceId);
        (next.LicenceId, next.Version).ShouldBe((third.Licence.LicenceId, 2));
        next.Replaces.ShouldBe(third.Licence.Replaces);

        // What the site says counts only for a licence that the portal gave this customer.
        (await LicensedAsync(await portal.AddOrganisationAsync(OrganisationKind.Customer), first.Licence.LicenceId)).Licence.Replaces.ShouldBeNull();
        (await LicensedAsync(bank, "LIC-2020-000001")).Licence.Replaces.ShouldBeNull();

        async Task<(TestSite Site, LicencePayload Licence)> LicensedAsync(Organisation customer, string? current)
        {
            var (site, _) = await SiteAsync(portal, customer);
            return (site, await IssuedAsync(site, current));
        }

        async Task<LicencePayload> IssuedAsync(TestSite site, string? current)
        {
            var request = site.Request(null, RequestKind.Renewal) with { CurrentLicenceId = current };
            (await site.SendAsync(request)).Status.ShouldBe(HttpStatusCode.OK);
            await ApproveAsync(team, request.RequestId);
            (await team.JsonAsync(HttpMethod.Get, $"requests/{request.RequestId}/review")).GetProperty("team").GetProperty("licence").GetProperty("replaces").GetArrayLength()
                .ShouldBe((await PayloadAsync()).Replaces?.Count ?? 0);
            return await PayloadAsync();

            async Task<LicencePayload> PayloadAsync() =>
                signer.Product.Read((await site.AnswerAsync(request.RequestId)).GetProperty("licence").GetString()!).Value.Payload;
        }
    }

    [Fact]
    public void LPT_U_039_The_dates_follow_the_model()
    {
        var now = new DateTimeOffset(2027, 3, 1, 10, 0, 0, 500, TimeSpan.Zero);
        var lastSecond = new DateTimeOffset(2027, 3, 1, 23, 59, 59, TimeSpan.Zero);
        LicenceModel ModelOf(params (LicenceModelKind Kind, DateOnly Until)[] orders) => Build(now, [.. orders.Select(o => Order(o.Kind, o.Until))]).Value!.Model;
        ModelOf((LicenceModelKind.Perpetual, new(2026, 1, 1))).ShouldBe(new LicenceModel(LicenceModelKind.Perpetual, new DateOnly(2026, 1, 1)), "support that is over is no reason to refuse");
        ModelOf((LicenceModelKind.Subscription, new(2027, 3, 1))).ShouldBe(new LicenceModel(LicenceModelKind.Subscription, TermEnd: lastSecond), "the last day counts whole");
        foreach (var kind in new[] { LicenceModelKind.Trial, LicenceModelKind.Demo, LicenceModelKind.Nfr, LicenceModelKind.Developer })
        {
            ModelOf((kind, new(2027, 3, 1))).ShouldBe(new LicenceModel(kind, ExpiresAt: lastSecond));
            Build(now, Order(kind, new(2027, 2, 28))).Problem!.Code.ShouldBe("portal.request.term_over");
        }

        Build(now, Order(LicenceModelKind.Subscription, new(2027, 2, 28))).Problem!.Code.ShouldBe("portal.request.term_over");
        ModelOf((LicenceModelKind.Perpetual, new(2028, 1, 1)), (LicenceModelKind.Perpetual, new(2029, 1, 1)), (LicenceModelKind.Perpetual, new(2027, 1, 1))).SupportUntil.ShouldBe(new DateOnly(2029, 1, 1));
        Build(now, Order(LicenceModelKind.Perpetual, new(2028, 1, 1)), Order(LicenceModelKind.Subscription, new(2028, 1, 1))).Problem!.Code.ShouldBe("portal.request.models_differ");

        // Ten years from the day of the order, licensed on that day, is what the signer takes.
        SignerPolicyTakes(Build(now, Order(LicenceModelKind.Subscription, new(2037, 3, 1))).Value!, now);
    }

    [Fact]
    public void LPT_U_040_The_countries_are_those_that_every_order_with_a_list_allows()
    {
        var now = new DateTimeOffset(2027, 3, 1, 10, 0, 0, TimeSpan.Zero);
        Order With(params string[] countries) => Order(LicenceModelKind.Perpetual, new(2030, 1, 1), countries);
        Build(now, With()).Value!.Constraints.Countries.ShouldBeNull();
        Build(now, With("MA", "FR"), With()).Value!.Constraints.Countries.ShouldBe(["FR", "MA"]);
        Build(now, With("MA", "FR"), With("MA", "ES")).Value!.Constraints.Countries.ShouldBe(["MA"]);
        Build(now, With("MA"), With("FR")).Problem!.Code.ShouldBe("portal.request.lines_invalid");
    }

    [Fact]
    public async Task LPT_U_041_The_reviewer_sees_the_licence_and_what_changes_before_and_after()
    {
        await using var signer = await SignerHarness.StartAsync();
        await using var portal = await StartAsync(signer);
        using var team = await portal.SignedInAsync(null, Roles.StaffLicensing);
        using var viewer = await portal.SignedInAsync(null, Roles.StaffViewer);
        var bank = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        var (site, first) = await SiteAsync(portal, bank);
        var lines = await LinesAsync(team, first);
        var draft = await team.JsonAsync(HttpMethod.Post, $"requests/{first}/draft", new { lines });
        (draft.GetProperty("licenceId").ValueKind, draft.GetProperty("version").GetInt32(), draft.GetProperty("differences").GetArrayLength()).ShouldBe((JsonValueKind.Null, 1, 0));
        (await viewer.StatusAsync(HttpMethod.Post, $"requests/{first}/draft", new { lines })).ShouldBe(HttpStatusCode.Forbidden);
        (await team.RefusalAsync(HttpMethod.Post, $"requests/{first}/draft", new { lines = Array.Empty<Guid>() })).ShouldBe((HttpStatusCode.BadRequest, "portal.request.lines_invalid"));
        (await portal.WithDbAsync(db => db.LicenceDrafts.CountAsync(PortalHarness.Ct))).ShouldBe(0);
        await ApproveAsync(team, first);

        // Another machine beside the old one, whose board and disk are new; more units; no integration.
        await AddOrderAsync(portal, bank, number: "more", until: new DateOnly(2031, 1, 1));
        var before = site.Request(null);
        var parts = before.Nodes[0].Footprint.Components.ToDictionary(c => c.Key, c => c.Key is "board" or "disk" ? new string('a', 32) : c.Value);
        var second = before with { Kind = RequestKind.Modification, Nodes = [new NodeFootprint("node-1", new Footprint(1, parts)), new NodeFootprint("node-2", before.Nodes[0].Footprint)] };
        (await site.SendAsync(second)).Status.ShouldBe(HttpStatusCode.OK);
        var chosen = await portal.WithDbAsync(db => db.OrderSites.SelectMany(s => s.Items, (s, i) => new { s.InstallationId, i.Kind, i.Id })
            .Where(i => i.InstallationId == null ? i.Kind == ItemKind.DeviceUnits : i.Kind != ItemKind.Feature).Select(i => i.Id).ToListAsync(PortalHarness.Ct));
        static string[] Differences(JsonElement view) => [.. view.GetProperty("differences").EnumerateArray().Select(d => $"{d.GetProperty("what").GetString()}: {d.GetProperty("from").GetString()} > {d.GetProperty("to").GetString()}")];
        string[] expected = ["type: hardwareBound > onlineValidated", "until: 2030-01-01 > 2031-01-01", "deviceUnits: 600 > 700", "feature: int.salto > ", "hardware: node-1 > 3/5", "node:  > node-2"];
        var next = await team.JsonAsync(HttpMethod.Post, $"requests/{second.RequestId}/draft", new { lines = chosen, type = "onlineValidated" });
        Differences(next).ShouldBe(expected);
        (next.GetProperty("version").GetInt32(), next.GetProperty("currentVersion").GetInt32()).ShouldBe((2, 1));

        await team.StatusAsync(HttpMethod.Post, $"requests/{second.RequestId}/assign", new { revision = 0 });
        (await team.StatusAsync(HttpMethod.Post, $"requests/{second.RequestId}/approve", new { revision = 1, lines = chosen, type = "onlineValidated" })).ShouldBe(HttpStatusCode.NoContent);
        var after = (await team.JsonAsync(HttpMethod.Get, $"requests/{second.RequestId}/review")).GetProperty("team");
        after.GetProperty("type").GetString().ShouldBe("onlineValidated");
        Differences(after.GetProperty("licence")).ShouldBe(expected);
        (await team.StatusAsync(HttpMethod.Post, $"requests/{second.RequestId}/draft", new { lines = chosen })).ShouldBe(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task LPT_U_042_Two_people_choose_the_same_kind_of_licence()
    {
        await using var signer = await SignerHarness.StartAsync();
        await using var portal = await StartAsync(signer, new() { ["Portal:SecondApprovalAbove"] = "0" });
        var (site, id) = await SiteAsync(portal, await portal.AddOrganisationAsync(OrganisationKind.Customer));
        using var one = await portal.SignedInAsync(null, Roles.StaffLicensing);
        using var two = await portal.SignedInAsync(null, Roles.StaffLicensing);
        await one.StatusAsync(HttpMethod.Post, $"requests/{id}/assign", new { revision = 0 });
        var lines = await LinesAsync(one, id);
        async Task<string?> ApproveAsync(Browser who, int revision, object body)
        {
            (await who.StatusAsync(HttpMethod.Post, $"requests/{id}/approve", body)).ShouldBe(HttpStatusCode.NoContent, $"{revision}");
            return (await site.AnswerAsync(id)).GetProperty("status").GetString();
        }

        (await ApproveAsync(one, 1, new { revision = 1, lines, type = "onlineValidated" })).ShouldBe("inReview");
        (await ApproveAsync(two, 2, new { revision = 2, lines })).ShouldBe("inReview", "another kind: the second is the first again");
        (await ApproveAsync(one, 3, new { revision = 3, lines })).ShouldBe("issued");
        signer.Product.Read((await site.AnswerAsync(id)).GetProperty("licence").GetString()!).Value.Payload.Type.ShouldBe(LicenceType.HardwareBound);
    }

    [Fact]
    public async Task LPT_U_050_The_file_that_people_download_is_good_for_the_product_until_somebody_changes_it()
    {
        await using var signer = await SignerHarness.StartAsync();
        await using var portal = await StartAsync(signer);
        var bank = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        var (_, id) = await SiteAsync(portal, bank);
        var (_, foreign) = await SiteAsync(portal, await portal.AddOrganisationAsync(OrganisationKind.Customer));
        using var team = await portal.SignedInAsync(null, Roles.StaffLicensing);
        await ApproveAsync(team, id);
        await ApproveAsync(team, foreign);
        using var customer = await portal.SignedInAsync(bank, Roles.CustomerUser);
        var licences = await customer.JsonAsync(HttpMethod.Get, "licences");
        licences.GetArrayLength().ShouldBe(1);
        (await team.JsonAsync(HttpMethod.Get, "licences")).GetArrayLength().ShouldBe(2);
        var number = licences[0].GetProperty("licenceId").GetString();
        using var response = await customer.SendAsync(HttpMethod.Get, $"licences/{number}/1/file");
        response.Content.Headers.ContentDisposition!.FileName.ShouldBe($"{number}-v1.wplic");
        var file = await response.Content.ReadAsStringAsync(PortalHarness.Ct);
        signer.Product.Read(file).IsSuccess.ShouldBeTrue();
        signer.Product.Read(file.Replace("\"deviceUnits\":600", "\"deviceUnits\":900", StringComparison.Ordinal)).Error.Code.Value.ShouldBe(LicenceFormatErrors.InvalidSignature);

        var others = await portal.WithDbAsync(db => db.Licences.Where(l => l.RequestId == foreign).Select(l => l.LicenceId).SingleAsync(PortalHarness.Ct));
        (await customer.StatusAsync(HttpMethod.Get, $"licences/{others}/1/file")).ShouldBe(HttpStatusCode.NotFound);
        (await customer.StatusAsync(HttpMethod.Get, $"licences/{number}/2/file")).ShouldBe(HttpStatusCode.NotFound);

        // Page after page, the newest version of a licence first.
        (await team.JsonAsync(HttpMethod.Get, $"licences?after={number}&version=1")).EnumerateArray().Select(l => l.GetProperty("licenceId").GetString()).ShouldNotContain(number);
        (await team.JsonAsync(HttpMethod.Get, $"licences?after={number}&version=2")).EnumerateArray().Select(l => l.GetProperty("licenceId").GetString()).ShouldContain(number);

        // Or what was issued last first, also when its number comes last; of the same moment the one with the lower number.
        async Task<List<string>> NewestAsync(string query) =>
            [.. (await team.JsonAsync(HttpMethod.Get, "licences?newest=true" + query)).EnumerateArray().Select(l => l.GetProperty("licenceId").GetString()!)];
        var byNumber = new[] { number!, others }.Order(StringComparer.Ordinal).ToList();
        (await NewestAsync("")).ShouldBe(byNumber);
        (await NewestAsync($"&after={byNumber[0]}&version=1")).ShouldBe([byNumber[1]]);
        await portal.WithDbAsync(db => db.Licences.Where(l => l.LicenceId == byNumber[1]).ExecuteUpdateAsync(l => l.SetProperty(x => x.IssuedAt, x => x.IssuedAt.AddMinutes(1)), PortalHarness.Ct));
        (await NewestAsync("")).ShouldBe([byNumber[1], byNumber[0]]);
        (await NewestAsync($"&after={byNumber[1]}&version=1")).ShouldBe([byNumber[0]]);
        (await NewestAsync($"&after={byNumber[0]}&version=1")).ShouldBeEmpty();
    }

    [Fact]
    public async Task LPT_U_100_While_the_signer_is_away_a_request_waits_and_gets_one_licence_later()
    {
        await using var signer = await SignerHarness.StartAsync();
        await using var portal = await StartAsync(signer);
        using var team = await portal.SignedInAsync(null, Roles.StaffLicensing);
        using var viewer = await portal.SignedInAsync(null, Roles.StaffViewer);
        var bank = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        var uploader = await portal.AddUserAsync(bank, Roles.CustomerUser);
        await portal.WithDbAsync(db => db.Users.Where(u => u.Id == uploader.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Language, "fr"), PortalHarness.Ct));
        var (site, id) = await SiteAsync(portal, bank);
        await portal.WithDbAsync(db => db.Requests.ExecuteUpdateAsync(r => r.SetProperty(x => x.UploadedBy, uploader.Id), PortalHarness.Ct));
        await signer.StopAsync();
        await ApproveAsync(team, id);
        (await site.AnswerAsync(id)).GetProperty("status").GetString().ShouldBe("approved");
        (await team.RefusalAsync(HttpMethod.Post, $"requests/{id}/issue")).ShouldBe((HttpStatusCode.ServiceUnavailable, "portal.signer.unavailable"));
        (await viewer.StatusAsync(HttpMethod.Post, $"requests/{id}/issue")).ShouldBe(HttpStatusCode.Forbidden);
        (await team.StatusAsync(HttpMethod.Post, $"requests/{Guid.NewGuid()}/issue")).ShouldBe(HttpStatusCode.NotFound);
        portal.Mails.Count.ShouldBe(0);

        await signer.StartAgainAsync();
        portal.Time.Advance(TimeSpan.FromHours(1));
        var people = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => portal.SignedInAsync(null, Roles.StaffLicensing)));
        var tries = await Task.WhenAll(people.Select(p => p.StatusAsync(HttpMethod.Post, $"requests/{id}/issue")));
        tries.Order().ShouldBe([HttpStatusCode.NoContent, HttpStatusCode.Conflict, HttpStatusCode.Conflict, HttpStatusCode.Conflict]);
        (await portal.WithDbAsync(db => db.Licences.CountAsync(PortalHarness.Ct))).ShouldBe(1);
        (await portal.AuditAsync(id)).Count(a => a == "licence.issued").ShouldBe(1);
        var mail = portal.Mails.Take();
        (mail.To, mail.Subject).ShouldBe((uploader.Email!, "Votre licence Watchpoint est prête"));
        mail.Body.ShouldContain($"{PortalHarness.Address}/requests/{id}");
        portal.Mails.Count.ShouldBe(0);
    }

    [Fact]
    public async Task LPT_U_101_The_product_takes_no_licence_that_a_test_key_signed_and_the_portal_does_not_store_it()
    {
        await using var signer = await SignerHarness.StartAsync();

        // The portal as it is, with the product's own keys.
        await using var portal = await PortalHarness.StartAsync(database, signer.Portal);
        using var team = await portal.SignedInAsync(null, Roles.StaffLicensing);
        var (site, id) = await SiteAsync(portal, await portal.AddOrganisationAsync(OrganisationKind.Customer));
        await ApproveAsync(team, id);
        (await team.RefusalAsync(HttpMethod.Post, $"requests/{id}/issue")).ShouldBe((HttpStatusCode.BadGateway, "portal.signer.not_verified"));
        (await site.AnswerAsync(id)).GetProperty("status").GetString().ShouldBe("approved");
        (await portal.WithDbAsync(db => db.Licences.CountAsync(PortalHarness.Ct))).ShouldBe(0);
        var payload = await portal.WithDbAsync(db => db.LicenceDrafts.Select(d => d.Payload).SingleAsync(PortalHarness.Ct));
        var file = LicenceFile.Write(payload, SignerHarness.KeyId, Signatures.Sign(Encoding.UTF8.GetBytes(payload), signer.Key.PrivateKey));
        signer.Product.Read(file).IsSuccess.ShouldBeTrue();
        LicenceDocument.Parse(file).Error.Code.Value.ShouldBeOneOf(LicenceFormatErrors.UnknownKey, LicenceFormatErrors.NoReleaseKey);
    }

    [Fact]
    public async Task LPT_U_102_The_portal_talks_only_to_its_signer_and_takes_the_next_number_after_a_restore()
    {
        await using var signer = await SignerHarness.StartAsync();
        await using var portal = await StartAsync(signer);
        using var team = await portal.SignedInAsync(null, Roles.StaffLicensing);
        var bank = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        var (site, first) = await SiteAsync(portal, bank);
        await ApproveAsync(team, first);

        // The signer signed a version 2 that the portal's database, put back from a copy, does not know.
        var known = LicenceFile.ReadPayload(await portal.WithDbAsync(db => db.LicenceDrafts.Select(d => d.Payload).SingleAsync(PortalHarness.Ct)))!;
        await signer.SignAsync(LicenceFile.Canonical(known with { Version = 2, Edition = "enterprise" }));
        var second = await SendAsync(site);
        await ApproveAsync(team, second);
        (await site.AnswerAsync(second)).GetProperty("status").GetString().ShouldBe("approved");
        (await team.StatusAsync(HttpMethod.Post, $"requests/{second}/issue")).ShouldBe(HttpStatusCode.NoContent);
        var licence = signer.Product.Read((await site.AnswerAsync(second)).GetProperty("licence").GetString()!).Value.Payload;
        (licence.LicenceId, licence.Version).ShouldBe((known.LicenceId, 3));

        // Something else on that address is not asked.
        var wrong = signer.Portal;
        wrong["Portal:Signer:ServerFingerprint"] = signer.Fingerprint("stranger");
        await using var misled = await PortalHarness.StartAsync(database, wrong, services => services.AddSingleton(signer.Product));
        using var other = await misled.SignedInAsync(null, Roles.StaffLicensing);
        var (_, id) = await SiteAsync(misled, await misled.AddOrganisationAsync(OrganisationKind.Customer));
        await ApproveAsync(other, id);
        (await other.RefusalAsync(HttpMethod.Post, $"requests/{id}/issue")).ShouldBe((HttpStatusCode.ServiceUnavailable, "portal.signer.unavailable"));
        await signer.StopAsync();
        (await File.ReadAllLinesAsync(signer.SignatureFile, PortalHarness.Ct)).Length.ShouldBe(3);
    }

    [Fact]
    public async Task LPT_U_103_A_licence_that_was_taken_back_is_not_handed_out_and_its_site_hears_it()
    {
        await using var signer = await SignerHarness.StartAsync();
        await using var portal = await StartAsync(signer);
        using var team = await portal.SignedInAsync(null, Roles.StaffLicensing);
        using var viewer = await portal.SignedInAsync(null, Roles.StaffViewer);
        var (site, first) = await SiteAsync(portal, await portal.AddOrganisationAsync(OrganisationKind.Customer));
        await ApproveAsync(team, first);
        var number = (await team.JsonAsync(HttpMethod.Get, $"licences?installation={site.InstallationId}"))[0].GetProperty("licenceId").GetString()!;
        (await site.CheckedInAsync(number)).ShouldBe("ok");

        (await viewer.StatusAsync(HttpMethod.Post, $"licences/{number}/revoke", new { reason = "x" })).ShouldBe(HttpStatusCode.Forbidden);
        (await team.StatusAsync(HttpMethod.Post, $"licences/{number}/revoke", new { reason = " " })).ShouldBe(HttpStatusCode.BadRequest);
        (await team.StatusAsync(HttpMethod.Post, "licences/LIC-1/revoke", new { reason = "Not paid" })).ShouldBe(HttpStatusCode.NotFound);
        (await team.StatusAsync(HttpMethod.Post, $"licences/{number}/revoke", new { reason = "Not paid" })).ShouldBe(HttpStatusCode.NoContent);
        (await team.StatusAsync(HttpMethod.Post, $"licences/{number}/revoke", new { reason = "Again" })).ShouldBe(HttpStatusCode.Conflict);
        portal.Time.Advance(TimeSpan.FromMinutes(1));
        (await site.CheckInAsync(site.Sign(site.CheckIn(number)))).Answer.GetProperty("revoked").GetBoolean().ShouldBeTrue();
        (await site.AnswerAsync(first)).GetProperty("licence").ValueKind.ShouldBe(JsonValueKind.Null);
        (await team.StatusAsync(HttpMethod.Get, $"licences/{number}/1/file")).ShouldBe(HttpStatusCode.NotFound);
        var line = await portal.WithDbAsync(db => db.Audit.SingleAsync(a => a.Action == "licence.revoked", PortalHarness.Ct));
        line.Details.ShouldNotBeNull().ShouldContain("Not paid");

        // A new request gives the site a licence again.
        var second = await SendAsync(site);
        await ApproveAsync(team, second);
        portal.Time.Advance(TimeSpan.FromMinutes(1));
        var (_, answer) = await site.CheckInAsync(site.Sign(site.CheckIn(number)));
        answer.GetProperty("revoked").GetBoolean().ShouldBeFalse();
        signer.Product.Read(answer.GetProperty("licence").GetString()!).Value.Payload.Version.ShouldBe(2);
    }

    [Fact]
    public async Task LPT_U_119_A_site_is_shown_with_its_newest_licence_to_who_may_see_its_customer()
    {
        await using var signer = await SignerHarness.StartAsync();
        await using var portal = await StartAsync(signer);
        using var team = await portal.SignedInAsync(null, Roles.StaffLicensing);
        var bank = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        var (site, first) = await SiteAsync(portal, bank);
        var (waiting, _) = await SiteAsync(portal, bank);
        await ApproveAsync(team, first);
        await ApproveAsync(team, await SendAsync(site));

        using var person = await portal.SignedInAsync(bank, Roles.CustomerUser);
        var sites = (await person.JsonAsync(HttpMethod.Get, "installations")).EnumerateArray().ToDictionary(i => i.GetProperty("id").GetString()!);
        sites.Keys.ShouldBe([site.InstallationId, waiting.InstallationId], ignoreOrder: true);
        sites[waiting.InstallationId].GetProperty("licence").ValueKind.ShouldBe(JsonValueKind.Null);
        var licence = sites[site.InstallationId].GetProperty("licence");
        (licence.GetProperty("version").GetInt32(), licence.GetProperty("model").GetString(), licence.GetProperty("until").GetString(), licence.GetProperty("edition").GetString(), licence.GetProperty("revoked").GetBoolean())
            .ShouldBe((2, "perpetual", "2030-01-01", "professional", false));
        licence.GetProperty("quotas").GetProperty("deviceUnits").GetDecimal().ShouldBe(600);

        var one = $"installations/{site.InstallationId}";
        (await team.StatusAsync(HttpMethod.Post, $"licences/{licence.GetProperty("licenceId").GetString()}/revoke", new { reason = "Not paid" })).ShouldBe(HttpStatusCode.NoContent);
        var shown = await person.JsonAsync(HttpMethod.Get, one);
        shown.GetProperty("licence").GetProperty("revoked").GetBoolean().ShouldBeTrue();
        shown.GetProperty("openFlags").ValueKind.ShouldBe(JsonValueKind.Null);

        // Somebody else's and one that does not exist are the same answer.
        using var stranger = await portal.SignedInAsync(await portal.AddOrganisationAsync(OrganisationKind.Customer), Roles.CustomerAdmin);
        (await stranger.RefusalAsync(HttpMethod.Get, one)).ShouldBe((HttpStatusCode.NotFound, "portal.not_found"));
        (await stranger.RefusalAsync(HttpMethod.Get, "installations/nobody")).ShouldBe((HttpStatusCode.NotFound, "portal.not_found"));
    }

    [Fact]
    public async Task LPT_U_133_A_site_keeps_its_number_and_the_highest_version_is_its_present_licence()
    {
        await using var signer = await SignerHarness.StartAsync();
        await using var portal = await StartAsync(signer);
        using var team = await portal.SignedInAsync(null, Roles.StaffLicensing);
        var bank = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        var (site, first) = await SiteAsync(portal, bank);
        await ApproveAsync(team, first);
        var number = (await ShownAsync()).Number;
        (await team.StatusAsync(HttpMethod.Post, $"licences/{number}/revoke", new { reason = "Not paid" })).ShouldBe(HttpStatusCode.NoContent);
        (await ShownAsync()).ShouldBe((number, 1, true));

        await ApproveAsync(team, await SendAsync(site));
        (await ShownAsync()).ShouldBe((number, 2, false));
        var history = (await team.JsonAsync(HttpMethod.Get, $"licences?installation={site.InstallationId}")).EnumerateArray().ToList();
        history.Select(l => (l.GetProperty("licenceId").GetString(), l.GetProperty("version").GetInt32())).ShouldBe([(number, 2), (number, 1)]);

        // A licence that got a new version because the signer knew the old one was approved before the one that it follows.
        await portal.WithDbAsync(db => db.Licences.Where(l => l.Version == 2).ExecuteUpdateAsync(l => l.SetProperty(x => x.IssuedAt, DateTimeOffset.UnixEpoch), PortalHarness.Ct));
        var (_, answer) = await site.CheckInAsync(site.Sign(site.CheckIn(number)));
        answer.GetProperty("revoked").GetBoolean().ShouldBeFalse();
        signer.Product.Read(answer.GetProperty("licence").GetString()!).Value.Payload.Version.ShouldBe(2);
        site.Dispose();

        async Task<(string Number, int Version, bool Revoked)> ShownAsync()
        {
            var licence = (await team.JsonAsync(HttpMethod.Get, "installations"))[0].GetProperty("licence");
            return (licence.GetProperty("licenceId").GetString()!, licence.GetProperty("version").GetInt32(), licence.GetProperty("revoked").GetBoolean());
        }
    }

    private Task<PortalHarness> StartAsync(SignerHarness signer, Dictionary<string, string?>? settings = null) =>
        PortalHarness.StartAsync(database, new(signer.Portal.Concat(settings ?? [])), services => services.AddSingleton(signer.Product));

    internal static async Task<Guid> SendAsync(TestSite site)
    {
        var request = site.Request(null, RequestKind.Renewal);
        (await site.SendAsync(request)).Status.ShouldBe(HttpStatusCode.OK);
        return request.RequestId;
    }

    /// <summary>Takes and approves with the lines that the installation of the request has.</summary>
    internal static async Task ApproveAsync(Browser team, Guid id, string? only = null, string type = "hardwareBound")
    {
        (await team.StatusAsync(HttpMethod.Post, $"requests/{id}/assign", new { revision = 0 })).ShouldBe(HttpStatusCode.NoContent);
        var view = await team.JsonAsync(HttpMethod.Get, $"requests/{id}/review");
        var lines = view.GetProperty("team").GetProperty("lines").EnumerateArray()
            .Where(l => only is null || l.GetProperty("item").GetProperty("kind").GetString() == only).Select(l => l.GetProperty("id").GetGuid()).ToList();
        (await team.StatusAsync(HttpMethod.Post, $"requests/{id}/approve", new { revision = 1, lines, type })).ShouldBe(HttpStatusCode.NoContent);
    }

    private static Order Order(LicenceModelKind model, DateOnly until, params string[] countries) => new() { Number = "x", Model = model, Until = until, Countries = [.. countries] };

    private static Web.Outcome<LicencePayload> Build(DateTimeOffset now, params Order[] orders)
    {
        var request = new LicenceRequestDocument(
            LicenceRequestFile.DocumentFormat, Guid.NewGuid(), RequestKind.Activation, null, null, new RequestSite("Site", "site-1", "UTC", null), SignerTests.Good.Nodes, TestSite.Usage, "1.4.0", now, null);
        var customer = new Organisation { Kind = OrganisationKind.Customer, Reference = "C-1", Name = "Bank" };
        return LicenceBuilder.Build(request, LicenceContent.From([Item(ItemKind.Edition, "professional")])!, orders, LicenceType.HardwareBound, customer, null, null, now);
    }

    private static void SignerPolicyTakes(LicencePayload payload, DateTimeOffset now) => Signer.SigningPolicy.Check(LicenceFile.Canonical(payload), now).Refused.ShouldBeNull();
}
