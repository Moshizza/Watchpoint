using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.PushRelay.Push;
using Watchpoint.PushRelay.Requests;
using Watchpoint.PushRelay.Sites;
using Xunit;
using static Watchpoint.PushRelay.Tests.TestSite;

namespace Watchpoint.PushRelay.Tests;

/// <summary>A node hands messages over (spec PSH §3.6 to §3.8).</summary>
public sealed class PushTests(RelayDatabase database)
{
    [Fact]
    public async Task PSH_U_018_A_phone_that_is_gone_is_removed_and_one_that_the_relay_does_not_have_is_said_apart()
    {
        await using var fake = await FakeProviders.StartAsync();
        await using var relay = await RelayHarness.StartAsync(database, fake.Settings());
        var (site, other) = (await relay.RegisteredAsync(), await relay.RegisteredAsync());
        var (gone, good, notOurs) = (await site.AddPhoneAsync(Apple), await site.AddPhoneAsync(Google, "fcm"), await other.AddPhoneAsync(Apple));
        fake.AnswerOfApple = FakeProviders.Says(410, new { reason = "Unregistered" });

        (await site.PushAsync(Message(gone), Message(good), Message("unknown"), Message(notOurs))).ShouldBe(["invalidToken apns.Unregistered", "sent", "unknownToken", "unknownToken"]);
        (await site.PushAsync(Message(gone))).ShouldBe(["unknownToken"]);
        fake.Apple.Count.ShouldBe(1);
        (await other.UnknownAsync(notOurs)).ShouldBeEmpty("the same phone at another site");
    }

    [Fact]
    public async Task PSH_U_018_With_another_key_a_phone_is_unknown()
    {
        await using var fake = await FakeProviders.StartAsync();
        await using var relay = await RelayHarness.StartAsync(database, fake.Settings());
        var site = await relay.RegisteredAsync();
        var phone = await site.AddPhoneAsync(Apple);
        await using var changed = await relay.SecondAsync(fake.Settings(("PushRelay:TokenKey", Convert.ToBase64String([.. Enumerable.Repeat((byte)7, 32)]))));
        site.Relay = changed;
        (await site.PushAsync(Message(phone))).ShouldBe(["unknownToken"]);
    }

    [Fact]
    public async Task PSH_U_019_A_critical_message_goes_when_the_quota_of_the_others_is_used_up()
    {
        await using var fake = await FakeProviders.StartAsync();
        var settings = fake.Settings(("PushRelay:Quota:PerMinute", "2"), ("PushRelay:Quota:PerDay", "3"), ("PushRelay:Quota:CriticalPerMinute", "2"));
        await using var relay = await RelayHarness.StartAsync(database, settings);
        await using var second = await relay.SecondAsync(settings);
        var (site, other) = (await relay.RegisteredAsync(), await relay.RegisteredAsync());
        var (phone, phoneOfOther) = (await site.AddPhoneAsync(Apple), await other.AddPhoneAsync(Apple));

        (await site.PushAsync(Message(phone, "normal"), Message(phone, "high"), Message(phone, "normal"), Message(phone, "critical")))
            .ShouldBe(["sent", "sent", "throttled relay.quota", "sent"], "the less urgent one waits");
        site.Relay = second;
        (await site.PushAsync(Message(phone, "high"), Message(phone, "critical"))).ShouldBe(["throttled relay.quota", "sent"], "both instances count together");
        (await site.PushAsync(Message(phone, "critical"))).ShouldBe(["throttled relay.quota"], "a stolen key is no licence to send without end");
        (await other.PushAsync(Message(phoneOfOther))).ShouldBe(["sent"]);

        relay.Time.Advance(TimeSpan.FromMinutes(1));
        (await site.PushAsync(Message(phone), Message(phone), Message(phone, "critical"))).ShouldBe(["sent", "throttled relay.quota", "sent"], "the day has three");
        relay.Time.Advance(TimeSpan.FromDays(1));
        (await site.PushAsync(Message(phone), Message(phone))).ShouldBe(["sent", "sent"]);
    }

    [Fact]
    public async Task PSH_U_019_What_is_not_sent_to_anybody_uses_no_quota_and_the_counts_are_forgotten()
    {
        await using var fake = await FakeProviders.StartAsync();
        await using var relay = await RelayHarness.StartAsync(database, fake.Settings(("PushRelay:Quota:PerMinute", "1")));
        var site = await relay.RegisteredAsync();
        var phone = await site.AddPhoneAsync(Apple);
        (await site.PushAsync(Message("unknown"), Message(phone))).ShouldBe(["unknownToken", "sent"]);

        var cleaning = relay.Services.GetRequiredService<Cleaning>();
        async Task<int> KeptAsync()
        {
            await cleaning.CleanAsync(RelayHarness.Ct);
            return await relay.WithDbAsync(db => db.QuotaUses.CountAsync(RelayHarness.Ct));
        }

        (await KeptAsync()).ShouldBe(2);
        relay.Time.Advance(TimeSpan.FromMinutes(4));
        (await KeptAsync()).ShouldBe(1, "the day stays for the staff");
        relay.Time.Advance(TimeSpan.FromDays(32));
        (await KeptAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task PSH_U_019_A_site_that_the_staff_switched_off_is_told_so_until_it_is_on_again()
    {
        await using var fake = await FakeProviders.StartAsync();
        await using var relay = await RelayHarness.StartAsync(database, fake.Settings());
        var (site, other) = (await relay.RegisteredAsync(), await relay.RegisteredAsync());
        var (phone, phoneOfOther) = (await site.AddPhoneAsync(Apple), await other.AddPhoneAsync(Apple));
        await site.PushAsync(Message(phone));

        (await CommandAsync(relay, site.Id, "off")).ShouldContain("off since");
        var push = new { messages = new[] { Message(phone, "critical") } };
        (await RefusalAsync(site.SendAsync(HttpMethod.Post, "/v1/push", push))).ShouldBe((403, "relay.site.disabled"));
        (await RefusalAsync(site.RegisterAsync(relay.Code(site)))).ShouldBe((403, "relay.site.disabled"), "a new code does not switch it on");
        (await other.PushAsync(Message(phoneOfOther))).ShouldBe(["sent"]);
        var ofDeletedPerson = await other.AddPhoneAsync(Google, "fcm");
        await CommandAsync(relay, other.Id, "off");
        (await other.RemoveAsync(ofDeletedPerson)).StatusCode.ShouldBe(System.Net.HttpStatusCode.NoContent, "a person who is deleted leaves the relay all the same");
        (await CommandAsync(relay, other.Id)).ShouldContain(", 1 phones");

        var said = await CommandAsync(relay, site.Id, "on");
        said.ShouldContain(": on, 1 phones");
        said.ShouldContain("2027-03-01 others 1");
        (await site.PushAsync(Message(phone))).ShouldBe(["sent"]);

        (await SiteSwitch.RunAsync(relay.Services, [Guid.NewGuid().ToString(), "off"], TextWriter.Null, RelayHarness.Ct)).ShouldBeFalse();
        (await SiteSwitch.RunAsync(relay.Services, [site.Id, "maybe"], TextWriter.Null, RelayHarness.Ct)).ShouldBeFalse();
    }

    [Fact]
    public void PSH_U_020_Every_text_is_there_in_every_language()
    {
        foreach (var (kind, priority) in from kind in Enum.GetValues<PushKind>() from priority in Enum.GetValues<PushPriority>() select (kind, priority))
        {
            var texts = GeneralTexts.Languages.Select(language => GeneralTexts.Of(kind, priority, language)).ToList();
            texts.ShouldBeUnique();
            texts[2].ShouldContain(c => c >= '\u0600' && c <= '\u06FF');
        }

        GeneralTexts.Of(PushKind.Alarm, PushPriority.Critical, "en").ShouldNotBe(GeneralTexts.Of(PushKind.Alarm, PushPriority.High, "en"));
    }

    [Theory]
    [InlineData("en", "New critical alarm")]
    [InlineData("fr", "Nouvelle alarme critique")]
    [InlineData("ar", "إنذار حرج جديد")]
    public async Task PSH_U_020_A_phone_gets_the_text_in_its_language(string language, string text)
    {
        await using var fake = await FakeProviders.StartAsync();
        await using var relay = await RelayHarness.StartAsync(database, fake.Settings());
        var site = await relay.RegisteredAsync();
        await site.PushAsync(Message(await site.AddPhoneAsync(Apple, language: language), "critical"), Message(await site.AddPhoneAsync(Google, "fcm", language), "critical"));
        fake.Apple.Single().Body.GetProperty("aps").GetProperty("alert").GetProperty("body").GetString().ShouldBe(text);
        fake.Google.Single().Body.GetProperty("message").GetProperty("data").GetProperty("text").GetString().ShouldBe(text);
    }

    [Fact]
    public async Task PSH_U_024_The_log_has_no_token_and_nothing_of_a_message_also_when_sending_fails()
    {
        await using var fake = await FakeProviders.StartAsync();
        await using var relay = await RelayHarness.StartAsync(database, fake.Settings());
        var site = await relay.RegisteredAsync();
        var phones = new[] { await site.AddPhoneAsync(Apple), await site.AddPhoneAsync(Google, "fcm") };
        Dictionary<string, object>[] Messages() => [.. phones.Select(phone =>
        {
            var message = Message(phone, "critical");
            (message["encrypted"], message["collapseKey"]) = ("ZW5jcnlwdGVk", "collapse-key");
            return message;
        })];

        var ids = new List<string>();
        async Task SendAsync()
        {
            var messages = Messages();
            ids.AddRange(messages.Select(m => m["id"].ToString()!));
            await site.PushAsync(messages);
        }

        await SendAsync();
        fake.AnswerOfApple = fake.AnswerOfGoogle = FakeProviders.Says(500, new { reason = $"sent to {Apple}", error = new { status = $"sent to {Google}" } });
        await SendAsync();
        fake.AnswerOfApple = fake.AnswerOfGoogle = (http, _) =>
        {
            http.Abort();
            return Task.CompletedTask;
        };
        await SendAsync();
        await site.RemoveAsync(phones);

        var log = relay.Log.All;
        log.ShouldContain("2 of 2 messages handed over");
        log.ShouldContain("apns.500");
        log.ShouldContain("fcm.unreachable");
        foreach (var secret in new[] { Apple, Google, "ZW5jcnlwdGVk", "collapse-key", "New critical alarm", "google-1", FakeProviders.Account }.Concat(phones).Concat(ids).Concat(fake.Apple.Select(a => a.Token)))
        {
            log.ShouldNotContain(secret);
        }
    }

    [Fact]
    public async Task PSH_U_032_The_longest_message_fits_at_Apple_and_Google_and_a_longer_one_is_said_to_be_too_long()
    {
        await using var fake = await FakeProviders.StartAsync();
        await using var relay = await RelayHarness.StartAsync(database, fake.Settings(("PushRelay:Apns:CriticalAlertApps:0", RelayHarness.App)));
        var site = await relay.RegisteredAsync();
        var phones = new[] { await site.AddPhoneAsync(Apple, language: "ar"), await site.AddPhoneAsync(Google, "fcm", "ar") };
        Dictionary<string, object> Long(string phone, int length)
        {
            var message = Message(phone, "critical", "alarmChanged");
            (message["encrypted"], message["collapseKey"]) = (new string('a', length), new string('k', 64));
            return message;
        }

        (await site.PushAsync([.. phones.Select(p => Long(p, 3072)), Long(phones[0], 3073)])).ShouldBe(["sent", "sent", "tooLong"]);
        fake.Apple.Single().Bytes.ShouldBeLessThanOrEqualTo(4096);
        System.Text.Encoding.UTF8.GetByteCount(fake.Google.Single().Body.GetProperty("message").GetProperty("data").GetRawText()).ShouldBeLessThanOrEqualTo(4096);
    }

    [Fact]
    public async Task PSH_U_033_When_an_answer_is_lost_the_node_hears_error_and_the_message_keeps_its_id()
    {
        await using var fake = await FakeProviders.StartAsync();
        await using var relay = await RelayHarness.StartAsync(database, fake.Settings());
        var site = await relay.RegisteredAsync();
        var message = Message(await site.AddPhoneAsync(Apple));
        var good = Message(await site.AddPhoneAsync(Google, "fcm"));
        fake.AnswerOfApple = (http, _) =>
        {
            http.Abort();
            return Task.CompletedTask;
        };
        (await site.PushAsync(message, good)).ShouldBe(["error apns.unreachable", "sent"]);

        fake.AnswerOfApple = (_, _) => Task.CompletedTask;
        (await site.PushAsync(message)).ShouldBe(["sent"]);
        fake.Apple.Select(a => a.Headers["apns-id"]).Distinct().ShouldBe([message["id"].ToString()]);
    }

    [Fact]
    public async Task PSH_U_033_A_provider_that_does_not_answer_holds_nobody_up_for_long()
    {
        await using var fake = await FakeProviders.StartAsync();
        await using var relay = await RelayHarness.StartAsync(database, fake.Settings());
        var site = await relay.RegisteredAsync();
        var (silent, good) = (await site.AddPhoneAsync(Apple), await site.AddPhoneAsync(Google, "fcm"));
        var arrived = new SemaphoreSlim(0);
        fake.AnswerOfApple = async (http, _) =>
        {
            arrived.Release();
            var over = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var left = http.RequestAborted.Register(over.SetResult);
            await over.Task;
        };

        // The metrics say when the other provider is done; before that the time must not go on.
        var googleIsDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var metrics = new MeterListener();
        var factory = relay.Services.GetRequiredService<IMeterFactory>();
        metrics.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Name == "pushrelay.provider.duration" && instrument.Meter.Scope == factory)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        metrics.SetMeasurementEventCallback<double>((_, _, tags, _) =>
        {
            if (tags.ToArray().Any(tag => tag is { Key: "platform", Value: "fcm" }))
            {
                googleIsDone.TrySetResult();
            }
        });
        metrics.Start();

        // More than are sent at once: the second part waits for the first one, and both for the limit of the call.
        var push = site.PushAsync([.. Enumerable.Range(0, 120).Select(_ => Message(silent)), Message(good)]);
        await googleIsDone.Task.WaitAsync(RelayHarness.Ct);
        for (var round = 0; round < 2; round++)
        {
            for (var i = 0; i < 50; i++)
            {
                await arrived.WaitAsync(RelayHarness.Ct);
            }

            relay.Time.Advance(TimeSpan.FromSeconds(10));
        }

        var answers = await push;
        answers[..120].ShouldAllBe(a => a == "error apns.noAnswer");
        answers[120].ShouldBe("sent");
    }

    [Fact]
    public async Task PSH_U_033_Without_the_keys_of_Apple_and_Google_the_node_hears_so()
    {
        await using var relay = await RelayHarness.StartAsync(database);
        var site = await relay.RegisteredAsync();
        (await site.PushAsync(Message(await site.AddPhoneAsync(Apple)), Message(await site.AddPhoneAsync(Google, "fcm")))).ShouldBe(["error apns.notSetUp", "error fcm.notSetUp"]);
    }

    [Fact]
    public async Task PSH_U_034_A_call_that_is_none_is_refused_as_a_whole()
    {
        await using var fake = await FakeProviders.StartAsync();
        await using var relay = await RelayHarness.StartAsync(database, fake.Settings());
        var site = await relay.RegisteredAsync();
        var phone = await site.AddPhoneAsync(Apple);
        object With(string name, object value)
        {
            var message = Message(phone);
            message[name] = value;
            return new { messages = new[] { Message(phone), message } };
        }

        foreach (var body in new[]
        {
            new { },
            new { messages = Array.Empty<object>() },
            new { messages = new object?[] { null } },
            new { messages = Enumerable.Repeat(Message(phone), 501) },
            With("id", "1"),
            With("kind", "other"),
            With("priority", 1),
            With("ttlSeconds", -1),
            With("ttlSeconds", 28 * 24 * 3600 + 1),
            With("collapseKey", new string('k', 65)),
            With("collapseKey", "a b"),
            With("encrypted", "not base64url!"),
            With("title", "Door forced"),
        })
        {
            (await RefusalAsync(site.SendAsync(HttpMethod.Post, "/v1/push", body))).ShouldBe((400, "relay.invalid"));
        }

        fake.Apple.ShouldBeEmpty();
        (await site.PushAsync([.. Enumerable.Range(0, 500).Select(_ => Message(phone))])).ShouldAllBe(a => a == "sent");
    }

    private static async Task<string> CommandAsync(RelayHarness relay, params string[] args)
    {
        await using var output = new StringWriter();
        (await SiteSwitch.RunAsync(relay.Services, args, output, RelayHarness.Ct)).ShouldBeTrue();
        return output.ToString();
    }
}
