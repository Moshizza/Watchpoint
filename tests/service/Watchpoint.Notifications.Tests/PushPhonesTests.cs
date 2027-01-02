using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Kernel.Ids;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Push;
using Watchpoint.Notifications.Internal;
using Watchpoint.Notifications.Internal.Channels.Push;
using Xunit;

namespace Watchpoint.Notifications.Tests;

/// <summary>The site and its phones at the push relay (spec PSH §4.2, §4.3).</summary>
public sealed class PushPhonesTests : IDisposable
{
    private readonly NotificationsHarness _h = new(o => o.Push.RelayUrl = "https://first.example.com/");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PSH_U_022_A_phone_that_the_relay_does_not_know_yet_is_pending_and_tried_again()
    {
        var user = _h.Users.Add("Nadia");
        var key = (await _h.Phones.RegisterAsync(user, Phone("apple-1"), Ct)).Value;
        key.Pending.ShouldBeTrue("the site is not registered yet");
        (await One(user)).Problem.ShouldBe(NotificationErrors.PushNotRegistered);

        await RegisterSiteAsync();
        _h.Relay.Away = true;
        await _h.Keeper.RunOnceAsync(Ct);
        (await One(user)).Pending.ShouldBeTrue();
        (await _h.Phones.TellAsync(key.Id, Ct)).Error.Code.Value.ShouldBe(NotificationErrors.PushUnreachable);

        // With growing pauses: 1, 2, 4 … minutes, an hour at most.
        _h.Relay.Away = false;
        _h.Relay.Refusal = (HttpStatusCode.BadRequest, "relay.invalid");
        var tries = new List<int>();
        for (var hour = 0; hour < 5; hour++)
        {
            var before = _h.Relay.Count("/v1/tokens");
            for (var minute = 0; minute < 60; minute++)
            {
                _h.Clock.Advance(TimeSpan.FromMinutes(1));
                await _h.Keeper.RunOnceAsync(Ct);
            }

            tries.Add(_h.Relay.Count("/v1/tokens") - before);
        }

        tries[0].ShouldBeInRange(4, 6);
        (await One(user)).Problem.ShouldBe(NotificationErrors.PushPhoneInvalid);
        (await _h.Site.GetAsync(Ct))!.Problem.ShouldBeNull("one phone is not the site");
        tries[^1].ShouldBe(1);

        _h.Relay.Refusal = null;
        _h.Clock.Advance(TimeSpan.FromHours(1));
        await _h.Keeper.RunOnceAsync(Ct);
        var known = await One(user);
        (known.Id, known.Pending, known.Problem).ShouldBe((key.Id, false, null));
        _h.Relay.Phones.Values.ToList().ShouldBe(["apple-1"]);
    }

    [Fact]
    public async Task PSH_U_036_The_site_registers_with_a_code_and_its_phones_follow()
    {
        var by = _h.Users.Add("Admin");
        (await _h.Site.AskAsync<TokensCall, RenewAnswer>("/v1/tokens/renew", new TokensCall(["x"]), Ct)).Error.Code.Value.ShouldBe(NotificationErrors.PushNotRegistered);
        foreach (var (status, code, expected) in new[]
        {
            (HttpStatusCode.UnprocessableEntity, "relay.code.refused", NotificationErrors.PushCodeRefused),
            (HttpStatusCode.BadRequest, "relay.invalid", NotificationErrors.PushCodeRefused),
            (HttpStatusCode.Forbidden, "relay.licence.revoked", NotificationErrors.PushLicenceRevoked),
            (HttpStatusCode.Forbidden, "relay.site.disabled", NotificationErrors.PushSiteDisabled),
            (HttpStatusCode.Unauthorized, "relay.signature.clock", NotificationErrors.PushClock),
            (HttpStatusCode.Unauthorized, "relay.signature.refused", NotificationErrors.PushRefused),
            (HttpStatusCode.TooManyRequests, "relay.too_many_requests", NotificationErrors.PushUnreachable),
            (HttpStatusCode.BadGateway, "anything", NotificationErrors.PushUnreachable),
        })
        {
            _h.Relay.Refusal = (status, code);
            (await _h.Site.RegisterAsync("WPPUSH1.code", by, Ct)).Error.Code.Value.ShouldBe(expected, code);
        }

        (await _h.Site.GetAsync(Ct)).ShouldBeNull();
        (await _h.Site.RegisterAsync(" ", by, Ct)).Error.Code.Value.ShouldBe(NotificationErrors.PushCodeRefused);

        _h.Relay.Refusal = null;
        var site = (await _h.Site.RegisterAsync(" WPPUSH1.code\n", by, Ct)).Value;
        var asked = _h.Relay.Asked[^1];
        (asked.Address.Host, asked.Sender, asked.Body["code"]!.GetValue<string>()).ShouldBe(("first.example.com", "installation", "WPPUSH1.code"));
        site.Relays.Select(r => r.ToString()).ShouldBe(["https://push.example.com/", "https://push2.example.com/"], "nothing without encryption");
        _h.Audit.Records.ShouldContain(r => r.Action.Value == "notifications.push.registered");

        // From now on in the name of the site, and over the next address when the best one is away.
        var user = _h.Users.Add("Nadia");
        _h.Relay.Down.Add("push.example.com");
        (await _h.Phones.RegisterAsync(user, Phone("apple-1"), Ct)).Value.Pending.ShouldBeFalse();
        (_h.Relay.Asked[^1].Address.Host, _h.Relay.Asked[^1].Sender).ShouldBe(("push2.example.com", "site-1"));

        // The same site again, after the relay lost its phones: it asks which are still there.
        _h.Relay.Phones.Clear();
        await RegisterSiteAsync();
        await _h.Keeper.RunOnceAsync(Ct);
        _h.Relay.Phones.Values.ToList().ShouldBe(["apple-1"]);

        // Another site: the tokens of before are good for nothing.
        _h.Relay.SiteId = "site-2";
        _h.Relay.Phones.Clear();
        await RegisterSiteAsync();
        (await One(user)).Pending.ShouldBeTrue();
        await _h.Keeper.RunOnceAsync(Ct);
        (_h.Relay.Asked[^1].Sender, (await One(user)).Pending).ShouldBe(("site-2", false));
    }

    [Fact]
    public async Task PSH_U_037_A_phone_belongs_to_the_last_one_who_signed_in_with_it()
    {
        await RegisterSiteAsync();
        var (first, second) = (_h.Users.Add("Nadia"), _h.Users.Add("Karim"));
        var one = (await _h.Phones.RegisterAsync(first, Phone("apple-1"), Ct)).Value;
        var two = (await _h.Phones.RegisterAsync(second, Phone("apple-1"), Ct)).Value;
        (await _h.Phones.ListAsync(first, Ct)).ShouldBeEmpty();
        two.Id.ShouldNotBe(one.Id);
        two.Key.ShouldNotBe(one.Key);

        // With its number it stays the same phone, also with another token; the key is new each time.
        var again = (await _h.Phones.RegisterAsync(second, Phone("apple-2") with { Id = two.Id }, Ct)).Value;
        (again.Id, again.Key == two.Key).ShouldBe((two.Id, false));
        (await _h.Phones.RegisterAsync(second, Phone("apple-2"), Ct)).Value.Id.ShouldBe(two.Id);
        (await _h.Phones.RegisterAsync(first, Phone("apple-3") with { Id = two.Id }, Ct)).Value.Id.ShouldNotBe(two.Id, "the phone of somebody else");
        await _h.Keeper.RunOnceAsync(Ct);
        _h.Relay.Phones.Values.Order().ToList().ShouldBe(["apple-2", "apple-3"]);
        _h.Vault.Secrets.Count.ShouldBe(2);

        (await _h.Phones.RemoveAsync(first, two.Id, Ct)).ShouldBeFalse();
        (await _h.Phones.RemoveAsync(second, two.Id, Ct)).ShouldBeTrue();
        await _h.Keeper.RunOnceAsync(Ct);
        _h.Relay.Phones.Values.ToList().ShouldBe(["apple-3"]);

        for (var i = 1; i < PushPhones.PerUser; i++)
        {
            (await _h.Phones.RegisterAsync(first, Phone($"more-{i}"), Ct)).IsSuccess.ShouldBeTrue();
        }

        (await _h.Phones.RegisterAsync(first, Phone("too-many"), Ct)).Error.Code.Value.ShouldBe(NotificationErrors.PushTooManyPhones);
        foreach (var wrong in new[] { Phone(""), Phone("a b"), Phone("x") with { AppBundle = "" }, Phone("x") with { Language = "de" } })
        {
            (await _h.Phones.RegisterAsync(second, wrong, Ct)).Error.Code.Value.ShouldBe(NotificationErrors.PushPhoneInvalid);
        }
    }

    [Theory]
    [InlineData("deleted")]
    [InlineData("off")]
    [InlineData("expired")]
    public async Task PSH_U_038_The_phones_of_somebody_who_is_gone_leave_the_site_the_vault_and_the_relay(string how)
    {
        await RegisterSiteAsync();
        var (gone, stays) = (_h.Users.Add("Nadia"), _h.Users.Add("Karim"));
        await _h.Phones.RegisterAsync(gone, Phone("apple-1"), Ct);
        await _h.Phones.RegisterAsync(stays, Phone("apple-2"), Ct);
        await _h.Keeper.RunOnceAsync(Ct);
        _h.Relay.Phones.Count.ShouldBe(2);
        _h.Clock.Advance(PushPhones.JustRegistered);

        _h.Relay.Away = true;
        _h.Users.Change(gone, u => how switch
        {
            "deleted" => null,
            "off" => u with { Enabled = false },
            _ => u with { ValidUntil = _h.Clock.GetUtcNow() },
        });
        await _h.Keeper.RunOnceAsync(Ct);
        (await _h.Phones.ListAsync(gone, Ct)).ShouldBeEmpty();
        _h.Vault.Secrets.Count.ShouldBe(1);

        _h.Relay.Away = false;
        await _h.Keeper.RunOnceAsync(Ct);
        _h.Relay.Phones.Values.ToList().ShouldBe(["apple-2"], customMessage: "also when the relay was away at that time");
        (await _h.Phones.ListAsync(stays, Ct)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task PSH_U_039_Users_that_are_not_loaded_yet_keep_their_phones()
    {
        await RegisterSiteAsync();
        var user = _h.Users.Add("Nadia");
        await _h.Phones.RegisterAsync(user, Phone("apple-1"), Ct);
        _h.Users.Change(user, _ => null); // Nobody is known at all.
        await _h.Keeper.RunOnceAsync(Ct);
        (await _h.Phones.ListAsync(user, Ct)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task PSH_U_040_Every_week_the_relay_hears_that_a_phone_is_still_there()
    {
        await RegisterSiteAsync();
        var user = _h.Users.Add("Nadia");
        await _h.Phones.RegisterAsync(user, Phone("apple-1"), Ct);
        await _h.Phones.RegisterAsync(user, Phone("apple-2"), Ct);
        await _h.Keeper.RunOnceAsync(Ct);
        _h.Relay.Count("/v1/tokens/renew").ShouldBe(0);

        _h.Clock.Advance(PushPhones.RenewEvery);
        _h.Relay.Phones.Remove(_h.Relay.Phones.Single(p => p.Value == "apple-1").Key);
        await _h.Keeper.RunOnceAsync(Ct);
        await _h.Keeper.RunOnceAsync(Ct);
        _h.Relay.Count("/v1/tokens/renew").ShouldBe(1);
        _h.Relay.Phones.Values.Order().ToList().ShouldBe(["apple-1", "apple-2"], customMessage: "what the relay does not know any more is told again");
    }

    [Fact]
    public async Task PSH_U_041_The_site_knows_how_it_stands_with_the_relay()
    {
        await RegisterSiteAsync();
        await _h.Keeper.RunOnceAsync(Ct);
        (await _h.Site.GetAsync(Ct))!.Problem.ShouldBeNull();

        // It is seen without a message too.
        _h.Relay.Away = true;
        _h.Clock.Advance(PushKeeper.LookEvery);
        await _h.Keeper.RunOnceAsync(Ct);
        var since = _h.Clock.GetUtcNow();
        _h.Clock.Advance(TimeSpan.FromMinutes(3));
        await _h.Keeper.RunOnceAsync(Ct);
        var site = (await _h.Site.GetAsync(Ct))!;
        (site.Problem, site.ProblemSince).ShouldBe((NotificationErrors.PushUnreachable, since));
        _h.Relay.Away = false;
        await _h.Keeper.RunOnceAsync(Ct);
        (await _h.Site.GetAsync(Ct))!.Problem.ShouldBeNull();

        // What the relay says of the site stays until a signed call goes well: that it answers at all says nothing.
        _h.Relay.Refusal = (HttpStatusCode.Forbidden, "relay.licence.revoked");
        var user = _h.Users.Add("Nadia");
        await _h.Phones.RegisterAsync(user, Phone("apple-1"), Ct);
        for (var i = 0; i < 20; i++)
        {
            await _h.Phones.RegisterAsync(_h.Users.Add($"User {i}"), Phone($"other-{i}"), Ct);
        }

        _h.Clock.Advance(PushKeeper.LookEvery);
        await _h.Keeper.RunOnceAsync(Ct);
        (await _h.Site.GetAsync(Ct))!.Problem.ShouldBe(NotificationErrors.PushLicenceRevoked);
        var asked = _h.Relay.Asked.Count;
        for (var minute = 0; minute < 60; minute++)
        {
            _h.Clock.Advance(TimeSpan.FromMinutes(1));
            await _h.Keeper.RunOnceAsync(Ct);
        }

        (_h.Relay.Asked.Count - asked).ShouldBeInRange(1, 6, "a relay that refuses the site is asked seldom");
        _h.Relay.Refusal = null;
        await RegisterSiteAsync();
        await _h.Keeper.RunOnceAsync(Ct);
        (await _h.Site.GetAsync(Ct))!.Problem.ShouldBeNull();
        (await One(user)).Pending.ShouldBeFalse();

        // One phone too many is not about the site.
        _h.Relay.Refusal = (HttpStatusCode.Conflict, "relay.token.too_many");
        await _h.Phones.RegisterAsync(user, Phone("apple-2"), Ct);
        (await _h.Site.GetAsync(Ct))!.Problem.ShouldBeNull();
    }

    [Theory]
    [InlineData("relay.site.disabled", NotificationErrors.PushSiteDisabled)]
    [InlineData("relay.licence.revoked", NotificationErrors.PushLicenceRevoked)]
    public async Task PSH_U_044_A_refusal_stays_as_long_as_it_holds_and_no_longer(string refusal, string problem)
    {
        await RegisterSiteAsync();
        var user = _h.Users.Add("Nadia");
        await _h.Phones.RegisterAsync(user, Phone("apple-1"), Ct);
        _h.Relay.Refusal = (HttpStatusCode.Forbidden, refusal);
        var second = (await _h.Phones.RegisterAsync(user, Phone("apple-2"), Ct)).Value;
        await _h.Phones.RemoveAsync(user, second.Id, Ct);
        await _h.Phones.RemoveAsync(user, (await One(user)).Id, Ct);

        // No phone at all: nothing is pending and nothing is due.
        await RunForAsync(TimeSpan.FromMinutes(30));
        _h.Relay.Phones.ShouldBeEmpty("removing goes on");
        (await _h.Site.GetAsync(Ct))!.Problem.ShouldBe(problem, "that a phone could be removed says nothing about sending");

        // The relay was away for a while: that it answers again says nothing either.
        _h.Relay.Away = true;
        await RunForAsync(PushKeeper.LookEvery);
        (await _h.Site.GetAsync(Ct))!.Problem.ShouldBe(NotificationErrors.PushUnreachable);
        _h.Relay.Away = false;
        await _h.Keeper.RunOnceAsync(Ct);
        (await _h.Site.GetAsync(Ct))!.Problem.ShouldBe(problem);

        _h.Relay.Refusal = null;
        await RunForAsync(PushKeeper.RefusedEvery);
        (await _h.Site.GetAsync(Ct))!.Problem.ShouldBeNull();
    }

    [Fact]
    public async Task PSH_U_045_A_node_that_is_a_little_behind_does_not_remove_a_new_phone()
    {
        await RegisterSiteAsync();
        _h.Users.Add("Karim");
        var (created, switchedOn) = (UserId.New(), _h.Users.Add("Nadia"));
        _h.Users.Change(switchedOn, u => u with { Enabled = false });
        await _h.Phones.RegisterAsync(created, Phone("apple-1"), Ct);
        await _h.Phones.RegisterAsync(switchedOn, Phone("apple-2"), Ct);
        await RunForAsync(PushPhones.JustRegistered - TimeSpan.FromMinutes(1));
        (await _h.Phones.CountAsync(Ct)).All.ShouldBe(2);

        // One of them is known by now. The other one really is not there.
        _h.Users.Change(switchedOn, u => u with { Enabled = true });
        await RunForAsync(TimeSpan.FromMinutes(2));
        (await _h.Phones.ListAsync(created, Ct)).ShouldBeEmpty();
        (await _h.Phones.ListAsync(switchedOn, Ct)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task PSH_U_046_The_site_is_registered_also_when_the_audit_cannot_be_written()
    {
        _h.Audit.Fails = true;
        (await _h.Site.RegisterAsync("WPPUSH1.code", UserId.New(), Ct)).IsSuccess.ShouldBeTrue();
        (await _h.Site.GetAsync(Ct)).ShouldNotBeNull();
    }

    [Fact]
    public async Task PSH_U_042_Without_an_address_in_the_settings_nothing_is_asked()
    {
        foreach (var address in new[] { null, "", "http://push.example.com", "https://name:word@push.example.com" })
        {
            var options = Microsoft.Extensions.Options.Options.Create(new NotificationsOptions { Push = { RelayUrl = address } });
            using var client = new RelayClient(options, _h.Clock, _h.Relay, _h.Relay);
            var site = new PushSite(_h.Factory, client, _h.Config, _h.Audit, _h.Clock, NullLogger<PushSite>.Instance);
            site.Configured.ShouldBeFalse();
            (await site.RegisterAsync("WPPUSH1.code", UserId.New(), Ct)).Error.Code.Value.ShouldBe(NotificationErrors.PushNoRelay);
        }

        _h.Relay.Asked.ShouldBeEmpty();
    }

    public void Dispose() => _h.Dispose();

    private static PushPhoneRegistration Phone(string token) => new(PushPlatform.Apns, token, "com.example.watchpoint", "en");

    private async Task RunForAsync(TimeSpan duration)
    {
        for (var end = _h.Clock.GetUtcNow() + duration; _h.Clock.GetUtcNow() < end;)
        {
            _h.Clock.Advance(TimeSpan.FromMinutes(1));
            await _h.Keeper.RunOnceAsync(Ct);
        }
    }

    private async Task RegisterSiteAsync() => (await _h.Site.RegisterAsync("WPPUSH1.code", UserId.New(), Ct)).IsSuccess.ShouldBeTrue();

    private async Task<PushPhone> One(UserId user) => (await _h.Phones.ListAsync(user, Ct)).ShouldHaveSingleItem();
}
