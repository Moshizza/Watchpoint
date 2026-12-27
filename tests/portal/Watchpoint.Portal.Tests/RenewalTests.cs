using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Shouldly;
using Watchpoint.Licensing.Format;
using Watchpoint.Portal.Accounts;
using Watchpoint.Portal.Renewals;
using Watchpoint.Portal.Requests;
using Watchpoint.Portal.Storage;
using Xunit;
using static Watchpoint.Portal.Tests.IssuingTests;
using static Watchpoint.Portal.Tests.ReviewTests;

namespace Watchpoint.Portal.Tests;

/// <summary>Reminders, renewals without a new request, and the figures for the staff (spec LPT §9.2).</summary>
public sealed class RenewalTests(PortalDatabase database)
{
    [Fact]
    public async Task LPT_U_068_Administrators_are_reminded_once_90_30_and_7_days_before_the_end()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        portal.Time.Advance(new DateTimeOffset(portal.Time.GetUtcNow().UtcDateTime.Date.AddDays(1).AddHours(12), TimeSpan.Zero) - portal.Time.GetUtcNow());
        var today = DateOnly.FromDateTime(portal.Time.GetUtcNow().UtcDateTime);
        var bank = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        var museum = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        var integrator = await portal.AddOrganisationAsync(OrganisationKind.Partner, customers: [bank, museum]);
        var (administrator, partner) = (await portal.AddUserAsync(bank, Roles.CustomerAdmin), await portal.AddUserAsync(integrator, Roles.PartnerAdmin));
        await portal.WithDbAsync(db => db.Users.Where(u => u.Id == partner.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Language, "fr"), PortalHarness.Ct));

        // Nobody else hears of it: no simple user, nobody of another customer, nobody who is disabled or wants no such e-mail.
        await portal.AddUserAsync(bank, Roles.CustomerUser);
        await portal.AddUserAsync(await portal.AddOrganisationAsync(OrganisationKind.Customer), Roles.CustomerAdmin);
        var (left, quiet) = (await portal.AddUserAsync(bank, Roles.CustomerAdmin), await portal.AddUserAsync(bank, Roles.CustomerAdmin));
        await portal.WithDbAsync(db => db.Users.Where(u => u.Id == left.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.DisabledAt, DateTimeOffset.UnixEpoch), PortalHarness.Ct));
        await portal.WithDbAsync(db => db.Users.Where(u => u.Id == quiet.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.RenewalMails, false), PortalHarness.Ct));

        await SiteAsync(bank, "L-1", 91);
        await SiteAsync(museum, "L-2", 91, LicenceModelKind.Subscription);
        await SiteAsync(bank, "L-3", 20, LicenceModelKind.Trial);
        var (renewed, request) = await SiteAsync(bank, "L-4", 20);
        await portal.IssueAsync(renewed, request, "L-4", 2, today.AddDays(800));
        await SiteAsync(bank, "L-5", 20);
        await portal.WithDbAsync(db => db.Licences.Where(l => l.LicenceId == "L-5").ExecuteUpdateAsync(l => l.SetProperty(x => x.RevokedAt, DateTimeOffset.UnixEpoch), PortalHarness.Ct));
        (await RemindAsync()).ShouldBeEmpty();

        portal.Time.Advance(TimeSpan.FromDays(1));
        var mails = await RemindAsync();
        mails.Select(m => m.To).ShouldBe([administrator.Email, partner.Email], ignoreOrder: true);
        var (toCustomer, toPartner) = (mails.Single(m => m.To == administrator.Email), mails.Single(m => m.To == partner.Email));
        toCustomer.Subject.ShouldBe("Watchpoint licences end soon");
        toCustomer.Body.ShouldContain($"- {today.AddDays(91):yyyy-MM-dd}: Head office ({bank.Name})\n\n");
        toCustomer.Body.ShouldNotContain(museum.Name);
        toCustomer.Body.ShouldContain(PortalHarness.Address + "/");
        toPartner.Subject.ShouldBe("Des licences Watchpoint arrivent à échéance");
        toPartner.Body.ShouldContain(bank.Name);
        toPartner.Body.ShouldContain(museum.Name);
        (await RemindAsync()).ShouldBeEmpty("each step only once");

        // While the mail server is away nothing counts as sent.
        portal.Mails.Away = true;
        portal.Time.Advance(TimeSpan.FromDays(60));
        (await RemindAsync()).ShouldBeEmpty();
        portal.Mails.Away = false;
        (await RemindAsync()).Count.ShouldBe(2);
        portal.Time.Advance(TimeSpan.FromDays(23));
        (await RemindAsync()).Count.ShouldBe(2);
        portal.Time.Advance(TimeSpan.FromDays(7));
        (await RemindAsync()).ShouldBeEmpty("the last day still has the reminder of 7 days");
        portal.Time.Advance(TimeSpan.FromDays(1));
        (await RemindAsync()).ShouldBeEmpty();
        (await portal.WithDbAsync(db => db.Reminders.Where(r => r.UserId == administrator.Id).Select(r => r.Days).Order().ToListAsync(PortalHarness.Ct))).ShouldBe([7, 30, 90]);

        async Task<(TestSite Site, Guid Request)> SiteAsync(Organisation customer, string licence, int days, LicenceModelKind model = LicenceModelKind.Perpetual)
        {
            var known = await portal.KnownSiteAsync(customer);
            await portal.IssueAsync(known.Site, known.RequestId, licence, 1, today.AddDays(days), model);
            return known;
        }

        // The portal looks by itself every hour too, so what counts is what went out, not who sent it.
        async Task<List<Notifications.Mail>> RemindAsync()
        {
            await portal.Services.GetRequiredService<ReminderService>().SendAsync(PortalHarness.Ct);
            return [.. Enumerable.Range(0, portal.Mails.Count).Select(_ => portal.Mails.Take())];
        }
    }

    [Fact]
    public async Task LPT_U_068_The_portal_looks_by_itself_but_not_at_night()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        var midnight = new DateTimeOffset(portal.Time.GetUtcNow().UtcDateTime.Date, TimeSpan.Zero).AddDays(1);
        portal.Time.Advance(midnight - portal.Time.GetUtcNow());
        var bank = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        await portal.AddUserAsync(bank, Roles.CustomerAdmin);
        var (site, request) = await portal.KnownSiteAsync(bank);
        await portal.IssueAsync(site, request, "L-1", 1, DateOnly.FromDateTime(midnight.UtcDateTime).AddDays(30));
        var reminders = portal.Services.GetRequiredService<ReminderService>();
        portal.Time.Advance(TimeSpan.FromMinutes(359));
        (await reminders.SendAsync(PortalHarness.Ct)).ShouldBe(0);
        portal.Mails.Count.ShouldBe(0);

        // Each hour until the e-mail is there: the portal may be about to wait for the next one just now.
        Notifications.Mail? mail = null;
        for (var i = 0; i < 10 && mail is null; i++)
        {
            portal.Time.Advance(TimeSpan.FromHours(1));
            mail = portal.Mails.TryTake(TimeSpan.FromSeconds(2));
        }

        mail.ShouldNotBeNull().Subject.ShouldBe("Watchpoint licences end soon");
    }

    [Fact]
    public async Task LPT_U_068_Two_portals_send_a_reminder_once()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        portal.Time.Advance(new DateTimeOffset(portal.Time.GetUtcNow().UtcDateTime.Date.AddDays(1).AddHours(12), TimeSpan.Zero) - portal.Time.GetUtcNow());
        var bank = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        await portal.AddUserAsync(bank, Roles.CustomerAdmin);
        var answered = new TaskCompletionSource();
        portal.Mails.Slow = answered.Task;
        var (site, request) = await portal.KnownSiteAsync(bank);
        await portal.IssueAsync(site, request, "L-1", 1, DateOnly.FromDateTime(portal.Time.GetUtcNow().UtcDateTime).AddDays(30));

        // Both saw that nothing was sent yet; the second one waits until the first one is done.
        var reminders = portal.Services.GetRequiredService<ReminderService>();
        var both = Task.WhenAll(reminders.SendAsync(PortalHarness.Ct), reminders.SendAsync(PortalHarness.Ct));
        await using var source = NpgsqlDataSource.Create(portal.Owner);
        await using var waiting = source.CreateCommand(
            "SELECT count(*) FROM pg_sleep(0.05), pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock' AND query LIKE 'INSERT INTO portal.reminders%'");
        while ((long)(await waiting.ExecuteScalarAsync(PortalHarness.Ct))! == 0)
        {
            both.IsCompleted.ShouldBeFalse();
        }

        answered.SetResult();
        await both;
        portal.Mails.Count.ShouldBe(1);
    }

    [Fact]
    public async Task LPT_U_127_The_team_renews_a_licence_without_a_new_request()
    {
        await using var signer = await SignerHarness.StartAsync();
        await using var portal = await StartAsync(signer);
        using var team = await portal.SignedInAsync(null, Roles.StaffLicensing);
        var bank = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        var administrator = await portal.AddUserAsync(bank, Roles.CustomerAdmin);
        var (site, first) = await ReviewTests.SiteAsync(portal, bank);
        var address = $"installations/{site.InstallationId}/renewal";
        (await team.RefusalAsync(HttpMethod.Post, address)).ShouldBe((HttpStatusCode.Conflict, "portal.request.waiting"));
        await ApproveAsync(team, first);
        (await team.StatusAsync(HttpMethod.Post, "installations/unknown/renewal")).ShouldBe(HttpStatusCode.NotFound);

        var id = (await team.JsonAsync(HttpMethod.Post, address)).GetProperty("requestId").GetGuid();
        (await team.RefusalAsync(HttpMethod.Post, address)).ShouldBe((HttpStatusCode.Conflict, "portal.request.waiting"));
        var view = await team.JsonAsync(HttpMethod.Get, $"requests/{id}/review");
        (view.GetProperty("byTeam").GetBoolean(), view.GetProperty("uploaded").GetBoolean(), view.GetProperty("hasCode").GetBoolean(), view.GetProperty("text").GetString()).ShouldBe((true, false, false, null));
        (view.GetProperty("request").GetProperty("kind").GetString(), view.GetProperty("request").GetProperty("status").GetString()).ShouldBe(("renewal", "inReview"));

        // The renewal order: its lines take the place of the old ones, and the order leads to the site from then on.
        await AddOrderAsync(portal, bank, number: "SO-RENEWAL", until: new DateOnly(2032, 1, 1));
        view = await team.JsonAsync(HttpMethod.Get, $"requests/{id}/review");
        var lines = view.GetProperty("team").GetProperty("lines").EnumerateArray().Where(l => l.GetProperty("orderNumber").GetString() == "SO-RENEWAL").Select(l => l.GetProperty("id").GetGuid()).ToList();
        (await team.StatusAsync(HttpMethod.Post, $"requests/{id}/approve", new { revision = 0, lines, type = "hardwareBound" })).ShouldBe(HttpStatusCode.NoContent);

        var licence = signer.Product.Read((await site.AnswerAsync(id)).GetProperty("licence").GetString()!).Value.Payload;
        var before = signer.Product.Read((await site.AnswerAsync(first)).GetProperty("licence").GetString()!).Value.Payload;
        (licence.LicenceId, licence.Version, licence.Model.SupportUntil).ShouldBe((before.LicenceId, 2, new DateOnly(2032, 1, 1)));
        licence.Nodes.Single().Footprint.Components.ShouldBe(before.Nodes.Single().Footprint.Components, ignoreOrder: true);
        (await portal.AuditAsync(id)).ShouldBe(["request.renewalStarted", "request.approved", "licence.issued"]);
        var mail = portal.Mails.Take();
        (mail.To, mail.Subject).ShouldBe((administrator.Email, "A Watchpoint licence was renewed"));
        mail.Body.ShouldEndWith($"{PortalHarness.Address}/sites/{site.InstallationId}");
        var order = (await team.JsonAsync(HttpMethod.Get, "orders?search=SO-RENEWAL"))[0].GetProperty("sites")[0];
        order.GetProperty("installationId").GetString().ShouldBe(site.InstallationId);
        var stored = await portal.WithDbAsync(db => db.Licences.SingleAsync(l => l.RequestId == id, PortalHarness.Ct));
        (stored.Edition, stored.Model, stored.Until).ShouldBe(("professional", LicenceModelKind.Perpetual, new DateOnly(2032, 1, 1)));

        // What was taken back is not renewed.
        (await team.StatusAsync(HttpMethod.Post, $"licences/{licence.LicenceId}/revoke", new { reason = "Not paid" })).ShouldBe(HttpStatusCode.NoContent);
        (await team.StatusAsync(HttpMethod.Post, address)).ShouldBe(HttpStatusCode.NotFound);

        // Only the present licence counts: with a new one after that, it goes on.
        var next = await SendAsync(site);
        (await team.StatusAsync(HttpMethod.Post, $"requests/{next}/assign", new { revision = 0 })).ShouldBe(HttpStatusCode.NoContent);
        (await team.StatusAsync(HttpMethod.Post, $"requests/{next}/approve", new { revision = 1, lines, type = "hardwareBound" })).ShouldBe(HttpStatusCode.NoContent);
        (await team.StatusAsync(HttpMethod.Post, address)).ShouldBe(HttpStatusCode.OK);

        using var sales = await portal.SignedInAsync(null, Roles.StaffSales);
        (await sales.StatusAsync(HttpMethod.Post, address)).ShouldBe(HttpStatusCode.Forbidden);
        site.Dispose();
    }

    [Fact]
    public async Task LPT_U_069_The_figures_count_the_licences_in_use_the_renewals_and_the_review()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        var start = portal.Time.GetUtcNow();
        portal.Time.Advance(new DateTimeOffset(start.Year, start.Month, 1, 8, 0, 0, TimeSpan.Zero).AddMonths(1) - start);
        var today = DateOnly.FromDateTime(portal.Time.GetUtcNow().UtcDateTime);
        var bank = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        var ids = new List<string>();
        var requests = new List<Guid>();
        foreach (var (licence, days, model, edition) in new[]
        {
            ("L-1", 7, LicenceModelKind.Perpetual, "professional"), ("L-2", 8, LicenceModelKind.Subscription, "enterprise"), ("L-3", 90, LicenceModelKind.Perpetual, "professional"),
            ("L-4", -1, LicenceModelKind.Subscription, "professional"), ("L-5", -1, LicenceModelKind.Perpetual, "professional"), ("L-6", 5, LicenceModelKind.Trial, "essential"),
        })
        {
            var (site, request) = await portal.KnownSiteAsync(bank);
            await portal.IssueAsync(site, request, licence, 1, today.AddDays(days), model, edition);
            ids.Add(site.InstallationId);
            requests.Add(request);
        }

        await portal.WithDbAsync(db => db.Installations.Where(i => i.Id == ids[0]).ExecuteUpdateAsync(i => i.SetProperty(x => x.WatchpointVersion, "1.5.0").SetProperty(x => x.Country, (string?)null), PortalHarness.Ct));
        await DecideAsync(requests[0], RequestStatus.Issued, 2);
        await DecideAsync(requests[1], RequestStatus.Rejected, 4);
        await DecideAsync(requests[2], RequestStatus.NeedsCorrection, 9);

        using var viewer = await portal.SignedInAsync(null, Roles.StaffViewer);
        var report = await viewer.JsonAsync(HttpMethod.Get, "reports");
        report.GetProperty("sites").GetInt32().ShouldBe(5, "a subscription that is over is not in use, a perpetual licence without support is");
        Shares("editions").ShouldBe(["professional 3", "enterprise 1", "essential 1"]);
        Shares("versions").ShouldBe(["1.4.0 4", "1.5.0 1"]);
        Shares("countries").ShouldBe(["MA 4", " 1"]);
        report.GetProperty("renewals").EnumerateArray().Select(r => (r.GetProperty("days").GetInt32(), r.GetProperty("sites").GetInt32())).ShouldBe([(7, 1), (30, 2), (90, 3)]);
        var months = report.GetProperty("months").EnumerateArray().ToList();
        months.Count.ShouldBe(12);
        (months[^1].GetProperty("month").GetString(), months[^1].GetProperty("received").GetInt32(), months[^1].GetProperty("approved").GetInt32(), months[^1].GetProperty("refused").GetInt32(), months[^1].GetProperty("medianHours").GetDouble())
            .ShouldBe(($"{today:yyyy-MM}-01", 6, 1, 2, 4));
        (months[0].GetProperty("received").GetInt32(), months[0].GetProperty("medianHours").ValueKind).ShouldBe((0, System.Text.Json.JsonValueKind.Null));

        var soon = (await viewer.JsonAsync(HttpMethod.Get, "reports/renewals")).EnumerateArray().ToList();
        soon.Select(r => r.GetProperty("licenceId").GetString()).ShouldBe(["L-1", "L-2", "L-3"]);
        soon.Select(r => r.GetProperty("waiting").GetBoolean()).ShouldBe([false, false, false]);
        (await viewer.JsonAsync(HttpMethod.Get, "reports/renewals?days=30")).GetArrayLength().ShouldBe(2);
        (await viewer.JsonAsync(HttpMethod.Get, $"reports/renewals?after={ids[1]}")).EnumerateArray().Select(r => r.GetProperty("licenceId").GetString()).ShouldBe(["L-3"]);
        (await viewer.StatusAsync(HttpMethod.Get, "reports/renewals?days=-1")).ShouldBe(HttpStatusCode.BadRequest);
        using var customer = await portal.SignedInAsync(bank, Roles.CustomerAdmin);
        (await customer.StatusAsync(HttpMethod.Get, "reports")).ShouldBe(HttpStatusCode.Forbidden);
        (await customer.StatusAsync(HttpMethod.Get, "reports/renewals")).ShouldBe(HttpStatusCode.Forbidden);

        IEnumerable<string> Shares(string name) => report.GetProperty(name).EnumerateArray().Select(s => $"{s.GetProperty("name").GetString()} {s.GetProperty("sites").GetInt32()}");
        Task<int> DecideAsync(Guid id, RequestStatus status, int hours) => portal.WithDbAsync(db => db.Requests.Where(r => r.Id == id)
            .ExecuteUpdateAsync(r => r.SetProperty(x => x.Status, status).SetProperty(x => x.DecidedAt, x => x.ReceivedAt.AddHours(hours)), PortalHarness.Ct));
    }

    [Fact]
    public async Task LPT_U_128_A_person_chooses_the_own_e_mails()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        var bank = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        var other = await portal.AddUserAsync(bank, Roles.CustomerAdmin);
        using var browser = await portal.SignedInAsync(bank, Roles.CustomerAdmin);
        (await SettingsAsync()).ShouldBe((true, true));
        (await browser.StatusAsync(HttpMethod.Put, "notifications", new { renewals = false, licences = true })).ShouldBe(HttpStatusCode.NoContent);
        (await SettingsAsync()).ShouldBe((false, true));
        (await browser.StatusAsync(HttpMethod.Put, "notifications", new { renewals = true, licences = false })).ShouldBe(HttpStatusCode.NoContent);
        (await SettingsAsync()).ShouldBe((true, false));
        (await portal.WithDbAsync(db => db.Users.Where(u => u.Id == other.Id).Select(u => u.RenewalMails && u.LicenceMails).SingleAsync(PortalHarness.Ct))).ShouldBeTrue();
        using var staff = await portal.SignedInAsync(null, Roles.StaffViewer);
        (await staff.StatusAsync(HttpMethod.Get, "notifications")).ShouldBe(HttpStatusCode.NotFound);

        async Task<(bool, bool)> SettingsAsync()
        {
            var settings = await browser.JsonAsync(HttpMethod.Get, "notifications");
            return (settings.GetProperty("renewals").GetBoolean(), settings.GetProperty("licences").GetBoolean());
        }
    }

    [Fact]
    public async Task LPT_U_129_Licences_of_an_older_portal_get_their_end_from_their_own_text()
    {
        await using var signer = await SignerHarness.StartAsync();
        await using var portal = await StartAsync(signer);
        using var team = await portal.SignedInAsync(null, Roles.StaffLicensing);
        var bank = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        var expected = new List<(string, LicenceModelKind, DateOnly)>();
        foreach (var model in new[] { LicenceModelKind.Perpetual, LicenceModelKind.Subscription, LicenceModelKind.Nfr })
        {
            var until = new DateOnly(2030, 1, 1).AddDays((int)model);
            using var site = new TestSite(portal);
            var request = site.Request(await AddOrderAsync(portal, bank, model: model, until: until));
            await site.SendAsync(request);
            await ApproveAsync(team, request.RequestId);
            expected.Add(("professional", model, until));
        }

        var options = new DbContextOptionsBuilder<PortalDbContext>();
        PortalDbContext.Configure(options, portal.Owner);
        await using (var owner = new PortalDbContext(options.Options))
        {
            await owner.GetService<IMigrator>().MigrateAsync("Licences", PortalHarness.Ct);
            await owner.Database.MigrateAsync(PortalHarness.Ct);
        }

        var stored = await portal.WithDbAsync(db => db.Licences.OrderBy(l => l.Until).ToListAsync(PortalHarness.Ct));
        stored.Select(l => (l.Edition, l.Model, l.Until)).ShouldBe(expected);
        (await portal.WithDbAsync(db => db.Installations.Select(i => i.WatchpointVersion).Distinct().ToListAsync(PortalHarness.Ct))).ShouldBe(["1.4.0"]);
    }

    private Task<PortalHarness> StartAsync(SignerHarness signer) => PortalHarness.StartAsync(database, new(signer.Portal), services => services.AddSingleton(signer.Product));
}
