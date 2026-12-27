using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Watchpoint.Licensing.Format;
using Watchpoint.Portal.Accounts;
using Watchpoint.Portal.CheckIn;
using Watchpoint.Portal.Orders;
using Watchpoint.Portal.Requests;
using Watchpoint.Portal.Review;
using Xunit;

namespace Watchpoint.Portal.Tests;

/// <summary>The review of requests, the checks and the flags (spec LPT §6.2, §6.3).</summary>
public sealed class ReviewTests(PortalDatabase database)
{
    [Fact]
    public void LPT_U_023_The_lines_of_orders_give_one_edition_with_what_was_bought_on_top()
    {
        var content = LicenceContent.From([Item(ItemKind.Edition, "essential"), Item(ItemKind.DeviceUnits, null, 200), Item(ItemKind.DeviceUnits, null, 50), Item(ItemKind.Feature, "int.salto"), Item(ItemKind.RemoteHosts, null, 1)])!;
        (content.Edition, content.Quotas).ShouldBe(("essential", new LicenceQuotas(350, 2, 2, 0, 1, 1)));
        content.Features.ShouldBe(["int.salto"]);
        LicenceContent.From([Item(ItemKind.Edition, "enterprise"), Item(ItemKind.Feature, "opt.scripting")])!.Features.ShouldBe(["opt.reports.scheduled", "opt.scripting"]);
        LicenceContent.From([Item(ItemKind.DeviceUnits, null, 5)]).ShouldBeNull();
        LicenceContent.From([Item(ItemKind.Edition, "essential"), Item(ItemKind.Edition, "enterprise")]).ShouldBeNull();

        content.ExceededBy(new RequestUsage(350, 2, 2, 0, 1, 1, ["int.salto"])).ShouldBeEmpty();
        content.ExceededBy(new RequestUsage(350.5m, 3, 2, 1, 1, 2, ["int.salto", "int.paxton"])).ShouldBe(["deviceUnits", "desktopSeats", "mobileUsers", "remoteHosts", "int.paxton"]);
    }

    [Fact]
    public async Task LPT_U_024_A_reviewer_sees_what_is_unusual_and_a_usual_request_shows_nothing()
    {
        await using var portal = await PortalHarness.StartAsync(database, new() { ["Portal:OldestVersion"] = "1.4.0" });
        var bank = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        using var team = await portal.SignedInAsync(null, Roles.StaffLicensing);
        var (site, usual) = await SiteAsync(portal, bank, ["MA", "FR"]);
        (await ChecksAsync(team, usual)).ShouldBeEmpty();

        async Task<Guid> SendAsync(TestSite from, Func<LicenceRequestDocument, LicenceRequestDocument> change, RequestKind kind = RequestKind.Modification)
        {
            var request = change(from.Request(null, kind));
            (await from.SendAsync(request)).Status.ShouldBe(HttpStatusCode.OK);
            return request.RequestId;
        }

        (await ChecksAsync(team, await SendAsync(site, r => r with { Usage = r.Usage with { WebSeats = 99, Features = ["int.paxton"] } }))).ShouldBe(["usageAboveOrder webSeats,int.paxton"]);
        (await ChecksAsync(team, await SendAsync(site, r => r with { Site = r.Site with { Country = "DE" } }))).ShouldBe(["countryNotInOrder DE"]);
        (await ChecksAsync(team, await SendAsync(site, r => r with { WatchpointVersion = "1.3.9" }))).ShouldBe(["oldVersion 1.3.9"]);
        (await ChecksAsync(team, await SendAsync(site, r => r with { WatchpointVersion = "1.10.0-beta.1", Site = r.Site with { Country = null } }))).ShouldBeEmpty();

        using var copy = new TestSite(portal) { InstallationId = site.InstallationId };
        (await ChecksAsync(team, await SendAsync(copy, r => r, RequestKind.Renewal))).ShouldBe(["otherKey "]);

        await portal.WithDbAsync(db =>
        {
            db.CheckIns.AddRange(Enumerable.Range(1, 3).Select(i => $"192.0.2.{i / 2}").Select(address => new CheckInEntry { InstallationId = site.InstallationId, At = portal.Time.GetUtcNow(), LicenceId = "L-1", Usage = "{}", Address = address }));
            return db.SaveChangesAsync(PortalHarness.Ct);
        });
        (await ChecksAsync(team, usual)).ShouldBe(["severalAddresses 2"]);
    }

    [Fact]
    public async Task LPT_U_025_Hardware_with_a_licence_elsewhere_is_named_when_three_of_five_match()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        using var team = await portal.SignedInAsync(null, Roles.StaffLicensing);
        var (site, first) = await SiteAsync(portal, await portal.AddOrganisationAsync(OrganisationKind.Customer));
        var bank = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        async Task<List<string>> WithAsync(int same)
        {
            using var other = new TestSite(portal);
            var request = other.Request((await portal.OrderAsync(bank))[0]);
            var components = FootprintComponent.All.ToDictionary(k => k, k => FootprintComponent.NormalizeAndHash(k, (int)k < same ? site.Hardware : other.Hardware));
            await other.SendAsync(request with { Nodes = [new NodeFootprint("another-name", Footprint.Create(components))] });
            return await ChecksAsync(team, request.RequestId);
        }

        (await WithAsync(5)).ShouldBeEmpty("the other one has no licence yet");
        await SetStatusAsync(portal, first, RequestStatus.Issued);
        (await WithAsync(2)).ShouldBeEmpty();
        (await WithAsync(3)).ShouldBe([$"hardwareElsewhere {site.InstallationId}"]);
        (await ChecksAsync(team, first)).ShouldBeEmpty("the same installation is no other one");
    }

    [Fact]
    public async Task LPT_U_026_More_than_two_moves_in_a_year_are_shown()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        using var team = await portal.SignedInAsync(null, Roles.StaffLicensing);
        var (site, _) = await SiteAsync(portal, await portal.AddOrganisationAsync(OrganisationKind.Customer));
        async Task<(Guid Id, List<string> Checks)> MoveAsync()
        {
            portal.Time.Advance(TimeSpan.FromDays(100));
            var request = site.Request(null, RequestKind.Rehost);
            await site.SendAsync(request);
            return (request.RequestId, await ChecksAsync(await portal.SignedInAsync(null, Roles.StaffLicensing), request.RequestId));
        }

        for (var i = 0; i < 2; i++)
        {
            var (id, checks) = await MoveAsync();
            checks.ShouldBeEmpty();
            await SetStatusAsync(portal, id, RequestStatus.Issued);
        }

        var third = await MoveAsync();
        third.Checks.ShouldBe(["manyRehosts 3"]);
        await SetStatusAsync(portal, third.Id, RequestStatus.Rejected);
        portal.Time.Advance(TimeSpan.FromDays(100));
        (await MoveAsync()).Checks.ShouldBeEmpty("the first is more than a year ago and the third was rejected");
    }

    [Fact]
    public async Task LPT_U_031_A_request_goes_through_the_review_and_every_step_is_in_the_audit()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        var bank = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        using var team = await portal.SignedInAsync(null, Roles.StaffLicensing);
        var (site, id) = await SiteAsync(portal, bank);
        var lines = await LinesAsync(team, id);
        (await team.RefusalAsync(HttpMethod.Post, $"requests/{id}/approve", new { revision = 0, lines })).ShouldBe((HttpStatusCode.Conflict, "portal.conflict"), "nobody took it yet");
        (await team.StatusAsync(HttpMethod.Post, $"requests/{id}/assign", new { revision = 0 })).ShouldBe(HttpStatusCode.NoContent);
        (await site.AnswerAsync(id)).GetProperty("status").GetString().ShouldBe("inReview");
        (await team.StatusAsync(HttpMethod.Post, $"requests/{id}/approve", new { revision = 1, lines })).ShouldBe(HttpStatusCode.NoContent);
        (await site.AnswerAsync(id)).GetProperty("status").GetString().ShouldBe("approved");
        foreach (var step in new[] { "assign", "approve", "reject", "correction" })
        {
            (await team.RefusalAsync(HttpMethod.Post, $"requests/{id}/{step}", new { revision = 2, lines, message = "x" }.For(step))).ShouldBe((HttpStatusCode.Conflict, "portal.conflict"), step);
        }

        (await portal.AuditAsync(id)).ShouldBe(["request.received", "request.assigned", "request.approved"]);

        foreach (var (step, status) in new[] { ("reject", "rejected"), ("correction", "needsCorrection") })
        {
            var request = site.Request(null, RequestKind.Renewal);
            await site.SendAsync(request);
            await team.StatusAsync(HttpMethod.Post, $"requests/{request.RequestId}/assign", new { revision = 0 });
            (await team.StatusAsync(HttpMethod.Post, $"requests/{request.RequestId}/{step}", new { revision = 1, message = " " })).ShouldBe(HttpStatusCode.BadRequest);
            (await team.StatusAsync(HttpMethod.Post, $"requests/{request.RequestId}/{step}", new { revision = 1, message = "Which hall?" })).ShouldBe(HttpStatusCode.NoContent);
            var answer = await site.AnswerAsync(request.RequestId);
            (answer.GetProperty("status").GetString(), answer.GetProperty("message").GetString()).ShouldBe((status, "Which hall?"));
        }
    }

    [Fact]
    public async Task LPT_U_032_Of_two_people_at_the_same_moment_one_decides()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        var (site, id) = await SiteAsync(portal, await portal.AddOrganisationAsync(OrganisationKind.Customer));
        var people = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => portal.SignedInAsync(null, Roles.StaffLicensing)));
        var taken = await Task.WhenAll(people.Select(p => p.StatusAsync(HttpMethod.Post, $"requests/{id}/assign", new { revision = 0 })));
        taken.Order().ShouldBe([HttpStatusCode.NoContent, .. Enumerable.Repeat(HttpStatusCode.Conflict, 5)]);

        var lines = await LinesAsync(people[0], id);
        var decided = await Task.WhenAll(people.Select((p, i) => i % 2 == 0
            ? p.StatusAsync(HttpMethod.Post, $"requests/{id}/approve", new { revision = 1, lines })
            : p.StatusAsync(HttpMethod.Post, $"requests/{id}/reject", new { revision = 1, message = "No" })));
        decided.Count(s => s == HttpStatusCode.NoContent).ShouldBe(1);
        (await portal.AuditAsync(id)).Count.ShouldBe(3);
        (await site.AnswerAsync(id)).GetProperty("status").GetString().ShouldBeOneOf("approved", "rejected");
    }

    [Fact]
    public async Task LPT_U_033_Nobody_approves_an_order_or_a_file_that_they_had_a_hand_in()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        var bank = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        await portal.WithDbAsync(db =>
        {
            db.Products.Add(new Product { Code = "WP-PRO", Name = "Professional", Kind = ItemKind.Edition, Value = "professional", Amount = 1 });
            return db.SaveChangesAsync(PortalHarness.Ct);
        });
        using var wrote = await portal.SignedInAsync(null, Roles.StaffSales, Roles.StaffLicensing);
        using var replaced = await portal.SignedInAsync(null, Roles.StaffSales, Roles.StaffLicensing);
        using var other = await portal.SignedInAsync(null, Roles.StaffSales, Roles.StaffLicensing);
        var order = await wrote.JsonAsync(HttpMethod.Post, "orders", new { number = "SO-1", customer = bank.Reference, model = "perpetual", until = "2030-01-01", lines = new[] { new { product = "WP-PRO", quantity = 1 } } });
        var code = (await replaced.JsonAsync(HttpMethod.Post, $"orders/{order.GetProperty("id")}/sites/1/code")).GetProperty("code").GetString();
        using var site = new TestSite(portal);
        var request = site.Request(code);
        await site.SendAsync(request);
        var id = request.RequestId;
        await wrote.StatusAsync(HttpMethod.Post, $"requests/{id}/assign", new { revision = 0 });
        var lines = await LinesAsync(wrote, id);
        (await wrote.RefusalAsync(HttpMethod.Post, $"requests/{id}/approve", new { revision = 1, lines })).ShouldBe((HttpStatusCode.Conflict, "portal.request.own_order"));
        (await replaced.RefusalAsync(HttpMethod.Post, $"requests/{id}/approve", new { revision = 1, lines })).ShouldBe((HttpStatusCode.Conflict, "portal.request.own_order"));

        // Whoever brought the file is not the one who approves it.
        var uploader = await portal.AddUserAsync(null, Roles.StaffLicensing);
        await portal.WithDbAsync(db => db.Requests.ExecuteUpdateAsync(r => r.SetProperty(x => x.UploadedBy, uploader.Id), PortalHarness.Ct));
        using var brought = await portal.SignedInAsync(uploader);
        (await brought.RefusalAsync(HttpMethod.Post, $"requests/{id}/approve", new { revision = 1, lines })).ShouldBe((HttpStatusCode.Conflict, "portal.request.own_order"));
        (await other.StatusAsync(HttpMethod.Post, $"requests/{id}/approve", new { revision = 1, lines })).ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task LPT_U_034_A_large_licence_needs_two_people_who_choose_the_same()
    {
        await using var portal = await PortalHarness.StartAsync(database, new() { ["Portal:SecondApprovalAbove"] = "599" });
        var bank = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        var (site, id) = await SiteAsync(portal, bank);
        using var one = await portal.SignedInAsync(null, Roles.StaffLicensing);
        using var two = await portal.SignedInAsync(null, Roles.StaffLicensing);
        await one.StatusAsync(HttpMethod.Post, $"requests/{id}/assign", new { revision = 0 });
        var all = await LinesAsync(one, id);
        async Task<string> ApproveAsync(Browser who, int revision, IEnumerable<Guid> lines)
        {
            (await who.StatusAsync(HttpMethod.Post, $"requests/{id}/approve", new { revision, lines })).ShouldBe(HttpStatusCode.NoContent);
            return (await site.AnswerAsync(id)).GetProperty("status").GetString()!;
        }

        // Professional has 500 units, and the order 100 more.
        (await ApproveAsync(one, 1, all)).ShouldBe("inReview");
        (await ApproveAsync(one, 2, all)).ShouldBe("inReview", "the same person twice is one person");
        (await two.RefusalAsync(HttpMethod.Post, $"requests/{id}/approve", new { revision = 2, lines = all })).ShouldBe((HttpStatusCode.Conflict, "portal.conflict"), "a revision that is over");
        (await portal.WithDbAsync(db => db.Installations.SingleAsync(PortalHarness.Ct))).DuplicateSince.ShouldBeNull();
        (await ApproveAsync(two, 3, all)).ShouldBe("approved");

        // Other lines that are large too start again.
        await portal.WithDbAsync(db => db.LicenceDrafts.ExecuteDeleteAsync(PortalHarness.Ct));
        await SetStatusAsync(portal, id, RequestStatus.InReview);
        await portal.WithDbAsync(db => db.Requests.ExecuteUpdateAsync(r => r.SetProperty(x => x.FirstApprovedBy, (Guid?)null), PortalHarness.Ct));
        (await ApproveAsync(one, 4, all)).ShouldBe("inReview");
        var feature = await portal.WithDbAsync(db => db.OrderSites.SelectMany(s => s.Items).Where(i => i.Kind == ItemKind.Feature).Select(i => i.Id).SingleAsync(PortalHarness.Ct));
        (await ApproveAsync(two, 5, all.Where(l => l != feature))).ShouldBe("inReview");
        (await ApproveAsync(one, 6, all.Where(l => l != feature))).ShouldBe("approved");
        (await portal.WithDbAsync(db => db.RequestLines.CountAsync(PortalHarness.Ct))).ShouldBe(2);

        // A small one needs one.
        var (small, smallId) = await SiteAsync(portal, bank);
        await one.StatusAsync(HttpMethod.Post, $"requests/{smallId}/assign", new { revision = 0 });
        var units = await portal.WithDbAsync(db => db.OrderSites.Where(s => s.InstallationId == small.InstallationId).SelectMany(s => s.Items).Where(i => i.Kind == ItemKind.Edition).Select(i => i.Id).ToListAsync(PortalHarness.Ct));
        (await one.StatusAsync(HttpMethod.Post, $"requests/{smallId}/approve", new { revision = 1, lines = units })).ShouldBe(HttpStatusCode.NoContent);
        (await small.AnswerAsync(smallId)).GetProperty("status").GetString().ShouldBe("approved");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LPT_U_098_A_first_approval_counts_only_while_that_person_may_review(bool disabled)
    {
        await using var portal = await PortalHarness.StartAsync(database, new() { ["Portal:SecondApprovalAbove"] = "0" });
        var (site, id) = await SiteAsync(portal, await portal.AddOrganisationAsync(OrganisationKind.Customer));
        var gone = await portal.AddUserAsync(null, Roles.StaffLicensing, Roles.StaffViewer);
        using var first = await portal.SignedInAsync(gone);
        using var two = await portal.SignedInAsync(null, Roles.StaffLicensing);
        using var three = await portal.SignedInAsync(null, Roles.StaffLicensing);
        await first.StatusAsync(HttpMethod.Post, $"requests/{id}/assign", new { revision = 0 });
        var lines = await LinesAsync(first, id);
        async Task<string> ApproveAsync(Browser who, int revision)
        {
            (await who.StatusAsync(HttpMethod.Post, $"requests/{id}/approve", new { revision, lines })).ShouldBe(HttpStatusCode.NoContent);
            return (await site.AnswerAsync(id)).GetProperty("status").GetString()!;
        }

        (await ApproveAsync(first, 1)).ShouldBe("inReview");
        await portal.WithDbAsync(db => disabled
            ? db.Users.Where(u => u.Id == gone.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.DisabledAt, portal.Time.GetUtcNow()), PortalHarness.Ct)
            : db.UserRoles.Where(r => r.UserId == gone.Id && r.Role == Roles.StaffLicensing).ExecuteDeleteAsync(PortalHarness.Ct));
        (await ApproveAsync(two, 2)).ShouldBe("inReview", "the next one is the first again");
        (await ApproveAsync(three, 3)).ShouldBe("approved");
    }

    [Fact]
    public async Task LPT_U_035_Only_lines_that_the_installation_can_have_make_a_licence()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        var bank = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        using var team = await portal.SignedInAsync(null, Roles.StaffLicensing);
        var (site, id) = await SiteAsync(portal, bank);
        await SiteAsync(portal, bank);
        await SiteAsync(portal, await portal.AddOrganisationAsync(OrganisationKind.Customer));
        await AddOrderAsync(portal, bank, number: "free");
        await AddOrderAsync(portal, bank, number: "cancelled", cancelled: true);
        await AddOrderAsync(portal, await portal.AddOrganisationAsync(OrganisationKind.Customer), number: "of another customer");
        await team.StatusAsync(HttpMethod.Post, $"requests/{id}/assign", new { revision = 0 });
        var offered = (await team.JsonAsync(HttpMethod.Get, $"requests/{id}/review")).GetProperty("team").GetProperty("lines").EnumerateArray().ToList();
        offered.Count.ShouldBe(6, "its own order and the free one");
        var own = await portal.WithDbAsync(db => db.OrderSites.Where(s => s.InstallationId == site.InstallationId).SelectMany(s => s.Items).Select(i => i.Id).ToListAsync(PortalHarness.Ct));
        var free = offered.Where(l => l.GetProperty("orderNumber").GetString() == "free").ToDictionary(l => l.GetProperty("item").GetProperty("kind").GetString()!, l => l.GetProperty("id").GetGuid());
        var others = await portal.WithDbAsync(db => db.OrderSites.SelectMany(s => s.Items).Where(i => i.Kind == ItemKind.DeviceUnits && !own.Contains(i.Id) && i.Id != free["deviceUnits"]).Select(i => i.Id).ToListAsync(PortalHarness.Ct));
        others.Count.ShouldBe(4);
        foreach (var lines in new List<Guid>[] { [], [.. own, own[0]], [.. own, Guid.NewGuid()], [free["deviceUnits"]], [.. own, free["edition"]], [.. own, others[0]], [.. own, others[1]], [.. own, others[2]], [.. own, others[3]] })
        {
            (await team.RefusalAsync(HttpMethod.Post, $"requests/{id}/approve", new { revision = 1, lines })).ShouldBe((HttpStatusCode.BadRequest, "portal.request.lines_invalid"));
        }

        // More units from the free order: its part belongs to this installation from now on.
        (await team.StatusAsync(HttpMethod.Post, $"requests/{id}/approve", new { revision = 1, lines = (Guid[])[.. own, free["deviceUnits"]] })).ShouldBe(HttpStatusCode.NoContent);
        (await portal.WithDbAsync(db => db.OrderSites.CountAsync(s => s.InstallationId == site.InstallationId, PortalHarness.Ct))).ShouldBe(2);
        var team2 = (await team.JsonAsync(HttpMethod.Get, $"requests/{id}/review")).GetProperty("team");
        team2.GetProperty("content").GetProperty("quotas").GetProperty("deviceUnits").GetInt32().ShouldBe(700);
        team2.GetProperty("lines").EnumerateArray().Count(l => l.GetProperty("chosen").GetBoolean()).ShouldBe(4);
    }

    [Fact]
    public async Task LPT_U_036_Customers_see_the_thread_but_no_note_of_the_team()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        var bank = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        var (_, id) = await SiteAsync(portal, bank);
        var (_, foreign) = await SiteAsync(portal, await portal.AddOrganisationAsync(OrganisationKind.Customer));
        using var team = await portal.SignedInAsync(null, Roles.StaffLicensing);
        using var viewer = await portal.SignedInAsync(null, Roles.StaffViewer);
        using var customer = await portal.SignedInAsync(bank, Roles.CustomerUser);
        using var partner = await portal.SignedInAsync(await portal.AddOrganisationAsync(OrganisationKind.Partner, customers: bank), Roles.PartnerUser);
        async Task<HttpStatusCode> SayAsync(Browser who, string text, bool @internal = false, Guid? about = null)
        {
            portal.Time.Advance(TimeSpan.FromSeconds(1));
            return await who.StatusAsync(HttpMethod.Post, $"requests/{about ?? id}/comments", new { text, @internal });
        }

        (await SayAsync(team, "Careful with this one", @internal: true)).ShouldBe(HttpStatusCode.NoContent);
        (await SayAsync(team, "Which hall?")).ShouldBe(HttpStatusCode.NoContent);
        (await SayAsync(partner, "The large one")).ShouldBe(HttpStatusCode.NoContent);
        (await SayAsync(customer, "x", @internal: true)).ShouldBe(HttpStatusCode.BadRequest);
        (await SayAsync(customer, "a\0b")).ShouldBe(HttpStatusCode.BadRequest);
        (await SayAsync(viewer, "x")).ShouldBe(HttpStatusCode.Forbidden);
        (await SayAsync(customer, "x", about: foreign)).ShouldBe(HttpStatusCode.NotFound);

        foreach (var reader in new[] { customer, partner })
        {
            var seen = await reader.JsonAsync(HttpMethod.Get, $"requests/{id}/review");
            seen.GetProperty("team").ValueKind.ShouldBe(JsonValueKind.Null);
            seen.GetProperty("comments").EnumerateArray().Select(c => $"{c.GetProperty("author").GetString()}|{c.GetProperty("fromTeam")}|{c.GetProperty("text")}").ShouldBe(["|True|Which hall?", "Somebody|False|The large one"]);
            (await reader.StatusAsync(HttpMethod.Get, $"requests/{foreign}/review")).ShouldBe(HttpStatusCode.NotFound);
            (await reader.JsonAsync(HttpMethod.Get, "requests")).EnumerateArray().Select(r => r.GetProperty("id").GetGuid()).ShouldBe([id]);
            (await reader.StatusAsync(HttpMethod.Post, $"requests/{id}/assign", new { revision = 0 })).ShouldBe(HttpStatusCode.Forbidden);
            var sites = await reader.JsonAsync(HttpMethod.Get, "installations");
            (sites.GetArrayLength(), sites[0].GetProperty("openFlags").ValueKind).ShouldBe((1, JsonValueKind.Null));
        }

        (await team.JsonAsync(HttpMethod.Get, $"requests/{id}/review")).GetProperty("comments").GetArrayLength().ShouldBe(3);
        (await viewer.JsonAsync(HttpMethod.Get, "installations")).GetArrayLength().ShouldBe(2);
        var codes = await portal.WithDbAsync(db => db.Requests.Select(r => r.Document).ToListAsync(PortalHarness.Ct));
        (await team.JsonAsync(HttpMethod.Get, $"requests/{id}/review")).GetRawText().ShouldNotContain(SiteDocuments.Request(codes[0]).ActivationCode!);
    }

    [Fact]
    public async Task LPT_U_095_A_new_key_counts_only_after_everybody_who_approves_confirmed_it()
    {
        await using var portal = await PortalHarness.StartAsync(database, new() { ["Portal:SecondApprovalAbove"] = "0" });
        var (site, first) = await SiteAsync(portal, await portal.AddOrganisationAsync(OrganisationKind.Customer));
        await portal.IssueAsync(site, first, "L-1");
        using var again = new TestSite(portal) { InstallationId = site.InstallationId };
        var request = again.Request(null, RequestKind.Rehost);
        await again.SendAsync(request);
        using var one = await portal.SignedInAsync(null, Roles.StaffLicensing);
        using var two = await portal.SignedInAsync(null, Roles.StaffLicensing);
        var id = request.RequestId;
        await one.StatusAsync(HttpMethod.Post, $"requests/{id}/assign", new { revision = 0 });
        var lines = await LinesAsync(one, id);
        (await one.RefusalAsync(HttpMethod.Post, $"requests/{id}/approve", new { revision = 1, lines })).ShouldBe((HttpStatusCode.Conflict, "portal.request.key_not_confirmed"));
        (await one.StatusAsync(HttpMethod.Post, $"requests/{id}/approve", new { revision = 1, lines, registerNewKey = true })).ShouldBe(HttpStatusCode.NoContent);
        (await site.CheckedInAsync("L-1")).ShouldBe("ok", "one of two is not enough");
        (await two.RefusalAsync(HttpMethod.Post, $"requests/{id}/approve", new { revision = 2, lines })).ShouldBe((HttpStatusCode.Conflict, "portal.request.key_not_confirmed"));
        (await two.StatusAsync(HttpMethod.Post, $"requests/{id}/approve", new { revision = 2, lines, registerNewKey = true })).ShouldBe(HttpStatusCode.NoContent);

        portal.Time.Advance(TimeSpan.FromMinutes(1));
        (await again.CheckedInAsync("L-1")).ShouldBe("ok");
        (await site.CheckedInAsync("L-1")).ShouldBe("portal.checkIn.refused");
        (await one.JsonAsync(HttpMethod.Get, "flags")).EnumerateArray().Select(f => f.GetProperty("kind").GetString()).ShouldBe(["checkInWithOtherKey"]);
        (await portal.AuditAsync(id)).ShouldBe(["request.received", "request.assigned", "request.approved", "installation.keyRegistered", "request.approved"], ignoreOrder: true);

        // The confirmation is for a change: with the registered key there is none.
        var renewal = again.Request(null, RequestKind.Renewal);
        await again.SendAsync(renewal);
        await one.StatusAsync(HttpMethod.Post, $"requests/{renewal.RequestId}/assign", new { revision = 0 });
        (await one.RefusalAsync(HttpMethod.Post, $"requests/{renewal.RequestId}/approve", new { revision = 1, lines, registerNewKey = true })).ShouldBe((HttpStatusCode.Conflict, "portal.request.key_not_confirmed"));
    }

    [Fact]
    public async Task LPT_U_096_A_person_closes_a_flag_and_decides_whether_a_site_runs_twice()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        var (site, request) = await SiteAsync(portal, await portal.AddOrganisationAsync(OrganisationKind.Customer));
        await portal.IssueAsync(site, request, "L-1");
        using var copy = new TestSite(portal) { InstallationId = site.InstallationId };
        await copy.CheckedInAsync("L-1");
        using var team = await portal.SignedInAsync(null, Roles.StaffLicensing);
        using var viewer = await portal.SignedInAsync(null, Roles.StaffViewer);
        var flag = (await team.JsonAsync(HttpMethod.Get, "flags"))[0];
        (flag.GetProperty("kind").GetString(), flag.GetProperty("reason").GetProperty("licenceId").GetString()).ShouldBe(("checkInWithOtherKey", "L-1"));
        var close = $"flags/{flag.GetProperty("id")}/close";
        (await viewer.StatusAsync(HttpMethod.Post, close, new { remark = "x" })).ShouldBe(HttpStatusCode.Forbidden);
        (await team.StatusAsync(HttpMethod.Post, close, new { remark = "" })).ShouldBe(HttpStatusCode.BadRequest);
        (await team.StatusAsync(HttpMethod.Post, close, new { remark = "A test machine" })).ShouldBe(HttpStatusCode.NoContent);
        (await team.StatusAsync(HttpMethod.Post, close, new { remark = "Again" })).ShouldBe(HttpStatusCode.Conflict);
        (await team.StatusAsync(HttpMethod.Post, $"flags/{Guid.NewGuid()}/close", new { remark = "x" })).ShouldBe(HttpStatusCode.NotFound);
        (await team.JsonAsync(HttpMethod.Get, "flags")).GetArrayLength().ShouldBe(0);
        (await portal.WithDbAsync(db => db.Flags.SingleAsync(PortalHarness.Ct))).Remark.ShouldBe("A test machine");

        foreach (var duplicate in new[] { true, false })
        {
            (await team.StatusAsync(HttpMethod.Put, $"installations/{site.InstallationId}/duplicate", new { duplicate, remark = "Seen on site" })).ShouldBe(HttpStatusCode.NoContent);
            portal.Time.Advance(TimeSpan.FromMinutes(1));
            (await site.CheckInAsync(site.Sign(site.CheckIn("L-1")))).Answer.GetProperty("duplicate").GetBoolean().ShouldBe(duplicate);
        }

        (await team.StatusAsync(HttpMethod.Put, "installations/nobody/duplicate", new { duplicate = true, remark = "x" })).ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task LPT_U_097_The_queue_is_in_the_order_of_arrival_in_pages_and_by_status()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        var bank = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        var ids = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            ids.Add((await SiteAsync(portal, bank)).Request);
            portal.Time.Advance(TimeSpan.FromMinutes(1));
        }

        using var team = await portal.SignedInAsync(null, Roles.StaffLicensing);
        async Task<List<Guid>> ReadAsync(string query) => [.. (await team.JsonAsync(HttpMethod.Get, "requests" + query)).EnumerateArray().Select(r => r.GetProperty("id").GetGuid())];
        (await ReadAsync("")).ShouldBe(ids);
        (await ReadAsync($"?after={ids[0]}")).ShouldBe(ids[1..]);
        (await ReadAsync($"?after={ids[2]}")).ShouldBeEmpty();

        // Whoever sent them reads the newest first.
        (await ReadAsync("?newest=true")).ShouldBe(Enumerable.Reverse(ids));
        (await ReadAsync($"?newest=true&after={ids[2]}")).ShouldBe([ids[1], ids[0]]);
        (await ReadAsync($"?newest=true&after={ids[0]}")).ShouldBeEmpty();
        await team.StatusAsync(HttpMethod.Post, $"requests/{ids[1]}/assign", new { revision = 0 });
        (await ReadAsync("?status=inReview")).ShouldBe([ids[1]]);
        (await ReadAsync($"?status=submitted&after={ids[0]}")).ShouldBe([ids[2]]);
        (await team.StatusAsync(HttpMethod.Get, "requests?status=1")).ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task LPT_U_120_The_queue_shows_what_waits_who_took_it_and_until_when_and_only_to_the_team()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        var bank = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        var (site, first) = await SiteAsync(portal, bank);
        var received = portal.Time.GetUtcNow();
        portal.Time.Advance(TimeSpan.FromMinutes(1));
        var second = (await SiteAsync(portal, bank)).Request;
        portal.Time.Advance(TimeSpan.FromMinutes(1));
        var third = (await SiteAsync(portal, bank)).Request;
        await SetStatusAsync(portal, third, RequestStatus.Rejected);

        using var team = await portal.SignedInAsync(null, Roles.StaffLicensing);
        using var colleague = await portal.SignedInAsync(null, Roles.StaffLicensing);
        async Task<List<Guid>> ReadAsync(Browser who, string query) => [.. (await who.JsonAsync(HttpMethod.Get, "requests" + query)).EnumerateArray().Select(r => r.GetProperty("id").GetGuid())];
        (await ReadAsync(team, "?open=true")).ShouldBe([first, second]);
        (await ReadAsync(team, "?mine=true")).ShouldBeEmpty();
        (await team.StatusAsync(HttpMethod.Post, $"requests/{first}/assign", new { revision = 0 })).ShouldBe(HttpStatusCode.NoContent);
        (await ReadAsync(team, "?mine=true")).ShouldBe([first]);
        (await ReadAsync(colleague, "?mine=true")).ShouldBeEmpty();

        var rows = (await colleague.JsonAsync(HttpMethod.Get, "requests")).EnumerateArray().Select(r => r.GetProperty("work")).ToList();
        rows[0].GetProperty("assignedTo").GetString().ShouldNotBeNullOrEmpty();
        rows[0].GetProperty("firstApproval").GetBoolean().ShouldBeFalse();
        rows[0].GetProperty("dueAt").GetDateTimeOffset().ShouldBe(received.AddHours(48), TimeSpan.FromMilliseconds(1));
        rows[1].GetProperty("assignedTo").ValueKind.ShouldBe(JsonValueKind.Null);
        rows[2].GetProperty("dueAt").ValueKind.ShouldBe(JsonValueKind.Null, "it is decided");

        using var customer = await portal.SignedInAsync(bank, Roles.CustomerAdmin);
        (await customer.JsonAsync(HttpMethod.Get, "requests")).EnumerateArray().ShouldAllBe(r => r.GetProperty("work").ValueKind == JsonValueKind.Null);
        (await customer.JsonAsync(HttpMethod.Get, $"requests/{first}/review")).GetProperty("request").GetProperty("work").ValueKind.ShouldBe(JsonValueKind.Null);

        // The part of the order whose code the site used, next to one that is free.
        await AddOrderAsync(portal, bank);
        var lines = (await team.JsonAsync(HttpMethod.Get, $"requests/{first}/review")).GetProperty("team").GetProperty("lines").EnumerateArray().ToList();
        lines.Count(l => l.GetProperty("taken").GetBoolean()).ShouldBe(lines.Count / 2);
        site.Dispose();
    }

    internal static OrderItem Item(ItemKind kind, string? value, int quantity = 1) => new() { Id = Guid.CreateVersion7(), Line = 1, ProductCode = "X", Kind = kind, Value = value, Quantity = quantity };

    /// <summary>Professional, 100 more units and an integration, for one site. Entered by nobody who reviews.</summary>
    internal static async Task<string> AddOrderAsync(
        PortalHarness portal, Organisation customer, string[]? countries = null, string? number = null, bool cancelled = false,
        LicenceModelKind model = LicenceModelKind.Perpetual, DateOnly? until = null, Organisation? partner = null)
    {
        var code = ActivationCode.Create();
        await portal.WithDbAsync(db =>
        {
            db.Orders.Add(new Order
            {
                Id = Guid.CreateVersion7(),
                Number = number ?? Guid.NewGuid().ToString("N"),
                CustomerId = customer.Id,
                PartnerId = partner?.Id,
                Model = model,
                Until = until ?? new DateOnly(2030, 1, 1),
                CreatedAt = portal.Time.GetUtcNow(),
                CancelledAt = cancelled ? portal.Time.GetUtcNow() : null,
                Countries = [.. countries ?? []],
                Sites =
                [
                    new OrderSite
                    {
                        Id = Guid.CreateVersion7(), Number = 1, CodeHash = ActivationCode.Hash(ActivationCode.Normalize(code)!), CodeEnding = code[^5..],
                        Items = [Item(ItemKind.Edition, "professional"), Item(ItemKind.DeviceUnits, null, 100), Item(ItemKind.Feature, "int.salto")],
                    },
                ],
            });
            return db.SaveChangesAsync(PortalHarness.Ct);
        });
        return code;
    }

    internal static async Task<(TestSite Site, Guid Request)> SiteAsync(PortalHarness portal, Organisation customer, string[]? countries = null)
    {
        var site = new TestSite(portal);
        var request = site.Request(await AddOrderAsync(portal, customer, countries));
        (await site.SendAsync(request)).Status.ShouldBe(HttpStatusCode.OK);
        return (site, request.RequestId);
    }

    internal static async Task<List<Guid>> LinesAsync(Browser team, Guid request) =>
        [.. (await team.JsonAsync(HttpMethod.Get, $"requests/{request}/review")).GetProperty("team").GetProperty("lines").EnumerateArray().Select(l => l.GetProperty("id").GetGuid())];

    private static async Task<List<string>> ChecksAsync(Browser team, Guid request) =>
        [.. (await team.JsonAsync(HttpMethod.Get, $"requests/{request}/review")).GetProperty("team").GetProperty("checks").EnumerateArray()
            .Select(c => $"{c.GetProperty("kind").GetString()} {string.Join(',', c.GetProperty("values").EnumerateArray().Select(v => v.GetString()))}")];

    private static Task<int> SetStatusAsync(PortalHarness portal, Guid request, RequestStatus status) =>
        portal.WithDbAsync(db => db.Requests.Where(r => r.Id == request).ExecuteUpdateAsync(r => r.SetProperty(x => x.Status, status), PortalHarness.Ct));
}

file static class Bodies
{
    /// <summary>The body with only the fields that the step knows: the portal refuses any other.</summary>
    public static object For<T>(this T body, string step)
        where T : notnull
    {
        var json = JsonSerializer.SerializeToElement(body);
        var fields = step switch { "assign" => new[] { "revision" }, "approve" => ["revision", "lines"], _ => ["revision", "message"] };
        return fields.ToDictionary(f => f, f => json.GetProperty(f));
    }
}
