using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Audit.Contracts;
using Watchpoint.Federation.Contracts;
using Watchpoint.Federation.Internal.Links;
using Watchpoint.Federation.Internal.Pairing;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Testing;
using Watchpoint.Secrets.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Time;

namespace Watchpoint.Federation.Tests;

public sealed class PairingTests : IAsyncDisposable
{
    private readonly TestClock _clock = new();
    private readonly TestSite _central;
    private readonly TestSite _child;

    public PairingTests()
    {
        _central = new TestSite("head-office", _clock);
        _child = new TestSite("plant", _clock);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        await _central.DisposeAsync();
        await _child.DisposeAsync();
    }

    [Fact]
    public async Task FED_U_001_An_invitation_says_who_invites_is_used_once_and_ends_after_24_hours()
    {
        var (link, text) = await _central.InviteAsync(FederationRole.Central, Ct, _child);

        // It carries what the other administrator has to see, and the secret that is not stored here.
        var read = _child.Service.Read(" " + text[..40] + "\r\n" + text[40..] + "\n").ShouldBeSuccess();
        (read.Link, read.Site, read.SiteName, read.Role, LinkTrust.Fingerprint(read.Ca)).ShouldBe((link.Id, _central.Id, "head-office", FederationRole.Child, _central.Fingerprint));
        read.Addresses.ShouldBe(["https://head-office:7445"]);
        (link.Status, link.InvitationExpiresAt, link.Dials).ShouldBe((FederationLinkStatus.Invited, _clock.GetUtcNow().AddHours(24), false));
        await using (var db = _central.Database())
        {
            var stored = await db.Links.SingleAsync(Ct);
            stored.SecretHash.ShouldBe(Invitation.Hash(read.Secret));
        }

        var written = JsonSerializer.Serialize(_central.Audit.Records);
        written.ShouldNotContain(Convert.ToBase64String(read.Secret));
        (read.ToString() + new PairRequest(read.Link.Value, read.Secret, default, null, null)).ShouldNotContain("System.Byte");

        foreach (var broken in new[] { null, "", "wpfed1.", "wpfed1.e30", "wpfed2" + text[6..], text[..^20], text + new string('A', 20_000) })
        {
            _child.Service.Read(broken).ShouldFailWith(FedErrors.InvitationInvalidCode);
        }

        _child.Service.Read((read with { Addresses = ["http://head-office:7445"] }).Write()).ShouldFailWith(FedErrors.InvitationInvalidCode);
        _child.Service.Read((read with { Addresses = ["https://user@head-office/x"] }).Write()).ShouldFailWith(FedErrors.InvitationInvalidCode);
        _child.Service.Read((read with { Ca = [1, 2, 3] }).Write()).ShouldFailWith(FedErrors.InvitationInvalidCode);
        using var leaf = await _central.Certificates.IssueAsync(new CertificateRequestSpec("x", [], [], CertificateUsage.Server, TimeSpan.FromDays(1)), Ct);
        _child.Service.Read((read with { Ca = leaf.RawData }).Write()).ShouldFailWith(FedErrors.InvitationInvalidCode);

        var paired = await AcceptAsync(_child, text);
        (paired.Status, paired.Role, paired.Dials, paired.Peer!.Site, paired.Peer.CaFingerprint).ShouldBe((FederationLinkStatus.Paired, FederationRole.Child, true, _central.Id, _central.Fingerprint));
        var other = _central.Links.Find(link.Id)!.Link;
        (other.Status, other.Peer!.Site, other.Peer.Name, other.Peer.CaFingerprint).ShouldBe((FederationLinkStatus.Unconfirmed, _child.Id, "plant", _child.Fingerprint));
        _central.Audit.Records.Select(r => r.Action.Value).ShouldBe(["federation.linkInvited", "federation.linkPaired"]);
        _child.Audit.Records.Select(r => r.Action.Value).ShouldBe(["federation.linkPaired"]);

        // Once: a third site gets nothing with it. And not after a day.
        await using var third = new TestSite("third", _clock);
        ((DirectClient)third.Client).Sites["https://head-office:7445"] = _central;
        (await TryAcceptAsync(third, text)).ShouldFailWith(FedErrors.InvitationInvalidCode);
        var late = await _central.InviteAsync(FederationRole.Central, Ct);
        _clock.Advance(TimeSpan.FromHours(24));
        (await TryAcceptAsync(third, late.Text)).ShouldFailWith(FedErrors.InvitationExpiredCode);
        third.Links.All.ShouldBeEmpty();
        _central.Links.Find(late.Link.Id)!.Link.Status.ShouldBe(FederationLinkStatus.Invited);
    }

    [Fact]
    public async Task FED_U_002_Nothing_is_sent_before_the_fingerprint_is_confirmed_and_who_invited_lets_nobody_in_before()
    {
        var (invited, text) = await _central.InviteAsync(FederationRole.Central, Ct, _child);
        (await _child.Service.AcceptAsync(text, "x", null, _child.Admin, Ct)).ShouldFailWith("fed.fingerprint.mismatch");
        (await _child.Service.AcceptAsync(text, "x", _child.Fingerprint, _child.Admin, Ct)).ShouldFailWith("fed.fingerprint.mismatch");
        (((DirectClient)_child.Client).Requests, _child.Users.All.Count, _child.Links.All.Count).ShouldBe((0, 0, 0));
        var grouped = string.Join(':', _central.Fingerprint.ToLowerInvariant().Chunk(2).Select(c => new string(c)));
        (await _child.Service.AcceptAsync(text, "x", grouped, _child.Admin, Ct)).ShouldBeSuccess();

        // The central invited: whoever used the invitation is shown to its administrator first. It needs no identity there.
        _central.Links.Find(invited.Id)!.Link.Status.ShouldBe(FederationLinkStatus.Unconfirmed);
        (await _central.Service.ConfirmAsync(invited.Id, _central.Fingerprint, _central.Admin, Ct)).ShouldFailWith("fed.fingerprint.mismatch");
        var known = (await _central.Service.ConfirmAsync(invited.Id, _child.Fingerprint, _central.Admin, Ct)).ShouldBeSuccess();
        (known.Status, known.Identity, _central.Users.All.Count).ShouldBe((FederationLinkStatus.Paired, null, 0));

        // The child invites: the same.
        await using var second = new TestSite("second-office", _clock);
        var (link, toCentral) = await _child.InviteAsync(FederationRole.Child, Ct, second);
        (await AcceptAsync(second, toCentral)).Role.ShouldBe(FederationRole.Central);
        var waiting = _child.Links.Find(link.Id)!.Link;
        (waiting.Status, waiting.Identity, waiting.Peer!.Name).ShouldBe((FederationLinkStatus.Unconfirmed, null, "second-office"));
        (await _child.Service.ResumeAsync(link.Id, _child.Admin, Ct)).ShouldFailWith("fed.link.status");
        (await _child.Service.ConfirmAsync(link.Id, _central.Fingerprint, _child.Admin, Ct)).ShouldFailWith("fed.fingerprint.mismatch");
        var confirmed = (await _child.Service.ConfirmAsync(link.Id, second.Fingerprint, _child.Admin, Ct)).ShouldBeSuccess();
        confirmed.Status.ShouldBe(FederationLinkStatus.Paired);
        confirmed.Identity.ShouldNotBeNull();
        (await _child.Service.ConfirmAsync(link.Id, second.Fingerprint, _child.Admin, Ct)).ShouldFailWith("fed.link.status");
    }

    [Fact]
    public async Task FED_U_003_Each_site_signs_its_own_certificates_and_no_key_or_request_goes_to_the_other()
    {
        var (link, text) = await _central.InviteAsync(FederationRole.Central, Ct, _child);
        await AcceptAsync(_child, text);

        // A certificate made months later, without asking the other site, is known by the CA that was exchanged once.
        _clock.Advance(TimeSpan.FromDays(200));
        using var dialer = await DialerAsync(_child, link.Id, TimeSpan.FromDays(30));
        LinkTrust.Authenticate(dialer, _central.Links, _clock.GetUtcNow()).ShouldNotBeNull().Link.Id.ShouldBe(link.Id);
        _clock.Advance(TimeSpan.FromDays(31));
        LinkTrust.Authenticate(dialer, _central.Links, _clock.GetUtcNow()).ShouldBeNull("it has expired");
    }

    [Fact]
    public async Task FED_U_004_The_secret_goes_only_to_a_listener_of_the_inviting_site()
    {
        var options = new FederationOptions { Urls = ["https://127.0.0.1:0"] };
        await using var central = new TestSite("head-office", TimeProvider.System, options: options);
        await using var stranger = new TestSite("stranger", TimeProvider.System, options: options);
        await using var child = new TestSite("plant", TimeProvider.System, new PairingClient(TimeProvider.System, NullLogger<PairingClient>.Instance));
        var (link, text) = await central.InviteAsync(FederationRole.Central, Ct);
        await stranger.InviteAsync(FederationRole.Central, Ct);
        var invitation = child.Service.Read(text).ShouldBeSuccess();
        string To(params TestSite[] sites) => (invitation with { Addresses = [.. sites.SelectMany(s => s.Listener.Addresses)] }).Write();

        (await TryAcceptAsync(child, To(stranger))).ShouldFailWith("fed.pairing.wrong_site");
        var paired = await AcceptAsync(child, To(stranger, central));
        (paired.Id, paired.Peer!.Site).ShouldBe((link.Id, central.Id));
        central.Links.Find(link.Id)!.Link.Peer!.Site.ShouldBe(child.Id);

        // Another certificate of the same site is no listener: a remote host or a node cannot pass for it.
        using var host = await central.Certificates.IssueAsync(new CertificateRequestSpec(Guid.NewGuid().ToString("D"), [], [], CertificateUsage.ServerAndClient, TimeSpan.FromDays(1)), Ct);
        LinkTrust.IsListener(host, invitation.Ca, DateTimeOffset.UtcNow).ShouldBeFalse();
        using var client = await central.Certificates.IssueAsync(new CertificateRequestSpec(LinkTrust.ListenerName, [], [], CertificateUsage.Client, TimeSpan.FromDays(1)), Ct);
        LinkTrust.IsListener(client, invitation.Ca, DateTimeOffset.UtcNow).ShouldBeFalse();
    }

    [Fact]
    public async Task FED_U_005_A_link_trusts_the_CA_of_its_own_other_site_alone()
    {
        await using var second = new TestSite("second-plant", _clock);
        var first = await _central.InviteAsync(FederationRole.Central, Ct, _child);
        await AcceptAsync(_child, first.Text);
        var other = await _central.InviteAsync(FederationRole.Central, Ct, second);
        await AcceptAsync(second, other.Text);
        var day = TimeSpan.FromDays(1);

        LinkEntry? Shown(X509Certificate2? certificate)
        {
            using (certificate)
            {
                return LinkTrust.Authenticate(certificate, _central.Links, _clock.GetUtcNow());
            }
        }

        Shown(await DialerAsync(_child, first.Link.Id, day))!.Link.Peer!.Name.ShouldBe("plant");
        Shown(null).ShouldBeNull();
        Shown(await DialerAsync(second, first.Link.Id, day)).ShouldBeNull("the link of another site");
        Shown(await DialerAsync(_central, first.Link.Id, day)).ShouldBeNull("the own CA");
        Shown(await _child.Certificates.IssueAsync(new CertificateRequestSpec(LinkTrust.DialerName(first.Link.Id), [], [], CertificateUsage.Server, day), Ct)).ShouldBeNull("not for a client");
        Shown(await _child.Certificates.IssueAsync(new CertificateRequestSpec(first.Link.Id.Value.ToString("D"), [], [], CertificateUsage.Client, day), Ct)).ShouldBeNull("not for a link");
        Shown(X509CertificateLoader.LoadCertificate(_child.Certificates.GetCaCertificate().RawData)).ShouldBeNull("the CA itself");
    }

    [Fact]
    public async Task FED_U_006_A_revoked_link_is_trusted_no_more_and_only_a_new_pairing_connects_the_sites_again()
    {
        var (link, text) = await _central.InviteAsync(FederationRole.Central, Ct, _child);
        var child = await AcceptAsync(_child, text);
        (await _central.Service.ConfirmAsync(link.Id, _child.Fingerprint, _central.Admin, Ct)).ShouldBeSuccess();
        using var dialer = await DialerAsync(_child, link.Id, TimeSpan.FromDays(1));

        (await _central.Service.SuspendAsync(link.Id, _central.Admin, Ct)).ShouldBeSuccess().Status.ShouldBe(FederationLinkStatus.Suspended);
        (await _central.Service.DeleteAsync(link.Id, _central.Admin, Ct)).IsSuccess.ShouldBeFalse();
        (await _central.Service.ResumeAsync(link.Id, _central.Admin, Ct)).ShouldBeSuccess().Status.ShouldBe(FederationLinkStatus.Paired);
        LinkTrust.Authenticate(dialer, _central.Links, _clock.GetUtcNow()).ShouldNotBeNull();

        var revoked = (await _central.Service.RevokeAsync(link.Id, _central.Admin, Ct)).ShouldBeSuccess();
        (revoked.Status, revoked.RevokedAt).ShouldBe((FederationLinkStatus.Revoked, _clock.GetUtcNow()));
        LinkTrust.Authenticate(dialer, _central.Links, _clock.GetUtcNow()).ShouldBeNull();
        (await _central.Service.ResumeAsync(link.Id, _central.Admin, Ct)).ShouldFailWith("fed.link.status");

        // On the child the identity ends with the link. The old invitation, still of today, brings nothing back.
        (await _child.Service.RevokeAsync(link.Id, _child.Admin, Ct)).ShouldBeSuccess();
        _child.Users.Get(child.Identity!.Value).ShouldBeSuccess().Enabled.ShouldBeFalse();
        (await TryAcceptAsync(_child, text)).IsSuccess.ShouldBeFalse();
        (await _child.Service.DeleteAsync(link.Id, _child.Admin, Ct)).ShouldBeSuccess();
        _child.Users.All.ShouldBeEmpty();
        (await TryAcceptAsync(_child, text)).ShouldFailWith(FedErrors.InvitationInvalidCode);

        var again = await _central.InviteAsync(FederationRole.Central, Ct, _child);
        (await AcceptAsync(_child, again.Text)).Status.ShouldBe(FederationLinkStatus.Paired);
        _child.Audit.Records.Select(r => r.Action.Value).ShouldBe(["federation.linkPaired", "federation.linkRevoked", "federation.linkDeleted", "federation.linkPaired"]);
        _child.Audit.Records.ShouldAllBe(r => r.Severity == AuditSeverity.Sensitive);
    }

    [Fact]
    public async Task FED_U_031_Each_link_has_an_identity_of_its_own_on_the_child_that_nobody_can_sign_in_with()
    {
        await using var second = new TestSite("second-office", _clock);
        var one = await AcceptAsync(_child, (await _central.InviteAsync(FederationRole.Central, Ct, _child)).Text);
        var two = await AcceptAsync(_child, (await second.InviteAsync(FederationRole.Central, Ct, _child)).Text);

        one.Identity.ShouldNotBe(two.Identity);
        var user = _child.Users.Get(one.Identity!.Value).ShouldBeSuccess();
        (user.Kind, user.Administrator, user.AuthSource, user.DisplayName, user.Kind.SignsIn()).ShouldBe((UserKind.Federation, false, AuthSource.None, "head-office", false));
        _central.Users.All.ShouldBeEmpty();
    }

    [Fact]
    public async Task FED_U_071_A_site_is_linked_neither_to_itself_nor_twice_to_another()
    {
        var own = await _central.InviteAsync(FederationRole.Central, Ct, _central);
        (await TryAcceptAsync(_central, own.Text)).ShouldFailWith(FedErrors.LoopDetectedCode);

        // A copy of this site has the same CA under another id.
        var secret = _child.Service.Read(own.Text).ShouldBeSuccess().Secret;
        (await _central.Service.PairAsync(new PairRequest(own.Link.Id.Value, secret, Guid.NewGuid(), "copy", _central.Certificates.GetCaCertificate().RawData), null, Ct)).Error
            .ShouldBe(FedErrors.LoopDetectedCode);

        var first = await _central.InviteAsync(FederationRole.Central, Ct, _child);
        var second = await _central.InviteAsync(FederationRole.Central, Ct, _child);
        var otherWay = await _child.InviteAsync(FederationRole.Central, Ct, _central);
        await AcceptAsync(_child, first.Text);
        (await TryAcceptAsync(_child, second.Text)).ShouldFailWith(FedErrors.LinkExistsCode);
        (await TryAcceptAsync(_central, otherWay.Text)).ShouldFailWith(FedErrors.LinkExistsCode);

        // A node that has not read the new link yet is stopped by the database.
        var (links, listener, service, _, _, _, _, _, _) = _central.Node();
        using (links)
        {
            await using (listener)
            {
                var invitation = _child.Service.Read(second.Text).ShouldBeSuccess();
                var request = new PairRequest(invitation.Link.Value, invitation.Secret, _child.Id.Value, "plant", _child.Certificates.GetCaCertificate().RawData);
                (await service.PairAsync(request, null, Ct)).Error.ShouldBe(FedErrors.LinkExistsCode);
                await links.ReloadAsync(Ct);
                links.Find(second.Link.Id)!.Link.Status.ShouldBe(FederationLinkStatus.Invited);
            }
        }
    }

    [Fact]
    public async Task FED_U_072_A_lost_answer_is_given_again_and_guessing_is_slowed_down()
    {
        var (link, text) = await _central.InviteAsync(FederationRole.Central, Ct, _child);
        var client = (DirectClient)_child.Client;
        client.LosesAnswer = true;
        (await TryAcceptAsync(_child, text)).ShouldFailWith("fed.pairing.unreachable");
        _central.Links.Find(link.Id)!.Link.Status.ShouldBe(FederationLinkStatus.Unconfirmed);
        client.LosesAnswer = false;
        (await AcceptAsync(_child, text)).Status.ShouldBe(FederationLinkStatus.Paired);
        _central.Audit.Records.Count(r => r.Action.Value == "federation.linkPaired").ShouldBe(1);

        // Ten a minute for each address, whatever they say; what is wrong is not said.
        var open = await _central.InviteAsync(FederationRole.Central, Ct);
        var from = IPAddress.Parse("192.0.2.7");
        for (var i = 0; i < 10; i++)
        {
            var wrong = new PairRequest(i % 2 == 0 ? open.Link.Id.Value : Guid.NewGuid(), new byte[32], _child.Id.Value, "x", []);
            (await _central.Service.PairAsync(i == 9 ? null : wrong, from, Ct)).ShouldBe(new PairAnswer(FedErrors.InvitationInvalidCode, null, null));
        }

        (await _central.Service.PairAsync(null, from.MapToIPv6(), Ct)).ShouldBe(new PairAnswer(FedErrors.RateLimitedCode, null, 60));
        (await _central.Service.PairAsync(null, IPAddress.Parse("192.0.2.8"), Ct)).Error.ShouldBe(FedErrors.InvitationInvalidCode);
        _clock.Advance(TimeSpan.FromMinutes(1));
        (await _central.Service.PairAsync(null, from, Ct)).Error.ShouldBe(FedErrors.InvitationInvalidCode);

        // One subscriber has a whole /64 of IPv6.
        for (var i = 1; i <= 11; i++)
        {
            (await _central.Service.PairAsync(null, IPAddress.Parse($"2001:db8:1:2::{i}"), Ct)).Error.ShouldBe(i <= 10 ? FedErrors.InvitationInvalidCode : FedErrors.RateLimitedCode);
        }
    }

    [Fact]
    public async Task FED_U_073_Without_the_option_no_new_link_as_central_site_and_the_others_go_on()
    {
        var first = await _central.InviteAsync(FederationRole.Central, Ct, _child);
        await AcceptAsync(_child, first.Text);
        _central.Licence.AllowsCentral = false;
        _child.Licence.AllowsCentral = false;

        (await _central.Service.InviteAsync("x", FederationRole.Central, _central.Admin, Ct)).ShouldFailWith("fed.licence.central_required");
        await using var third = new TestSite("third", _clock);
        var invited = await third.InviteAsync(FederationRole.Child, Ct, _central);
        (await TryAcceptAsync(_central, invited.Text)).ShouldFailWith("fed.licence.central_required");
        third.Links.All.Single().Status.ShouldBe(FederationLinkStatus.Invited);
        (await _central.Service.ConfirmAsync(first.Link.Id, _child.Fingerprint, _central.Admin, Ct)).ShouldBeSuccess().Status.ShouldBe(FederationLinkStatus.Paired);
        (await _child.Service.InviteAsync("x", FederationRole.Child, _child.Admin, Ct)).ShouldBeSuccess();
    }

    [Fact]
    public async Task FED_U_075_The_port_for_other_sites_is_open_only_while_a_link_needs_it()
    {
        await using var site = new TestSite("head-office", _clock, options: new FederationOptions { Urls = ["https://127.0.0.1:0"] });
        await site.Listener.StartAsync(Ct);
        site.Listener.Addresses.ShouldBeEmpty();

        var (link, _) = await site.InviteAsync(FederationRole.Central, Ct);
        site.Listener.Addresses.ShouldHaveSingleItem();
        _clock.Advance(TimeSpan.FromHours(25));
        await site.Listener.SyncAsync(Ct);
        site.Listener.Addresses.ShouldBeEmpty("the invitation has expired");

        await site.InviteAsync(FederationRole.Central, Ct);
        site.Listener.Addresses.ShouldHaveSingleItem();
        foreach (var open in site.Links.All)
        {
            (await site.Service.DeleteAsync(open.Id, site.Admin, Ct)).ShouldBeSuccess();
        }

        await site.Listener.SyncAsync(Ct);
        site.Listener.Addresses.ShouldBeEmpty();
        (await site.Service.DeleteAsync(link.Id, site.Admin, Ct)).ShouldFailWith("fed.link.not_found");
    }

    [Fact]
    public async Task FED_U_083_An_audit_that_fails_or_a_caller_who_goes_away_changes_nothing_about_what_was_done()
    {
        // The other site hangs up as soon as its request is stored: the entry is written all the same.
        var (link, text) = await _central.InviteAsync(FederationRole.Central, Ct, _child);
        var invitation = _child.Service.Read(text).ShouldBeSuccess();
        using var gone = new CancellationTokenSource();
        _central.Links.Changed += gone.Cancel;
        var request = new PairRequest(link.Id.Value, invitation.Secret, _child.Id.Value, "plant", _child.Certificates.GetCaCertificate().RawData);
        (await _central.Service.PairAsync(request, null, gone.Token)).Error.ShouldBeNull();
        _central.Links.Changed -= gone.Cancel;
        _central.Audit.Records.Select(r => r.Action.Value).ShouldBe(["federation.linkInvited", "federation.linkPaired"]);

        // The audit is away: the link is ended, the identity too, and the entry comes later.
        var child = await AcceptAsync(_child, text);
        _child.AuditGate.Fails = true;
        (await _child.Service.RevokeAsync(link.Id, _child.Admin, Ct)).ShouldBeSuccess().Status.ShouldBe(FederationLinkStatus.Revoked);
        _child.Users.Get(child.Identity!.Value).ShouldBeSuccess().Enabled.ShouldBeFalse();
        _child.Audit.Records.Count(r => r.Action.Value == "federation.linkRevoked").ShouldBe(0);
        _child.AuditGate.Fails = false;
        await Eventually.UntilAsync(() =>
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            return _child.Audit.Records.Any(r => r.Action.Value == "federation.linkRevoked");
        }, ct: Ct);
    }

    [Fact]
    public async Task FED_U_084_A_revoke_or_delete_that_broke_off_is_finished_by_asking_again()
    {
        var (link, text) = await _central.InviteAsync(FederationRole.Central, Ct, _child);
        var identity = (await AcceptAsync(_child, text)).Identity!.Value;

        // The trust ends first; then the caller is gone, and the identity cannot be written.
        using var gone = new CancellationTokenSource();
        _child.Links.Changed += gone.Cancel;
        _child.Users.FailsOnce = true;
        await Should.ThrowAsync<InvalidOperationException>(() => _child.Service.RevokeAsync(link.Id, _child.Admin, gone.Token));
        _child.Links.Changed -= gone.Cancel;
        (_child.Links.Find(link.Id)!.Link.Status, _child.Users.Get(identity).ShouldBeSuccess().Enabled).ShouldBe((FederationLinkStatus.Revoked, true));
        (await _child.Service.RevokeAsync(link.Id, _child.Admin, Ct)).ShouldBeSuccess().Status.ShouldBe(FederationLinkStatus.Revoked);
        _child.Users.Get(identity).ShouldBeSuccess().Enabled.ShouldBeFalse();
        (await _child.Service.RevokeAsync(link.Id, _child.Admin, Ct)).ShouldFailWith("fed.link.status");
        _child.Audit.Records.Count(r => r.Action.Value == "federation.linkRevoked").ShouldBe(1);

        // The identity goes first: no account stays behind that no link names.
        _child.Users.FailsOnce = true;
        await Should.ThrowAsync<InvalidOperationException>(() => _child.Service.DeleteAsync(link.Id, _child.Admin, Ct));
        _child.Links.Find(link.Id).ShouldNotBeNull();
        (await _child.Service.DeleteAsync(link.Id, _child.Admin, Ct)).ShouldBeSuccess();
        (_child.Links.All.Count, _child.Users.All.Count).ShouldBe((0, 0));
    }

    [Fact]
    public async Task FED_U_086_A_cluster_invites_only_with_addresses_that_lead_to_each_node()
    {
        await using var site = new TestSite("cluster", _clock, options: new FederationOptions());
        (await site.Service.InviteAsync("x", FederationRole.Child, site.Admin, Ct)).ShouldBeSuccess().Link.ShouldNotBeNull();
        site.HasOtherNodes = true;
        (await site.Service.InviteAsync("x", FederationRole.Child, site.Admin, Ct)).ShouldFailWith("fed.addresses.required");
        _central.HasOtherNodes = true;
        await _central.InviteAsync(FederationRole.Central, Ct);
    }

    private static async Task<FederationLink> AcceptAsync(TestSite site, string text) => (await TryAcceptAsync(site, text)).ShouldBeSuccess();

    private static Task<Result<FederationLink>> TryAcceptAsync(TestSite site, string text) => site.Service.AcceptAsync(
        text, "a link", Invitation.TryRead(text, site.Time.GetUtcNow(), out var invitation) ? LinkTrust.Fingerprint(invitation.Ca) : null, site.Admin, Ct);

    private static Task<X509Certificate2> DialerAsync(TestSite site, Kernel.Ids.FederationLinkId link, TimeSpan validity) =>
        site.Certificates.IssueAsync(new CertificateRequestSpec(LinkTrust.DialerName(link), [], [], CertificateUsage.Client, validity), Ct);
}
