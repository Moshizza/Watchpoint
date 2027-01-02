using System.Buffers.Text;
using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.PushRelay.Requests;
using Watchpoint.PushRelay.Tokens;
using Xunit;
using static Watchpoint.PushRelay.Tests.TestSite;

namespace Watchpoint.PushRelay.Tests;

/// <summary>The token of a phone against a relay token that works for one site (spec PSH §3.3).</summary>
public sealed class TokenTests(RelayDatabase database)
{
    [Fact]
    public async Task PSH_U_005_A_phone_gets_a_relay_token_and_its_own_is_not_readable_in_the_database()
    {
        await using var relay = await RelayHarness.StartAsync(database);
        var site = await relay.RegisteredAsync();
        var tokens = new[] { await site.AddPhoneAsync(Apple), await site.AddPhoneAsync(Google, "fcm") };

        var stored = await relay.WithDbAsync(db => db.Tokens.AsNoTracking().ToListAsync(RelayHarness.Ct));
        stored.Count.ShouldBe(2);
        var keys = relay.Services.GetRequiredService<RelayKeys>();
        foreach (var (token, device, platform) in new[] { (tokens[0], Apple, PushPlatform.Apns), (tokens[1], Google, PushPlatform.Fcm) })
        {
            var phone = stored.Single(t => t.Platform == platform);
            phone.Id.ShouldBe(TokenService.Hash(token));
            Encoding.UTF8.GetString(keys.Decrypt(phone.Encrypted, phone.Id)).ShouldBe(device);
            foreach (var column in new[] { phone.Id, phone.Lookup, phone.Encrypted })
            {
                Encoding.Latin1.GetString(column).ShouldNotContain(device);
            }
        }
    }

    [Fact]
    public async Task PSH_U_005_What_is_no_token_no_app_or_no_language_of_ours_is_refused()
    {
        await using var relay = await RelayHarness.StartAsync(database);
        var site = await relay.RegisteredAsync();
        foreach (var body in new object[]
        {
            new { platform = "apns", deviceToken = Google, appBundle = RelayHarness.App },
            new { platform = "apns", deviceToken = Apple + "/..", appBundle = RelayHarness.App },
            new { platform = "apns", deviceToken = Apple + "\n", appBundle = RelayHarness.App },
            new { platform = "fcm", deviceToken = "", appBundle = RelayHarness.App },
            new { platform = "fcm", deviceToken = new string('a', 4097), appBundle = RelayHarness.App },
            new { platform = "sms", deviceToken = Apple, appBundle = RelayHarness.App },
            new { platform = "apns", deviceToken = Apple, appBundle = "com.example.other" },
            new { platform = "apns", deviceToken = Apple, appBundle = RelayHarness.App, language = "de" },
            new { platform = "apns", deviceToken = Apple, appBundle = RelayHarness.App, userName = "x" },
            new { platform = "apns", appBundle = RelayHarness.App },
            "text"u8.ToArray(),
        })
        {
            (await RefusalAsync(site.SendAsync(HttpMethod.Post, "/v1/tokens", body))).ShouldBe((400, "relay.invalid"));
        }

        (await relay.WithDbAsync(db => db.Tokens.CountAsync(RelayHarness.Ct))).ShouldBe(0);
    }

    [Fact]
    public async Task PSH_U_006_A_relay_token_is_256_random_bits_and_the_phone_has_one_at_a_site()
    {
        await using var relay = await RelayHarness.StartAsync(database);
        var site = await relay.RegisteredAsync();
        var first = await site.AddPhoneAsync(Apple);
        relay.Time.Advance(TimeSpan.FromSeconds(1));
        var second = await site.AddPhoneAsync(Apple.ToUpperInvariant());

        Base64Url.DecodeFromChars(first).Length.ShouldBe(32);
        second.ShouldNotBe(first);
        (await site.UnknownAsync(first, second)).ShouldBe([first], "the phone registered again");
    }

    [Fact]
    public async Task PSH_U_006_A_site_has_no_more_phones_than_allowed()
    {
        await using var relay = await RelayHarness.StartAsync(database, new() { ["PushRelay:TokensPerSite"] = "1" });
        var site = await relay.RegisteredAsync();
        var phone = await site.AddPhoneAsync(Apple);
        (await RefusalAsync(site.SendAsync(HttpMethod.Post, "/v1/tokens", new { platform = "fcm", deviceToken = Google, appBundle = RelayHarness.App }))).ShouldBe((409, "relay.token.too_many"));
        (await site.UnknownAsync(phone)).ShouldBeEmpty();

        relay.Time.Advance(TimeSpan.FromSeconds(1));
        await site.AddPhoneAsync(Apple);
    }

    [Fact]
    public async Task PSH_U_007_A_removed_phone_is_gone_and_removing_it_again_is_no_failure()
    {
        await using var relay = await RelayHarness.StartAsync(database);
        var site = await relay.RegisteredAsync();
        var (removed, kept) = (await site.AddPhoneAsync(Apple), await site.AddPhoneAsync(Google, "fcm"));
        for (var i = 0; i < 2; i++)
        {
            (await site.RemoveAsync(removed, "unknown")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
            relay.Time.Advance(TimeSpan.FromSeconds(1));
        }

        (await site.UnknownAsync(removed, kept)).ShouldBe([removed]);
    }

    [Fact]
    public async Task PSH_U_008_A_relay_token_works_for_its_own_site_only()
    {
        await using var relay = await RelayHarness.StartAsync(database);
        var (site, other) = (await relay.RegisteredAsync(), await relay.RegisteredAsync());
        var phone = await site.AddPhoneAsync(Apple);
        var sameAtTheOther = await other.AddPhoneAsync(Apple);

        sameAtTheOther.ShouldNotBe(phone);
        (await other.RemoveAsync(phone)).StatusCode.ShouldBe(HttpStatusCode.NoContent, "as for any unknown token");
        (await other.UnknownAsync(phone, sameAtTheOther)).ShouldBe([phone]);
        (await site.UnknownAsync(phone)).ShouldBeEmpty("the other site removed nothing");
    }

    [Fact]
    public async Task PSH_U_026_A_phone_that_its_site_renews_stays_also_without_any_message()
    {
        await using var relay = await RelayHarness.StartAsync(database);
        var site = await relay.RegisteredAsync();
        var (renewed, forgotten) = (await site.AddPhoneAsync(Apple), await site.AddPhoneAsync(Google, "fcm"));
        var cleaning = relay.Services.GetRequiredService<Cleaning>();

        relay.Time.Advance(TimeSpan.FromDays(89));
        (await site.UnknownAsync(renewed)).ShouldBeEmpty();
        relay.Time.Advance(TimeSpan.FromDays(1));
        await cleaning.CleanAsync(RelayHarness.Ct);
        (await relay.WithDbAsync(db => db.Tokens.CountAsync(RelayHarness.Ct))).ShouldBe(2, "90 days are not over");

        relay.Time.Advance(TimeSpan.FromSeconds(1));
        await cleaning.CleanAsync(RelayHarness.Ct);
        (await site.UnknownAsync(renewed, forgotten)).ShouldBe([forgotten]);
    }

    [Fact]
    public async Task PSH_U_030_With_another_key_every_phone_is_unknown_so_that_its_site_registers_it_again()
    {
        await using var relay = await RelayHarness.StartAsync(database, new() { ["PushRelay:TokensPerSite"] = "1" });
        var site = await relay.RegisteredAsync();
        var before = await site.AddPhoneAsync(Apple);
        await using var changed = await relay.SecondAsync(new() { ["PushRelay:TokenKey"] = Convert.ToBase64String([.. Enumerable.Repeat((byte)7, 32)]), ["PushRelay:TokensPerSite"] = "1" });

        site.Relay = changed;
        (await site.UnknownAsync(before)).ShouldBe([before]);
        relay.Time.Advance(TimeSpan.FromSeconds(1));
        var after = await site.AddPhoneAsync(Apple);
        relay.Time.Advance(TimeSpan.FromSeconds(1));
        (await site.UnknownAsync(before, after)).ShouldBe([before]);

        site.Relay = relay;
        relay.Time.Advance(TimeSpan.FromSeconds(1));
        (await site.UnknownAsync(before, after)).ShouldBe([after], "an instance that has the old key still works with what it can read");
    }

    [Fact]
    public async Task PSH_U_026_A_renewal_or_removal_names_1_to_500_tokens()
    {
        await using var relay = await RelayHarness.StartAsync(database);
        var site = await relay.RegisteredAsync();
        foreach (var body in new object[] { new { relayTokens = Array.Empty<string>() }, new { relayTokens = Enumerable.Repeat("a", 501) }, new { relayTokens = new string?[] { null } }, new { } })
        {
            (await RefusalAsync(site.SendAsync(HttpMethod.Post, "/v1/tokens/renew", body))).ShouldBe((400, "relay.invalid"));
            (await RefusalAsync(site.SendAsync(HttpMethod.Post, "/v1/tokens/remove", body))).ShouldBe((400, "relay.invalid"));
        }

        (await site.UnknownAsync([.. Enumerable.Range(0, 500).Select(i => $"{i}")])).Length.ShouldBe(500);
    }
}
