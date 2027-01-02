using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using Watchpoint.Licensing.Format;
using Watchpoint.Portal.Accounts;
using Watchpoint.Portal.Push;
using Xunit;

namespace Watchpoint.Portal.Tests;

/// <summary>What the portal does for the push relay (spec LPT §8.1).</summary>
public sealed class PushTests(PortalDatabase database)
{
    private const string KeyId = "push-test";
    private static readonly (byte[] PublicKey, byte[] PrivateKey) _key = Signatures.NewKeyPair();

    private static Dictionary<string, string?> Settings => new()
    {
        ["Portal:PushRelay:KeyId"] = KeyId,
        ["Portal:PushRelay:Key"] = Convert.ToBase64String(_key.PrivateKey),
    };

    [Fact]
    public async Task LPT_U_140_A_code_names_the_installation_its_key_and_its_licence_and_is_good_for_7_days()
    {
        await using var portal = await PortalHarness.StartAsync(database, Settings);
        var bank = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        var (site, request) = await portal.KnownSiteAsync(bank);
        using var person = await portal.SignedInAsync(bank, Roles.CustomerUser);
        var path = $"installations/{site.InstallationId}/push-code";
        (await person.RefusalAsync(HttpMethod.Post, path)).ShouldBe((HttpStatusCode.Conflict, "portal.push.no_licence"));
        (await OfferedAsync(person, site)).ShouldBeFalse();
        await portal.IssueAsync(site, request, "LIC-1");
        (await OfferedAsync(person, site)).ShouldBeTrue();

        var answer = await person.JsonAsync(HttpMethod.Post, path);
        var code = PushRegistrationCode.Verify(answer.GetProperty("code").GetString()!, new Dictionary<string, byte[]> { [KeyId] = _key.PublicKey }).Value;
        (code.LicenceId, code.InstallationId).ShouldBe(("LIC-1", site.InstallationId));
        code.PublicKey.ShouldBe(site.Key.PublicKey);
        (portal.Time.GetUtcNow() - code.IssuedAt).ShouldBeLessThan(TimeSpan.FromSeconds(1));
        (code.ExpiresAt - code.IssuedAt).ShouldBe(TimeSpan.FromDays(7));
        var line = await portal.WithDbAsync(db => db.Audit.SingleAsync(a => a.Action == "push.code", PortalHarness.Ct));
        (line.OrganisationId, line.Details.Contains("WPPUSH1", StringComparison.Ordinal)).ShouldBe((bank.Id, false));

        // Who does not see the site learns nothing of it.
        using var stranger = await portal.SignedInAsync(await portal.AddOrganisationAsync(OrganisationKind.Customer), Roles.CustomerAdmin);
        (await stranger.StatusAsync(HttpMethod.Post, path)).ShouldBe(HttpStatusCode.NotFound);
        using var nobody = portal.Browser();
        (await nobody.StatusAsync(HttpMethod.Post, path)).ShouldBe(HttpStatusCode.Unauthorized);

        await RevokeAsync(portal, "LIC-1");
        (await person.RefusalAsync(HttpMethod.Post, path)).ShouldBe((HttpStatusCode.Conflict, "portal.push.no_licence"));
        (await OfferedAsync(person, site)).ShouldBeFalse();
    }

    [Theory]
    [InlineData("Key")]
    [InlineData("KeyId")]
    public async Task LPT_U_140_Without_a_key_or_its_id_nobody_is_offered_a_code(string missing)
    {
        var settings = Settings;
        settings["Portal:PushRelay:" + missing] = "";
        await using var portal = await PortalHarness.StartAsync(database, settings);
        var bank = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        var (site, request) = await portal.KnownSiteAsync(bank);
        await portal.IssueAsync(site, request, "LIC-1");
        using var person = await portal.SignedInAsync(bank, Roles.CustomerUser);
        (await OfferedAsync(person, site)).ShouldBeFalse();
        (await person.RefusalAsync(HttpMethod.Post, $"installations/{site.InstallationId}/push-code")).ShouldBe((HttpStatusCode.ServiceUnavailable, "portal.push.unavailable"));
    }

    [Fact]
    public void LPT_U_140_A_key_that_is_none_stops_the_start() =>
        Should.Throw<InvalidOperationException>(() => new PushKey(Options.Create(new PortalOptions { PushRelay = { KeyId = KeyId, Key = "no key" } }))).Message.ShouldContain("Portal:PushRelay:Key");

    [Fact(Timeout = 60_000)]
    public async Task LPT_U_141_The_relay_hears_that_a_licence_was_taken_back_also_when_it_was_away()
    {
        var relay = new FakeRelay { Status = HttpStatusCode.ServiceUnavailable };
        var settings = Settings;
        settings["Portal:PushRelay:Address"] = "https://push.example.com";
        await using var portal = await PortalHarness.StartAsync(database, settings, services =>
            services.AddKeyedSingleton<HttpMessageHandler>(RevocationNotices.Client, relay));
        var (site, request) = await portal.KnownSiteAsync(await portal.AddOrganisationAsync(OrganisationKind.Customer));
        await portal.IssueAsync(site, request, "LIC-1");
        await portal.IssueAsync(site, request, "LIC-1", version: 2);
        relay.Asked.ShouldBeEmpty("no licence was taken back");

        await RevokeAsync(portal, "LIC-1");
        var at = portal.Time.GetUtcNow();
        await relay.NextAsync();
        relay.Status = HttpStatusCode.NoContent;

        // The portal waits before it tries again, and the test does not know since when.
        var again = relay.NextAsync();
        while (!again.IsCompleted)
        {
            portal.Time.Advance(TimeSpan.FromMinutes(10));
            TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
        }

        var notice = relay.Asked.Last();
        notice.Path.ShouldBe("/v1/licences/revoked");
        notice.Sender.ShouldBe(KeyId);
        Signatures.Verify(PushRelaySignature.Content("POST", notice.Path, notice.Sender, notice.Milliseconds, notice.Body), notice.Signature, _key.PublicKey).ShouldBeTrue();
        var said = JsonSerializer.Deserialize<PushLicenceRevocation>(notice.Body, JsonSerializerOptions.Web)!;
        said.LicenceId.ShouldBe("LIC-1");
        (at - said.RevokedAt).Duration().ShouldBeLessThan(TimeSpan.FromMilliseconds(1));
        var notices = portal.Services.GetRequiredService<RevocationNotices>();
        while (await portal.WithDbAsync(db => db.Licences.AnyAsync(l => l.RelayToldAt == null, PortalHarness.Ct)))
        {
            TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
        }

        (await notices.TellAsync(PortalHarness.Ct)).ShouldBe(0, "once is enough");

        // A licence that came after it and is taken back too is said again.
        await portal.IssueAsync(site, request, "LIC-1", version: 3);
        await RevokeAsync(portal, "LIC-1");
        await relay.NextAsync();
        relay.Asked.Count.ShouldBe(3);
    }

    [Fact]
    public async Task LPT_U_143_A_licence_that_the_relay_refuses_does_not_hold_up_the_others()
    {
        var relay = new FakeRelay { Status = HttpStatusCode.NoContent, Refused = "LIC-1" };
        var settings = Settings;
        settings["Portal:PushRelay:Address"] = "https://push.example.com";
        await using var portal = await PortalHarness.StartAsync(database, settings, services => services.AddKeyedSingleton<HttpMessageHandler>(RevocationNotices.Client, relay));
        var bank = await portal.AddOrganisationAsync(OrganisationKind.Customer);
        foreach (var licence in new[] { "LIC-1", "LIC-2" })
        {
            var (site, request) = await portal.KnownSiteAsync(bank);
            await portal.IssueAsync(site, request, licence);
            await RevokeAsync(portal, licence);
            portal.Time.Advance(TimeSpan.FromSeconds(1));
        }

        // The round that the portal started by itself may still be on its way.
        await portal.Services.GetRequiredService<RevocationNotices>().TellAsync(PortalHarness.Ct);
        (await portal.WithDbAsync(db => db.Licences.Where(l => l.RelayToldAt == null).Select(l => l.LicenceId).ToListAsync(PortalHarness.Ct))).ShouldBe(["LIC-1"]);
    }

    private static async Task<bool> OfferedAsync(Browser person, TestSite site) =>
        (await person.JsonAsync(HttpMethod.Get, $"installations/{site.InstallationId}")).GetProperty("pushCode").GetBoolean();

    private static async Task RevokeAsync(PortalHarness portal, string licence)
    {
        using var team = await portal.SignedInAsync(null, Roles.StaffLicensing);
        (await team.StatusAsync(HttpMethod.Post, $"licences/{licence}/revoke", new { reason = "Not paid" })).ShouldBe(HttpStatusCode.NoContent);
    }

    private sealed record Notice(string Path, string Sender, long Milliseconds, byte[] Signature, byte[] Body);

    private sealed class FakeRelay : HttpMessageHandler
    {
        private readonly SemaphoreSlim _came = new(0);

        public ConcurrentQueue<Notice> Asked { get; } = new();

        public HttpStatusCode Status { get; set; }

        /// <summary>The licence to which the relay says 400.</summary>
        public string? Refused { get; set; }

        public Task NextAsync() => _came.WaitAsync(PortalHarness.Ct);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string Header(string name) => request.Headers.GetValues(name).Single();
            var notice = new Notice(request.RequestUri!.AbsolutePath, Header(PushRelaySignature.SiteHeader), long.Parse(Header(PushRelaySignature.TimeHeader), CultureInfo.InvariantCulture),
                Convert.FromBase64String(Header(PushRelaySignature.SignatureHeader)), await request.Content!.ReadAsByteArrayAsync(cancellationToken));
            Asked.Enqueue(notice);
            var refused = Refused is not null && JsonSerializer.Deserialize<PushLicenceRevocation>(notice.Body, JsonSerializerOptions.Web)!.LicenceId == Refused;
            var answer = new HttpResponseMessage(refused ? HttpStatusCode.BadRequest : Status);
            _came.Release();
            return answer;
        }
    }
}
