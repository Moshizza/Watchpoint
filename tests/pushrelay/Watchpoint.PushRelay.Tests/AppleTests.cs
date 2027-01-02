using System.Security.Cryptography;
using System.Text.Json;
using Shouldly;
using Xunit;
using static Watchpoint.PushRelay.Tests.TestSite;

namespace Watchpoint.PushRelay.Tests;

/// <summary>What Apple gets, and what its answers mean (spec PSH §3.6).</summary>
public sealed class AppleTests(RelayDatabase database)
{
    [Fact]
    public async Task PSH_U_009_A_message_is_an_alert_that_the_phone_can_replace()
    {
        await using var apple = await FakeProviders.StartAsync();
        await using var relay = await RelayHarness.StartAsync(database, apple.Settings());
        var site = await relay.RegisteredAsync();
        var message = Message(await site.AddPhoneAsync(Apple));
        message["encrypted"] = "c2VjcmV0";

        (await site.PushAsync(message)).ShouldBe(["sent"]);
        var arrived = apple.Apple.ShouldHaveSingleItem();
        arrived.Path.ShouldBe($"/3/device/{Apple}");
        arrived.Headers["apns-topic"].ShouldBe(RelayHarness.App);
        arrived.Headers["apns-push-type"].ShouldBe("alert");
        arrived.Headers["apns-id"].ShouldBe(message["id"].ToString());
        arrived.Headers["authorization"].ShouldStartWith("bearer ");
        var aps = arrived.Body.GetProperty("aps");
        aps.GetProperty("alert").GetProperty("body").GetString().ShouldBe("New alarm");
        aps.GetProperty("mutable-content").GetInt32().ShouldBe(1);
        var ours = arrived.Body.GetProperty("wp");
        ours.GetProperty("site").GetString().ShouldBe(site.Id);
        ours.GetProperty("id").GetString().ShouldBe(message["id"].ToString());
        ours.GetProperty("encrypted").GetString().ShouldBe("c2VjcmV0");
    }

    [Theory]
    [InlineData("critical", "10", "time-sensitive")]
    [InlineData("high", "10", "time-sensitive")]
    [InlineData("normal", "5", "active")]
    public async Task PSH_U_010_The_priority_decides_how_urgent_it_is_for_Apple(string priority, string header, string level)
    {
        await using var apple = await FakeProviders.StartAsync();
        await using var relay = await RelayHarness.StartAsync(database, apple.Settings());
        var site = await relay.RegisteredAsync();
        (await site.PushAsync(Message(await site.AddPhoneAsync(Apple), priority))).ShouldBe(["sent"]);

        var arrived = apple.Apple.ShouldHaveSingleItem();
        arrived.Headers["apns-priority"].ShouldBe(header);
        arrived.Body.GetProperty("aps").GetProperty("interruption-level").GetString().ShouldBe(level);
        arrived.Body.GetProperty("aps").GetProperty("sound").GetString().ShouldBe("default");
    }

    [Fact]
    public async Task PSH_U_010_Only_a_critical_message_to_an_app_with_the_right_sounds_on_a_silent_phone()
    {
        await using var apple = await FakeProviders.StartAsync();
        await using var relay = await RelayHarness.StartAsync(database, apple.Settings(("PushRelay:Apns:CriticalAlertApps:0", RelayHarness.App)));
        var site = await relay.RegisteredAsync();
        var phone = await site.AddPhoneAsync(Apple);
        await site.PushAsync(Message(phone, "critical"));
        await site.PushAsync(Message(phone, "high"));

        var levels = apple.Apple.Select(a => a.Body.GetProperty("aps")).ToList();
        levels[0].GetProperty("interruption-level").GetString().ShouldBe("critical");
        levels[0].GetProperty("sound").GetProperty("critical").GetInt32().ShouldBe(1);
        levels[1].GetProperty("interruption-level").GetString().ShouldBe("time-sensitive");
        levels[1].GetProperty("sound").ValueKind.ShouldBe(JsonValueKind.String);
    }

    [Fact]
    public async Task PSH_U_011_Apple_keeps_a_message_as_long_as_the_node_says_and_a_newer_one_takes_its_place()
    {
        await using var apple = await FakeProviders.StartAsync();
        await using var relay = await RelayHarness.StartAsync(database, apple.Settings());
        var site = await relay.RegisteredAsync();
        var (kept, once) = (Message(await site.AddPhoneAsync(Apple)), Message(""));
        kept["collapseKey"] = "abc_-9";
        once["relayToken"] = kept["relayToken"];
        once["ttlSeconds"] = 0;
        await site.PushAsync(kept);
        var at = relay.Time.GetUtcNow().ToUnixTimeSeconds();
        await site.PushAsync(once);

        var arrived = apple.Apple.ToList();
        arrived[0].Headers["apns-collapse-id"].ShouldBe("abc_-9");
        arrived[0].Headers["apns-expiration"].ShouldBe($"{at + 3600}");
        arrived[1].Headers.ShouldNotContainKey("apns-collapse-id");
        arrived[1].Headers["apns-expiration"].ShouldBe("0");
    }

    [Fact]
    public async Task PSH_U_012_The_token_for_Apple_is_signed_with_our_key_and_used_for_45_minutes()
    {
        await using var apple = await FakeProviders.StartAsync();
        await using var relay = await RelayHarness.StartAsync(database, apple.Settings());
        var site = await relay.RegisteredAsync();
        var phone = await site.AddPhoneAsync(Apple);
        await site.PushAsync([.. Enumerable.Range(0, 20).Select(_ => Message(phone))]);
        relay.Time.Advance(TimeSpan.FromMinutes(44));
        await site.PushAsync(Message(phone));
        apple.Apple.Select(a => a.Token).Distinct().Count().ShouldBe(1);

        relay.Time.Advance(TimeSpan.FromMinutes(1));
        await site.PushAsync(Message(phone));
        var tokens = apple.Apple.Select(a => a.Token).Distinct().ToList();
        tokens.Count.ShouldBe(2);
        foreach (var token in tokens)
        {
            var (header, claims, content, signature) = FakeProviders.Open(token);
            header.GetProperty("alg").GetString().ShouldBe("ES256");
            header.GetProperty("kid").GetString().ShouldBe(FakeProviders.AppleKeyId);
            claims.GetProperty("iss").GetString().ShouldBe(FakeProviders.TeamId);
            apple.AppleKey.VerifyData(content, signature, HashAlgorithmName.SHA256).ShouldBeTrue();
        }

        FakeProviders.Open(tokens[1]).Claims.GetProperty("iat").GetInt64().ShouldBe(relay.Time.GetUtcNow().ToUnixTimeSeconds());
    }

    [Fact]
    public async Task PSH_U_012_A_token_that_Apple_calls_old_is_made_anew_and_the_message_goes()
    {
        await using var apple = await FakeProviders.StartAsync();
        await using var relay = await RelayHarness.StartAsync(database, apple.Settings());
        var site = await relay.RegisteredAsync();
        var phone = await site.AddPhoneAsync(Apple);
        await site.PushAsync(Message(phone));
        var old = apple.Apple.Single().Token;
        apple.AnswerOfApple = (http, one) => one.Token == old ? FakeProviders.Says(403, new { reason = "ExpiredProviderToken" })(http, one) : Task.CompletedTask;

        (await site.PushAsync(Message(phone), Message(phone))).ShouldBe(["sent", "sent"]);
        apple.Apple.Select(a => a.Token).Distinct().Count().ShouldBe(2, "one new token for both");

        apple.AnswerOfApple = FakeProviders.Says(403, new { reason = "ExpiredProviderToken" });
        (await site.PushAsync(Message(phone))).ShouldBe(["error apns.ExpiredProviderToken"]);
    }

    [Theory]
    [InlineData(400, "BadDeviceToken", "error apns.BadDeviceToken", true)] // With the wrong address of Apple in the settings, every phone.
    [InlineData(403, "InvalidProviderToken", "error apns.InvalidProviderToken", true)]
    [InlineData(410, "Unregistered", "invalidToken apns.Unregistered", false)]
    [InlineData(429, "TooManyRequests", "throttled apns.TooManyRequests", true)]
    [InlineData(503, "Shutdown", "error apns.Shutdown", true)]
    [InlineData(500, "not one word", "error apns.500", true)]
    public async Task PSH_U_013_The_answers_of_Apple(int status, string reason, string result, bool known)
    {
        await using var apple = await FakeProviders.StartAsync();
        await using var relay = await RelayHarness.StartAsync(database, apple.Settings());
        var site = await relay.RegisteredAsync();
        var phone = await site.AddPhoneAsync(Apple);
        apple.AnswerOfApple = FakeProviders.Says(status, new { reason });

        (await site.PushAsync(Message(phone))).ShouldBe([result]);
        (await site.UnknownAsync(phone)).ShouldBe(known ? [] : [phone]);
    }

    [Fact]
    public async Task PSH_U_013_A_phone_that_registered_after_Apple_missed_it_is_not_gone()
    {
        await using var apple = await FakeProviders.StartAsync();
        await using var relay = await RelayHarness.StartAsync(database, apple.Settings());
        var site = await relay.RegisteredAsync();
        var phone = await site.AddPhoneAsync(Apple);
        apple.AnswerOfApple = FakeProviders.Says(410, new { reason = "Unregistered", timestamp = relay.Time.GetUtcNow().AddMinutes(-1).ToUnixTimeMilliseconds() });

        (await site.PushAsync(Message(phone))).ShouldBe(["error apns.Unregistered"]);
        (await site.UnknownAsync(phone)).ShouldBeEmpty();
    }
}
