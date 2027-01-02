using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.PushRelay.Requests;
using Xunit;
using static Watchpoint.PushRelay.Tests.TestSite;

namespace Watchpoint.PushRelay.Tests;

/// <summary>The portal says that a licence was taken back (spec PSH §3.9).</summary>
public sealed class RevocationTests(RelayDatabase database)
{
    [Fact]
    public async Task PSH_U_035_The_sites_of_a_licence_that_was_taken_back_lose_their_phones_and_hear_the_reason()
    {
        await using var fake = await FakeProviders.StartAsync();
        await using var relay = await RelayHarness.StartAsync(database, fake.Settings());
        var (site, other) = (await relay.RegisteredAsync(), new TestSite(relay) { LicenceId = "WP-2027-0002" });
        await other.RegisteredAsync(relay.Code(other));
        var (phone, phoneOfOther) = (await site.AddPhoneAsync(Apple), await other.AddPhoneAsync(Apple));
        var old = relay.Code(site);
        relay.Time.Advance(TimeSpan.FromSeconds(1));
        (await relay.Portal().RevokeAsync(RelayHarness.Licence)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await RefusalAsync(site.SendAsync(HttpMethod.Post, "/v1/push", new { messages = new[] { Message(phone) } }))).ShouldBe((403, "relay.licence.revoked"));
        (await RefusalAsync(site.RegisterAsync(old))).ShouldBe((403, "relay.licence.revoked"));
        (await site.RemoveAsync(phone)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await relay.WithDbAsync(db => db.Tokens.CountAsync(RelayHarness.Ct))).ShouldBe(1);
        (await other.PushAsync(Message(phoneOfOther))).ShouldBe(["sent"]);

        // The code of a site that had not registered yet is no way around it.
        var late = new TestSite(relay);
        (await RefusalAsync(late.RegisterAsync(relay.Code(late, age: TimeSpan.FromDays(1))))).ShouldBe((403, "relay.licence.revoked"));
    }

    [Fact]
    public async Task PSH_U_035_A_code_for_a_later_licence_lets_the_site_in_again_and_the_same_word_again_changes_nothing()
    {
        await using var relay = await RelayHarness.StartAsync(database);
        var site = await relay.RegisteredAsync();
        var (id, at) = (site.Id, relay.Time.GetUtcNow());
        relay.Time.Advance(TimeSpan.FromMinutes(1));
        await relay.Portal().RevokeAsync(RelayHarness.Licence, at);
        await site.RegisteredAsync(relay.Code(site));
        site.Id.ShouldBe(id);
        var phone = await site.AddPhoneAsync(Apple);

        // The portal did not hear the answer and says it again.
        relay.Time.Advance(TimeSpan.FromMinutes(1));
        (await relay.Portal().RevokeAsync(RelayHarness.Licence, at)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await site.UnknownAsync(phone)).ShouldBeEmpty();
    }

    [Fact]
    public async Task PSH_U_035_Only_the_portal_can_say_it_and_every_request_counts_once()
    {
        await using var relay = await RelayHarness.StartAsync(database);
        var site = await relay.RegisteredAsync();
        (await RefusalAsync(site.RevokeAsync(RelayHarness.Licence))).ShouldBe((401, "relay.signature.refused"));
        (await RefusalAsync(new TestSite(relay) { Id = RelayHarness.PortalKeyId }.RevokeAsync(RelayHarness.Licence))).ShouldBe((401, "relay.signature.refused"));
        (await RefusalAsync(relay.Portal().RevokeAsync(""))).ShouldBe((400, "relay.invalid"));

        relay.Time.Advance(TimeSpan.FromSeconds(1));
        var portal = relay.Portal();
        (await portal.RevokeAsync("LIC-9")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await RefusalAsync(portal.RevokeAsync("LIC-9"))).ShouldBe((401, "relay.signature.refused"), "sent again as it was");
        (await site.AddPhoneAsync(Apple)).ShouldNotBeEmpty();
    }

    [Fact]
    public async Task PSH_U_035_After_90_days_the_site_is_forgotten_but_not_one_that_the_staff_switched_off()
    {
        await using var relay = await RelayHarness.StartAsync(database);
        _ = await relay.RegisteredAsync();
        var off = await relay.RegisteredAsync();
        await relay.WithDbAsync(db => db.Sites.Where(s => s.Id == Guid.Parse(off.Id)).ExecuteUpdateAsync(s => s.SetProperty(x => x.DisabledAt, relay.Time.GetUtcNow()), RelayHarness.Ct));
        relay.Time.Advance(TimeSpan.FromSeconds(1));
        await relay.Portal().RevokeAsync(RelayHarness.Licence);
        relay.Time.Advance(TimeSpan.FromDays(90));
        var cleaning = relay.Services.GetRequiredService<Cleaning>();
        await cleaning.CleanAsync(RelayHarness.Ct);
        (await relay.WithDbAsync(db => db.Sites.CountAsync(RelayHarness.Ct))).ShouldBe(2);

        relay.Time.Advance(TimeSpan.FromSeconds(1));
        await cleaning.CleanAsync(RelayHarness.Ct);
        (await relay.WithDbAsync(db => db.Sites.Select(s => s.Id).ToListAsync(RelayHarness.Ct))).ShouldBe([Guid.Parse(off.Id)]);
        (await relay.WithDbAsync(db => db.RevokedLicences.CountAsync(RelayHarness.Ct))).ShouldBe(0);
    }
}
