using System.Security.Cryptography;
using Shouldly;
using Xunit;
using static Watchpoint.PushRelay.Tests.TestSite;

namespace Watchpoint.PushRelay.Tests;

/// <summary>What Google gets, and what its answers mean (spec PSH §3.6).</summary>
public sealed class GoogleTests(RelayDatabase database)
{
    [Fact]
    public async Task PSH_U_014_A_message_is_data_for_the_app_and_none_takes_the_place_of_another_at_Google()
    {
        await using var google = await FakeProviders.StartAsync();
        await using var relay = await RelayHarness.StartAsync(database, google.Settings());
        var site = await relay.RegisteredAsync();
        var message = Message(await site.AddPhoneAsync(Google, "fcm"));
        message["collapseKey"] = "abc_-9";
        message["encrypted"] = "c2VjcmV0";

        (await site.PushAsync(message)).ShouldBe(["sent"]);
        var arrived = google.Google.ShouldHaveSingleItem();
        arrived.Path.ShouldBe($"/v1/projects/{FakeProviders.Project}/messages:send");
        var body = arrived.Body.GetProperty("message");
        body.GetProperty("token").GetString().ShouldBe(Google);
        body.TryGetProperty("notification", out _).ShouldBeFalse();
        var android = body.GetProperty("android");
        android.GetProperty("priority").GetString().ShouldBe("HIGH");
        android.GetProperty("ttl").GetString().ShouldBe("3600s");
        android.TryGetProperty("collapse_key", out _).ShouldBeFalse("Google keeps four of them for a phone that is away");
        var data = body.GetProperty("data");
        data.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()).ShouldBe(new Dictionary<string, string?>
        {
            ["site"] = site.Id,
            ["id"] = message["id"].ToString(),
            ["kind"] = "alarm",
            ["priority"] = "high",
            ["channel"] = "alarms",
            ["text"] = "New alarm",
            ["key"] = "abc_-9",
            ["encrypted"] = "c2VjcmV0",
        }, ignoreOrder: true);
    }

    [Fact]
    public async Task PSH_U_015_The_token_of_Google_is_asked_for_once_and_used_until_shortly_before_its_end()
    {
        await using var google = await FakeProviders.StartAsync();
        await using var relay = await RelayHarness.StartAsync(database, google.Settings());
        var site = await relay.RegisteredAsync();
        var phone = await site.AddPhoneAsync(Google, "fcm");
        await site.PushAsync([.. Enumerable.Range(0, 20).Select(_ => Message(phone))]);
        relay.Time.Advance(TimeSpan.FromMinutes(54));
        await site.PushAsync(Message(phone));
        google.Google.ShouldAllBe(a => a.Token == "google-1");

        var (header, claims, content, signature) = FakeProviders.Open(google.Assertions.ShouldHaveSingleItem());
        header.GetProperty("alg").GetString().ShouldBe("RS256");
        header.GetProperty("kid").GetString().ShouldBe("g1");
        claims.GetProperty("iss").GetString().ShouldBe(FakeProviders.Account);
        claims.GetProperty("scope").GetString().ShouldBe("https://www.googleapis.com/auth/firebase.messaging");
        claims.GetProperty("aud").GetString()!.ShouldEndWith("/token");
        (claims.GetProperty("exp").GetInt64() - claims.GetProperty("iat").GetInt64()).ShouldBe(3600);
        google.GoogleKey.VerifyData(content, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).ShouldBeTrue();

        relay.Time.Advance(TimeSpan.FromMinutes(1));
        await site.PushAsync(Message(phone));
        google.Google.Last().Token.ShouldBe("google-2");
    }

    [Fact]
    public async Task PSH_U_015_A_token_that_Google_does_not_take_is_asked_for_again_and_the_message_goes()
    {
        await using var google = await FakeProviders.StartAsync();
        await using var relay = await RelayHarness.StartAsync(database, google.Settings());
        var site = await relay.RegisteredAsync();
        var phone = await site.AddPhoneAsync(Google, "fcm");
        google.AnswerOfGoogle = (http, one) => one.Token == "google-1" ? FakeProviders.Says(401, FakeProviders.GoogleError("UNAUTHENTICATED"))(http, one) : Task.CompletedTask;
        (await site.PushAsync(Message(phone))).ShouldBe(["sent"]);
        google.Assertions.Count.ShouldBe(2);
    }

    [Fact]
    public async Task PSH_U_015_When_Google_gives_no_token_the_reason_says_so()
    {
        await using var google = await FakeProviders.StartAsync();
        await using var relay = await RelayHarness.StartAsync(database, google.Settings());
        var site = await relay.RegisteredAsync();
        var phone = await site.AddPhoneAsync(Google, "fcm");
        google.RefusesAccount = true;
        (await site.PushAsync(Message(phone))).ShouldBe(["error fcm.noToken"]);
        relay.Log.All.ShouldNotContain(FakeProviders.Account);

        google.RefusesAccount = false;
        (await site.PushAsync(Message(phone))).ShouldBe(["sent"]);
    }

    [Theory]
    [InlineData("alarm", "critical", "critical", "HIGH")]
    [InlineData("alarmChanged", "high", "alarms", "HIGH")]
    [InlineData("alarm", "normal", "info", "NORMAL")]
    [InlineData("notice", "high", "info", "HIGH")]
    public async Task PSH_U_016_Kind_and_priority_choose_the_channel_of_the_phone(string kind, string priority, string channel, string urgency)
    {
        await using var google = await FakeProviders.StartAsync();
        await using var relay = await RelayHarness.StartAsync(database, google.Settings());
        var site = await relay.RegisteredAsync();
        (await site.PushAsync(Message(await site.AddPhoneAsync(Google, "fcm"), priority, kind))).ShouldBe(["sent"]);
        var message = google.Google.ShouldHaveSingleItem().Body.GetProperty("message");
        message.GetProperty("data").GetProperty("channel").GetString().ShouldBe(channel);
        message.GetProperty("android").GetProperty("priority").GetString().ShouldBe(urgency);
    }

    [Theory]
    [InlineData(404, "NOT_FOUND", "UNREGISTERED", "invalidToken fcm.UNREGISTERED", false)]
    [InlineData(404, "NOT_FOUND", null, "error fcm.NOT_FOUND", true)] // The project is wrong, not the phone.
    [InlineData(400, "INVALID_ARGUMENT", "INVALID_ARGUMENT", "error fcm.INVALID_ARGUMENT", true)]
    [InlineData(403, "PERMISSION_DENIED", "SENDER_ID_MISMATCH", "error fcm.SENDER_ID_MISMATCH", true)]
    [InlineData(429, "RESOURCE_EXHAUSTED", "QUOTA_EXCEEDED", "throttled fcm.QUOTA_EXCEEDED", true)]
    [InlineData(503, "UNAVAILABLE", "UNAVAILABLE", "error fcm.UNAVAILABLE", true)]
    public async Task PSH_U_017_The_answers_of_Google(int status, string name, string? code, string result, bool known)
    {
        await using var google = await FakeProviders.StartAsync();
        await using var relay = await RelayHarness.StartAsync(database, google.Settings());
        var site = await relay.RegisteredAsync();
        var phone = await site.AddPhoneAsync(Google, "fcm");
        google.AnswerOfGoogle = FakeProviders.Says(status, FakeProviders.GoogleError(name, code));

        (await site.PushAsync(Message(phone))).ShouldBe([result]);
        (await site.UnknownAsync(phone)).ShouldBe(known ? [] : [phone]);
    }
}
