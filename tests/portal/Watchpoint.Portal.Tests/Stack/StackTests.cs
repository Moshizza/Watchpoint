using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Watchpoint.Licensing.Format;
using Watchpoint.Portal.Accounts;
using Xunit;
using static Watchpoint.Portal.Tests.IssuingTests;
using static Watchpoint.Portal.Tests.ReviewTests;

namespace Watchpoint.Portal.Tests.Stack;

/// <summary>The real containers together (spec LPT §12).</summary>
public sealed class StackTests(StackFixture stack) : IClassFixture<StackFixture>
{
    [Fact]
    public async Task LPT_I_001_The_whole_portal_from_an_invitation_to_a_signed_licence()
    {
        // An invitation by e-mail, over an encrypted connection to the mail server.
        var bank = await stack.Portal.AddOrganisationAsync(OrganisationKind.Customer);
        using var admin = await stack.Portal.SignedInAsync(null, Roles.StaffAdmin, Roles.StaffSales);
        var address = $"{Guid.NewGuid():N}@example.com";
        await admin.JsonAsync(HttpMethod.Post, "users", new { organisationId = bank.Id, email = address, displayName = "Somebody", language = "fr", roles = new[] { Roles.CustomerAdmin } });
        var link = (await stack.MailAsync(address)).Split('\n').Single(line => line.StartsWith(PortalHarness.Address, StringComparison.Ordinal)).Trim();
        var parts = new Uri(link).Fragment.TrimStart('#').Split('&').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));
        using var person = stack.Portal.Browser();
        (await person.StatusAsync(HttpMethod.Post, "session/password", new { userId = parts["user"], token = parts["token"], password = PortalHarness.Password })).ShouldBe(HttpStatusCode.NoContent);
        (await person.JsonAsync(HttpMethod.Post, "session", new { email = address, password = PortalHarness.Password })).GetProperty("stage").GetString().ShouldBe("complete");

        // The portal as it is shipped takes no licence with a key that is not the product's, although its signer signed it.
        using var team = await stack.Shipped.SignedInAsync(null, Roles.StaffLicensing);
        var (site, id) = await SiteAsync(stack.Shipped, bank);
        await ApproveAsync(team, id);
        (await team.RefusalAsync(HttpMethod.Post, $"requests/{id}/issue")).ShouldBe((HttpStatusCode.BadGateway, "portal.signer.not_verified"));

        // The one that knows the key asks for the same licence again.
        using var other = await stack.Portal.SignedInAsync(null, Roles.StaffLicensing);
        (await other.StatusAsync(HttpMethod.Post, $"requests/{id}/issue")).ShouldBe(HttpStatusCode.NoContent);
        stack.Product.Read((await site.AnswerAsync(id)).GetProperty("licence").GetString()!).Customer.Name.ShouldBe(bank.Name);

        // Closed from outside, no names in the logs, and nobody is root.
        (await stack.BashAsync("docker compose --file compose.yaml --file compose.test.yaml port signer 8443 2>&1 || true")).ShouldNotContain("127.0.0.1");
        var logs = await stack.ComposeAsync("logs --no-log-prefix portal portal-test signer migrate");
        logs.ShouldContain("\"EventId\":{\"Id\":6012");
        logs.ShouldNotContain(address);
        logs.ShouldNotContain(bank.Name);
        foreach (var service in new[] { "portal", "signer" })
        {
            (await stack.BashAsync($"docker inspect --format '{{{{.Config.User}}}} {{{{.HostConfig.ReadonlyRootfs}}}} {{{{.HostConfig.CapDrop}}}}' $(docker compose ps --quiet {service})")).Trim().ShouldBe("1654 true [ALL]");
        }
    }

    [Fact]
    public async Task LPT_I_002_Online_activation_with_the_code_that_a_node_uses()
    {
        using var team = await stack.Portal.SignedInAsync(null, Roles.StaffLicensing);
        var (site, id) = await SiteAsync(stack.Portal, await stack.Portal.AddOrganisationAsync(OrganisationKind.Customer));
        (await site.AnswerAsync(id)).GetProperty("status").GetString().ShouldBe("submitted");
        await ApproveAsync(team, id);
        var answer = await site.AnswerAsync(id);
        answer.GetProperty("status").GetString().ShouldBe("issued");
        stack.Product.Read(answer.GetProperty("licence").GetString()!).Site.InstallationId.ShouldBe(site.InstallationId);
    }

    [Fact]
    public async Task LPT_I_003_Offline_the_request_and_the_licence_are_files()
    {
        var bank = await stack.Portal.AddOrganisationAsync(OrganisationKind.Customer);
        using var person = await stack.Portal.SignedInAsync(bank, Roles.CustomerAdmin);
        using var team = await stack.Portal.SignedInAsync(null, Roles.StaffLicensing);
        using var site = new TestSite(stack.Portal);
        var request = site.Request(await AddOrderAsync(stack.Portal, bank));
        (await person.StatusAsync(HttpMethod.Post, "requests/upload", site.File(request))).ShouldBe(HttpStatusCode.OK);
        await ApproveAsync(team, request.RequestId);
        var row = (await person.JsonAsync(HttpMethod.Get, "licences"))[0];
        using var file = await person.SendAsync(HttpMethod.Get, $"licences/{row.GetProperty("licenceId").GetString()}/1/file");
        stack.Product.Read(await file.Content.ReadAsStringAsync(PortalHarness.Ct)).Nodes[0].Footprint.Components.ShouldBe(request.Nodes[0].Footprint.Components, ignoreOrder: true);
    }

    [Fact]
    public async Task LPT_I_004_A_move_to_other_hardware_is_shown_and_approved()
    {
        using var team = await stack.Portal.SignedInAsync(null, Roles.StaffLicensing);
        var (site, first) = await SiteAsync(stack.Portal, await stack.Portal.AddOrganisationAsync(OrganisationKind.Customer));
        await ApproveAsync(team, first);

        // Three of five parts are new.
        var same = site.Request(null, RequestKind.Rehost);
        var parts = same.Nodes[0].Footprint.Components.ToDictionary(c => c.Key, c => c.Key is "board" or "disk" or "cpu" ? new string('a', 32) : c.Value);
        var moved = same with { Nodes = [new NodeFootprint("node-1", new Footprint(1, parts))] };
        (await site.SendAsync(moved)).Status.ShouldBe(HttpStatusCode.OK);
        var draft = await team.JsonAsync(HttpMethod.Post, $"requests/{moved.RequestId}/draft", new { lines = await LinesAsync(team, moved.RequestId) });
        draft.GetProperty("differences").EnumerateArray().Single().ToString().ShouldContain("2/5");
        await ApproveAsync(team, moved.RequestId);
        var licence = stack.Product.Read((await site.AnswerAsync(moved.RequestId)).GetProperty("licence").GetString()!);
        (licence.Version, licence.Nodes[0].Footprint.Components["board"]).ShouldBe((2, new string('a', 32)));
    }

    [Fact]
    public async Task LPT_I_005_A_licence_that_is_checked_online_and_runs_twice()
    {
        using var team = await stack.Portal.SignedInAsync(null, Roles.StaffLicensing);
        var (site, id) = await SiteAsync(stack.Portal, await stack.Portal.AddOrganisationAsync(OrganisationKind.Customer));
        await ApproveAsync(team, id, type: "onlineValidated");
        var licence = stack.Product.Read((await site.AnswerAsync(id)).GetProperty("licence").GetString()!);
        licence.Type.ShouldBe(LicenceType.OnlineValidated);
        (await site.CheckedInAsync(licence.LicenceId, clock: TimeSpan.FromSeconds(-60))).ShouldBe("ok");

        // A second installation with the same id.
        using var copy = new TestSite(stack.Portal) { InstallationId = site.InstallationId };
        (await copy.CheckedInAsync(licence.LicenceId)).ShouldBe("portal.checkIn.refused");
        (await stack.Portal.FlagsAsync(site)).Single().ShouldStartWith("CheckInWithOtherKey");
        (await team.StatusAsync(HttpMethod.Put, $"installations/{site.InstallationId}/duplicate", new { duplicate = true, remark = "Two sites" })).ShouldBe(HttpStatusCode.NoContent);
        stack.Answer((await site.CheckInAsync(site.Sign(site.CheckIn(licence.LicenceId)))).Answer.GetRawText()).Duplicate.ShouldBeTrue();
    }

    [Fact]
    public async Task LPT_I_006_While_the_signer_is_away_nothing_is_lost()
    {
        using var team = await stack.Portal.SignedInAsync(null, Roles.StaffLicensing);
        var (site, id) = await SiteAsync(stack.Portal, await stack.Portal.AddOrganisationAsync(OrganisationKind.Customer));
        await stack.ComposeAsync("stop --timeout 5 signer");
        try
        {
            await ApproveAsync(team, id);
            (await team.RefusalAsync(HttpMethod.Post, $"requests/{id}/issue")).ShouldBe((HttpStatusCode.ServiceUnavailable, "portal.signer.unavailable"));
            (await site.AnswerAsync(id)).GetProperty("status").GetString().ShouldBe("approved");
        }
        finally
        {
            await stack.ComposeAsync("up --detach --no-deps --wait signer");
        }

        (await team.StatusAsync(HttpMethod.Post, $"requests/{id}/issue")).ShouldBe(HttpStatusCode.NoContent);
        (await site.AnswerAsync(id)).GetProperty("status").GetString().ShouldBe("issued");
    }

    [Fact]
    public async Task LPT_I_007_A_renewal_reaches_the_site_with_its_next_check_in()
    {
        using var team = await stack.Portal.SignedInAsync(null, Roles.StaffLicensing);
        var (site, first) = await SiteAsync(stack.Portal, await stack.Portal.AddOrganisationAsync(OrganisationKind.Customer));
        await ApproveAsync(team, first);
        var number = stack.Product.Read((await site.AnswerAsync(first)).GetProperty("licence").GetString()!).LicenceId;
        await ApproveAsync(team, await SendAsync(site));
        var (_, answer) = await site.CheckInAsync(site.Sign(site.CheckIn(number)));
        var renewed = stack.Product.Read(answer.GetProperty("licence").GetString()!);
        (renewed.LicenceId, renewed.Version).ShouldBe((number, 2));
    }

    [Fact]
    public async Task LPT_I_008_A_scan_with_ZAP_finds_nothing_serious()
    {
        // ZAP takes twelve or more decimal digits in a row for the number of a credit card. The other tests name things with 32 random hex digits, and the last
        // group of an id has twelve of them: both can be decimal by chance (CardNumbers). One such name is always there.
        const string LooksLikeACard = "aaaaaaaa4111111111111111aaaaaaaa";
        var named = await stack.Portal.AddOrganisationAsync(OrganisationKind.Customer);
        await stack.Portal.WithDbAsync(db => db.Organisations.Where(o => o.Id == named.Id).ExecuteUpdateAsync(o => o.SetProperty(x => x.Name, LooksLikeACard), PortalHarness.Ct));
        await SiteAsync(stack.Portal, named);
        using var viewer = await stack.Portal.SignedInAsync(null, Roles.StaffViewer);
        var cookie = viewer.Cookies.GetCookieHeader(new Uri(PortalHarness.Address));
        var hook = Path.Combine(AppContext.BaseDirectory, "Stack", "zap_hook.py");

        const string ZapRules = "pscanrulesBeta-beta-50.zap";
        // Left alone, ZAP draws a port that a connection may hold, and takes it only when its add-ons are loaded. And it brings its add-ons up to date at every
        // start: a new "network" was put in its place while ZAP ran, and it listened on 8080 from then on (#938). With -silent it takes nothing from the network,
        // so the rules that it would add to those of the image are given to it, at a fixed version.
        await stack.BashAsync($"""
            mkdir -p zap; chmod 777 zap; cp "{hook}" zap/hook.py
            curl --silent --show-error --fail --location --retry 5 --retry-all-errors --connect-timeout 15 --speed-limit 10000 --speed-time 20 --output zap/{ZapRules} \
              https://github.com/zaproxy/zap-extensions/releases/download/pscanrulesBeta-v50/{ZapRules}
            echo "a979f7cd5d8be10e0338b417e006ec1e2f6ec79101010d570ddb5199892e921b  zap/{ZapRules}" | sha256sum --check --quiet
            docker run --rm --network host --add-host licensing.example.com:127.0.0.1 --env "PORTAL_COOKIE={cookie}" --volume "$PWD/zap:/zap/wrk" --volume "$PWD/zap/{ZapRules}:/zap/plugin/{ZapRules}:ro" \
              ghcr.io/zaproxy/zaproxy:stable@sha256:d0fa70b1d435b883ed66ab97f8b50a5406dc75e9fbaeef80a8884293c8f9437c \
              zap-baseline.py -I -m 1 -P {StackFixture.LastingPort()} -t https://licensing.example.com:{stack.WebPort}/ --hook=/zap/wrk/hook.py -z -silent -J report.json
            """);
        using var report = JsonDocument.Parse(await stack.BashAsync("cat zap/report.json"));
        var alerts = report.RootElement.GetProperty("site").EnumerateArray().SelectMany(s => s.GetProperty("alerts").EnumerateArray()).ToList();
        TestContext.Current.TestOutputHelper!.WriteLine(string.Join('\n', alerts.Select(a => $"{a.GetProperty("riskdesc").GetString()}: {a.GetProperty("name").GetString()} ({a.GetProperty("count").GetString()})")));
        report.RootElement.GetProperty("site").GetArrayLength().ShouldBeGreaterThan(0, "it reached the portal");
        var cards = alerts.Where(a => a.GetProperty("pluginid").GetString() == "10062").SelectMany(a => a.GetProperty("instances").EnumerateArray()).ToList();
        cards.ShouldContain(i => LooksLikeACard.Contains(i.GetProperty("evidence").GetString()!));
        foreach (var card in cards)
        {
            var page = new Uri(card.GetProperty("uri").GetString()!).PathAndQuery;
            using var answer = await viewer.SendAsync(HttpMethod.Get, page);
            var number = card.GetProperty("evidence").GetString()!;
            var content = await answer.Content.ReadAsStringAsync(PortalHarness.Ct);
            CardNumbers.OnlyInNamesAndIds(content, number).ShouldBeTrue($"{number} in {page}:\n{CardNumbers.Around(content, number)}");
        }

        alerts.Where(a => a.GetProperty("pluginid").GetString() != "10062").ShouldAllBe(a => a.GetProperty("riskcode").GetString() != "3" && a.GetProperty("riskcode").GetString() != "2");
    }

    [Fact]
    public async Task LPT_I_009_The_database_comes_back_from_a_copy_and_no_number_is_used_twice()
    {
        using var team = await stack.Portal.SignedInAsync(null, Roles.StaffLicensing);
        var (site, first) = await SiteAsync(stack.Portal, await stack.Portal.AddOrganisationAsync(OrganisationKind.Customer));
        await ApproveAsync(team, first);
        var licence = (await site.AnswerAsync(first)).GetProperty("licence").GetString();
        await stack.ComposeAsync("exec -T postgres pg_dump --username=portal_owner --format=custom portal > portal.dump");

        // Lost with the database, but the signer remembers it.
        var lost = await SendAsync(site);
        await ApproveAsync(team, lost);
        await stack.ComposeAsync("cp signer:/data/signatures.jsonl - > signatures.tar");
        await stack.ComposeAsync("cp portal:/data/. - > keys.tar");

        // A new machine: nothing is left but the copies and the folder "secrets". The steps are those of docs/operations/licensing-portal.md.
        await stack.ComposeAsync("rm --stop --force portal portal-test signer migrate postgres");
        await stack.BashAsync("docker volume rm licensing-portal_database licensing-portal_portal licensing-portal_signer");
        await stack.ComposeAsync("create");
        await stack.ComposeAsync("cp --archive - signer:/data < signatures.tar");
        await stack.ComposeAsync("cp --archive - portal:/data < keys.tar");
        await stack.ComposeAsync("up --detach --wait postgres");
        await stack.ComposeAsync("run --rm migrate");
        await stack.ComposeAsync("exec -T postgres pg_restore --username=portal_owner --dbname=portal --clean --if-exists --exit-on-error < portal.dump");
        await stack.ComposeAsync("up --detach --wait");
        Npgsql.NpgsqlConnection.ClearAllPools();
        (await stack.ComposeAsync("logs --no-log-prefix signer")).ShouldNotContain("\"Id\":6053");
        await stack.ComposeAsync("cp portal:/data/. - > keys-after.tar");
        await stack.BashAsync("tar --list --file keys.tar | grep xml && diff <(tar --extract --to-stdout --file keys.tar | sort) <(tar --extract --to-stdout --file keys-after.tar | sort)");

        (await site.AnswerAsync(first)).GetProperty("licence").GetString().ShouldBe(licence);
        (await stack.Portal.WithDbAsync(db => db.Requests.CountAsync(r => r.Id == lost, PortalHarness.Ct))).ShouldBe(0);
        var next = await SendAsync(site);
        await ApproveAsync(team, next);
        (await site.AnswerAsync(next)).GetProperty("status").GetString().ShouldBe("approved", "version 2 was signed before");
        (await team.StatusAsync(HttpMethod.Post, $"requests/{next}/issue")).ShouldBe(HttpStatusCode.NoContent);
        stack.Product.Read((await site.AnswerAsync(next)).GetProperty("licence").GetString()!).Version.ShouldBe(3);
    }

    [Fact]
    public async Task LPT_I_011_The_pages_in_a_browser()
    {
        var organisation = await stack.Portal.AddOrganisationAsync(OrganisationKind.Customer, requireSecondFactor: true);
        var administrator = await stack.Portal.AddUserAsync(organisation, Roles.CustomerAdmin);
        using var team = await stack.Portal.SignedInAsync(null, Roles.StaffLicensing);
        var (licensed, id) = await SiteAsync(stack.Portal, organisation);
        await ApproveAsync(team, id);
        using var seller = await stack.Portal.SignedInAsync(null, Roles.StaffSales, Roles.StaffAdmin);
        using var offline = new TestSite(stack.Portal);
        var request = offline.Request(await AddOrderAsync(stack.Portal, organisation));
        var (waiting, reviewed) = await SiteAsync(stack.Portal, await stack.Portal.AddOrganisationAsync(OrganisationKind.Customer));
        await stack.Portal.WithDbAsync(db => db.Installations.Where(i => i.Id == waiting.InstallationId).ExecuteUpdateAsync(i => i.SetProperty(x => x.Name, "Waits for the browser"), PortalHarness.Ct));

        var (output, licence) = await stack.BrowserAsync(administrator.Email!, PortalHarness.Password, offline.File(request),
            team.Cookies.GetCookieHeader(new Uri(PortalHarness.Address)), seller.Cookies.GetCookieHeader(new Uri(PortalHarness.Address)));

        TestContext.Current.TestOutputHelper!.WriteLine(output);
        output.ShouldMatch("[1-9][0-9]* passed");
        output.ShouldNotContain("skipped");
        licence.ShouldBe((await licensed.AnswerAsync(id)).GetProperty("licence").GetString());
        var view = await team.JsonAsync(HttpMethod.Get, $"requests/{request.RequestId}/review");
        view.GetProperty("comments").EnumerateArray().Single().GetProperty("text").GetString().ShouldBe("The site has no connection.");
        stack.Product.Read((await waiting.AnswerAsync(reviewed)).GetProperty("licence").GetString()!).Version.ShouldBe(1);
        licensed.Dispose();
        waiting.Dispose();
    }

    [Fact]
    public async Task LPT_I_010_A_thousand_check_ins_in_a_minute()
    {
        const int Sites = 250;
        var bank = await stack.Portal.AddOrganisationAsync(OrganisationKind.Customer);
        var portal = stack.Portal; // The shipped one answers no check-in until a release has the key for answers.
        var sites = new List<TestSite>();
        await Parallel.ForEachAsync(Enumerable.Range(0, Sites), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = PortalHarness.Ct }, async (_, _) =>
        {
            var (site, request) = await portal.KnownSiteAsync(bank);
            await portal.IssueAsync(site, request, "L-" + site.InstallationId);
            lock (sites)
            {
                sites.Add(site);
            }
        });

        var refused = 0;
        var watch = Stopwatch.StartNew();
        for (var round = 0; round < 4; round++)
        {
            await Parallel.ForEachAsync(sites, new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = PortalHarness.Ct }, async (site, _) =>
            {
                if (await site.CheckedInAsync("L-" + site.InstallationId, clock: TimeSpan.FromSeconds((10 * round) - 60)) != "ok")
                {
                    Interlocked.Increment(ref refused);
                }
            });
        }

        TestContext.Current.TestOutputHelper!.WriteLine($"{4 * Sites} check-ins in {watch.Elapsed.TotalSeconds:F1} s");
        refused.ShouldBe(0);
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromMinutes(1));
        sites.ForEach(site => site.Dispose());
    }
}
