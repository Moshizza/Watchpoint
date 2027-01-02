using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Licensing.Format;
using Watchpoint.Portal.Accounts;
using Watchpoint.Portal.Requests;
using Watchpoint.Portal.Review;
using Watchpoint.Portal.Storage;
using Xunit;

namespace Watchpoint.Portal.Tests;

/// <summary>Licence requests, sent by a site or uploaded by a person (spec LPT §6.1).</summary>
public sealed class IntakeTests(PortalDatabase database)
{
    private static readonly (HttpStatusCode, string?) _accepted = (HttpStatusCode.OK, "submitted");
    private static readonly (HttpStatusCode, string?) _invalid = (HttpStatusCode.BadRequest, "portal.request.invalid");
    private static readonly (HttpStatusCode, string?) _refused = (HttpStatusCode.UnprocessableEntity, "portal.request.refused");
    private static readonly (HttpStatusCode, string?) _tooMany = (HttpStatusCode.TooManyRequests, "portal.request.too_many");

    [Fact]
    public async Task LPT_U_016_Every_field_of_a_signed_request_is_checked()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        var bank = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        var code = (await portal.OrderAsync(bank))[0];
        using var site = new TestSite(portal);
        var good = site.Request(code);
        var changes = new List<(Action<JsonObject> Change, string What, bool Valid)>();
        void Change(Action<JsonObject> change, string what, bool valid = false) => changes.Add((change, what, valid));

        Change(r => r["extra"] = 1, "unknown field");
        Change(r => r.Remove("usage"), "missing field");
        Change(r => r["format"] = "watchpoint-licence-request/2", "format");
        Change(r => r["requestId"] = Guid.Empty.ToString(), "empty id");
        Change(r => r["requestId"] = "x", "id");
        Change(r => r["kind"] = "gift", "kind");
        Change(r => r["kind"] = 0, "kind as a number");
        Change(r => r["activationCode"] = new string('A', 101), "long code");
        Change(r => r["message"] = new string('m', 2001), "long message");
        Change(r => r["message"] = "a\0b", "control character in the message");
        Change(r => r["createdAt"] = "yesterday", "date");
        Change(r => r["site"]!["name"] = "", "empty name");
        Change(r => r["site"]!["name"] = null, "no name");
        Change(r => r["site"]!["name"] = "a\nb", "two lines in the name");
        Change(r => r["site"]!["installationId"] = "a b", "installation id");
        Change(r => r["site"]!["country"] = "Morocco", "country");
        Change(r => r["nodes"] = new JsonArray(), "no node");
        Change(r => r["nodes"] = new JsonArray((JsonNode?)null), "null node");
        Change(r => r["nodes"]!.AsArray().Add(r["nodes"]![0]!.DeepClone()), "the same node twice");
        Change(r => r["nodes"]![0]!["footprint"]!["v"] = 2, "footprint version");
        Change(r => r["nodes"]![0]!["footprint"]!["components"]!["gpu"] = null, "unknown component");
        Change(r => r["nodes"]![0]!["footprint"]!["components"]!["cpu"] = "Intel", "a component that is no hash");
        Change(r => r["nodes"]![0]!["chipKey"] = "Intel", "a chip key that is none");
        Change(r => r["usage"]!["webSeats"] = -1, "negative usage");
        Change(r => r["usage"]!["nodes"] = 1_000_001, "usage without end");
        Change(r => r["usage"]!["nodes"] = 1.5, "half a node");
        Change(r => r["usage"]!["features"] = new JsonArray((JsonNode?)null), "null feature");
        Change(r => r["usage"]!["features"] = new JsonArray([.. Enumerable.Range(0, 201).Select(i => (JsonNode)$"int.f{i}")]), "features without end");
        Change(r => r["site"]!["country"] = null, "no country is fine", valid: true);
        foreach (var (change, what, valid) in changes)
        {
            var document = JsonNode.Parse(LicenceRequestFile.Canonical(good))!.AsObject();
            change(document);
            var file = site.Sign(Canonical(document));
            LicenceRequestFile.Verify(file).IsSuccess.ShouldBeTrue("only the field is wrong, not the signature");
            (await site.SendAsync(file)).ShouldBe(valid ? _accepted : _invalid, what);
        }

        var stored = await portal.WithDbAsync(db => db.Requests.SingleAsync(PortalHarness.Ct));
        (stored.InstallationId, stored.Kind, stored.UploadedBy, stored.OrderSiteId is not null).ShouldBe((site.InstallationId, RequestKind.Activation, null, true));
        SiteDocuments.Request(stored.Document).Nodes[0].Footprint.Get(FootprintComponentKind.Cpu).ShouldBe(good.Nodes[0].Footprint.Get(FootprintComponentKind.Cpu));
        (await portal.WithDbAsync(db => db.Installations.SingleAsync(PortalHarness.Ct))).CustomerId.ShouldBe(bank.Id);
        (await portal.AuditAsync(good.RequestId)).ShouldBe(["request.received"]);
    }

    /// <summary>A site leaves out what it does not know yet; that is no zero, and nothing is above an order because of it.</summary>
    [Fact]
    public async Task LPT_U_138_A_request_and_a_check_in_may_leave_out_the_remote_hosts_and_the_features()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        using var site = new TestSite(portal);
        var request = site.Request("code") with { Usage = TestSite.Usage with { RemoteHosts = null, Features = null } };
        LicenceRequestFile.Canonical(request).ShouldNotContain("remoteHosts");
        var read = SiteDocuments.ReadRequest(site.File(request))!.Value.Request;
        (read.Usage.RemoteHosts, read.Usage.Features, read.Usage.DeviceUnits).ShouldBe((null, null, 12.5m));
        new LicenceContent("essential", new LicenceQuotas(DeviceUnits: 100, RemoteHosts: 0), []).ExceededBy(read.Usage).ShouldBeEmpty();

        var checkIn = site.CheckIn("L-1");
        checkIn["usage"]!.AsObject().Remove("remoteHosts");
        checkIn["usage"]!.AsObject().Remove("features");
        SiteDocuments.ReadCheckIn(site.Sign(checkIn)).ShouldNotBeNull();
        checkIn["usage"]!.AsObject().Remove("nodes");
        SiteDocuments.ReadCheckIn(site.Sign(checkIn)).ShouldBeNull();
    }

    [Fact]
    public async Task LPT_U_017_A_request_that_was_changed_or_is_no_request_is_refused()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        var code = (await portal.OrderAsync(await portal.AddOrganisationAsync(OrganisationKind.Customer)))[0];
        using var site = new TestSite(portal);
        using var other = new TestSite(portal);
        var file = site.File(site.Request(code));
        foreach (var wrong in new[]
        {
            file.Replace("Head office", "Head Office", StringComparison.Ordinal),
            file.Replace(Convert.ToBase64String(site.Key.PublicKey), Convert.ToBase64String(other.Key.PublicKey), StringComparison.Ordinal),
            file.Replace("\"format\":\"watchpoint-licence-request-file/1\"", "\"format\":\"watchpoint-licence-request-file/2\"", StringComparison.Ordinal),
            file[..^1], "[]", "null", "{}", "x", " ", new string(' ', (256 * 1024) + 1),
        })
        {
            (await site.SendAsync(wrong)).ShouldBe(_invalid, wrong[..Math.Min(wrong.Length, 60)]);
        }

        (await site.SendAsync(file)).ShouldBe(_accepted);
    }

    [Fact]
    public async Task LPT_U_018_A_person_uploads_only_for_a_customer_they_see()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        var mine = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        var foreign = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        using var partner = await portal.SignedInAsync(await portal.AddOrganisationAsync(OrganisationKind.Partner, customers: mine), Roles.PartnerUser);
        using var customer = await portal.SignedInAsync(foreign, Roles.CustomerUser);
        using var viewer = await portal.SignedInAsync(null, Roles.StaffViewer);
        using var site = new TestSite(portal);
        var foreignFile = site.File(site.Request((await portal.OrderAsync(foreign))[0]));
        (await partner.RefusalAsync(HttpMethod.Post, "requests/upload", foreignFile)).ShouldBe(_refused);
        (await viewer.StatusAsync(HttpMethod.Post, "requests/upload", foreignFile)).ShouldBe(HttpStatusCode.Forbidden);
        (await site.Http.StatusAsync(HttpMethod.Post, "requests/upload", foreignFile)).ShouldBe(HttpStatusCode.Unauthorized);
        using (var forged = await customer.SendAsync(HttpMethod.Post, "requests/upload", foreignFile, csrf: false))
        {
            forged.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        }

        (await customer.JsonAsync(HttpMethod.Post, "requests/upload", foreignFile)).GetProperty("status").GetString().ShouldBe("submitted");
        (await partner.RefusalAsync(HttpMethod.Post, "requests/upload", foreignFile)).ShouldBe(_refused, "a request that is there already is not told either");

        using var second = new TestSite(portal);
        var request = second.Request((await portal.OrderAsync(mine))[0]);
        await partner.JsonAsync(HttpMethod.Post, "requests/upload", second.File(request));
        (await portal.WithDbAsync(db => db.Requests.SingleAsync(r => r.Id == request.RequestId, PortalHarness.Ct))).UploadedBy.ShouldNotBeNull();
        (await partner.RefusalAsync(HttpMethod.Post, "requests/upload", site.File(site.Request(null, RequestKind.Renewal)))).ShouldBe(_refused, "an installation of another customer");
    }

    [Fact]
    public async Task LPT_U_019_Unknown_used_cancelled_and_foreign_are_one_refusal_that_takes_the_same_way()
    {
        var commands = new Commands();
        await using var portal = await PortalHarness.StartAsync(database, services: services => services.ConfigureDbContext<PortalDbContext>(o => o.AddInterceptors(commands)));
        var bank = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        var other = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        var (known, _) = await portal.KnownSiteAsync(bank);
        var used = (await portal.OrderAsync(other))[0];
        using var first = new TestSite(portal);
        (await first.SendAsync(first.Request(used))).ShouldBe(_accepted);

        using var stranger = new TestSite(portal);
        var ways = new Dictionary<string, List<string>>();
        foreach (var (what, request) in new (string, LicenceRequestDocument)[]
        {
            ("unknown", stranger.Request(ActivationCode())),
            ("no code at all", stranger.Request("hello")),
            ("missing", stranger.Request(null)),
            ("used", stranger.Request(used)),
            ("cancelled", stranger.Request((await portal.OrderAsync(bank, cancelled: true))[0])),
            ("foreign", known.Request((await portal.OrderAsync(other))[0], RequestKind.Modification)),
            ("unknown installation", stranger.Request(null, RequestKind.Renewal)),
        })
        {
            commands.Texts.Clear();
            (await (request.Site.InstallationId == known.InstallationId ? known : stranger).SendAsync(request)).ShouldBe(_refused, what);
            ways[what] = [.. commands.Texts];
        }

        ways["unknown"].ShouldNotBeEmpty();
        ways.ShouldAllBe(way => way.Value.SequenceEqual(ways["unknown"]));
        (await portal.WithDbAsync(db => db.OrderSites.CountAsync(s => s.InstallationId != null, PortalHarness.Ct))).ShouldBe(2);

        // The code of a site stays good for its later requests, and a renewal needs none.
        (await first.SendAsync(first.Request(used, RequestKind.Modification))).ShouldBe(_accepted);
        (await first.SendAsync(first.Request(null, RequestKind.Renewal))).ShouldBe(_accepted);
    }

    [Fact]
    public async Task LPT_U_020_Requests_are_limited_for_each_address()
    {
        await using var portal = await PortalHarness.StartAsync(database, new() { ["Portal:SiteRequestsPerHour"] = "3" });
        using var site = new TestSite(portal);
        using var neighbour = new TestSite(portal) { Http = new Browser(portal.Server) { Peer = "192.0.2.2" } };
        for (var i = 0; i < 3; i++)
        {
            (await site.SendAsync("x")).ShouldBe(_invalid);
        }

        using (var refused = await site.Http.SendAsync(HttpMethod.Post, "requests", "x", csrf: false))
        {
            refused.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        }

        (await neighbour.SendAsync("x")).ShouldBe(_invalid);
        (await site.Http.StatusAsync(HttpMethod.Get, "time")).ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task LPT_U_021_The_same_request_again_gets_the_same_answer_and_another_one_with_its_id_none()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        var bank = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        var codes = await portal.OrderAsync(bank, sites: 2);
        using var site = new TestSite(portal);
        var request = site.Request(codes[0]);

        // Eight at the same moment, as after a lost answer: one request.
        (await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => site.SendAsync(request)))).Distinct().ShouldBe([_accepted]);
        (await portal.WithDbAsync(db => db.Requests.CountAsync(PortalHarness.Ct))).ShouldBe(1);
        (await portal.AuditAsync(request.RequestId)).ShouldBe(["request.received"]);

        (await site.SendAsync(request with { Message = "Another text" })).ShouldBe(_refused);
        using var copy = new TestSite(portal) { InstallationId = site.InstallationId };
        (await copy.SendAsync(copy.File(request))).ShouldBe(_refused);
        using var other = new TestSite(portal);
        (await other.SendAsync(other.Request(codes[1]) with { RequestId = request.RequestId })).ShouldBe(_refused);
        (await portal.WithDbAsync(db => db.Installations.CountAsync(PortalHarness.Ct))).ShouldBe(1);
    }

    [Fact]
    public async Task LPT_U_022_Another_key_for_a_known_installation_is_a_flag_for_a_person_and_changes_nothing()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        var bank = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        var (site, _) = await portal.KnownSiteAsync(bank);
        using var again = new TestSite(portal) { InstallationId = site.InstallationId, Hardware = site.Hardware };
        var renewal = again.Request(null, RequestKind.Renewal);
        (await again.SendAsync(renewal with { Site = renewal.Site with { Name = "Renamed" } })).ShouldBe(_accepted);
        (await portal.FlagsAsync(site)).Single().ShouldBe($$"""RequestWithOtherKey {"requestId": "{{renewal.RequestId}}", "sameHardware": true}""");
        var installation = await portal.WithDbAsync(db => db.Installations.SingleAsync(PortalHarness.Ct));
        (installation.Name, installation.PublicKey.SequenceEqual(site.Key.PublicKey)).ShouldBe(("Head office", true));

        // One flag of a kind waits at a time. After a person closed it, the next one tells of other hardware.
        using var elsewhere = new TestSite(portal) { InstallationId = site.InstallationId };
        (await elsewhere.SendAsync(elsewhere.Request(null, RequestKind.Rehost))).ShouldBe(_accepted);
        (await portal.FlagsAsync(site)).Count.ShouldBe(1);
        await portal.WithDbAsync(db => db.Flags.ExecuteUpdateAsync(f => f.SetProperty(x => x.ClosedAt, portal.Time.GetUtcNow()), PortalHarness.Ct));
        portal.Time.Advance(TimeSpan.FromMinutes(1));
        (await elsewhere.SendAsync(elsewhere.Request(null, RequestKind.Rehost))).ShouldBe(_accepted);
        (await portal.FlagsAsync(site))[1].ShouldContain("\"sameHardware\": false");
    }

    [Fact]
    public async Task LPT_U_091_An_installation_has_five_open_requests_and_ten_a_day_and_strangers_cannot_use_them_up()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        var bank = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        var (site, _) = await portal.KnownSiteAsync(bank);
        async Task<int> AcceptedAsync(Func<TestSite> sender)
        {
            var accepted = 0;
            for (var i = 0; i < 12; i++)
            {
                var from = sender();
                var answer = await from.SendAsync(from.Request(null, RequestKind.Renewal));
                answer.ShouldBeOneOf(_accepted, _tooMany);
                accepted += answer == _accepted ? 1 : 0;
            }

            return accepted;
        }

        // Each with a key of its own.
        (await AcceptedAsync(() => new TestSite(portal) { InstallationId = site.InstallationId })).ShouldBe(5);
        (await AcceptedAsync(() => site)).ShouldBe(4);

        Task<int> CloseAsync() => portal.WithDbAsync(db => db.Requests.ExecuteUpdateAsync(r => r.SetProperty(x => x.Status, RequestStatus.Rejected), PortalHarness.Ct));
        await CloseAsync();
        (await AcceptedAsync(() => site)).ShouldBe(5);
        await CloseAsync();
        (await AcceptedAsync(() => site)).ShouldBe(0);
        portal.Time.Advance(TimeSpan.FromHours(24));
        (await AcceptedAsync(() => site)).ShouldBe(5);
    }

    [Fact]
    public async Task LPT_U_092_A_site_reads_what_became_of_its_request_and_nothing_else()
    {
        await using var portal = await PortalHarness.StartAsync(database);
        var (site, id) = await portal.KnownSiteAsync(await portal.AddOrganisationAsync(OrganisationKind.Customer));
        async Task<string> ReadAsync(RequestStatus status, string? message = null)
        {
            await portal.WithDbAsync(db => db.Requests.ExecuteUpdateAsync(r => r.SetProperty(x => x.Status, status).SetProperty(x => x.Message, message), PortalHarness.Ct));
            return (await site.AnswerAsync(id)).GetRawText();
        }

        (await ReadAsync(RequestStatus.InReview, "for the team only")).ShouldBe("""{"status":"inReview","licence":null,"message":null}""");
        (await ReadAsync(RequestStatus.NeedsCorrection, "Which hall?")).ShouldBe("""{"status":"needsCorrection","licence":null,"message":"Which hall?"}""");
        (await ReadAsync(RequestStatus.Rejected, "No order")).ShouldBe("""{"status":"rejected","licence":null,"message":"No order"}""");
        await portal.IssueAsync(site, id, "L-1");
        (await ReadAsync(RequestStatus.Approved)).ShouldBe("""{"status":"approved","licence":null,"message":null}""");
        (await ReadAsync(RequestStatus.Issued)).ShouldBe("""{"status":"issued","licence":"L-1 v1","message":null}""");
        (await site.Http.RefusalAsync(HttpMethod.Get, $"requests/{Guid.NewGuid()}")).ShouldBe((HttpStatusCode.NotFound, "portal.not_found"));
    }

    // Every change is signed as the product would sign it.
    private static string Canonical(JsonNode node) => Sorted(node)!.ToJsonString(new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    private static JsonNode? Sorted(JsonNode? node) => node switch
    {
        JsonObject o => new JsonObject(o.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => KeyValuePair.Create(p.Key, Sorted(p.Value)))),
        JsonArray a => new JsonArray([.. a.Select(Sorted)]),
        _ => node?.DeepClone(),
    };

    private static string ActivationCode() => Orders.ActivationCode.Create();

    private sealed class Commands : DbCommandInterceptor
    {
        public ConcurrentQueue<string> Texts { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Texts.Enqueue(command.CommandText);
            return new(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Texts.Enqueue(command.CommandText);
            return new(result);
        }
    }
}
