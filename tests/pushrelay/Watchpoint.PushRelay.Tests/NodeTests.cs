using System.Buffers.Text;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Shouldly;
using Watchpoint.Kernel.Ids;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Contracts.Push;
using Xunit;
using static Watchpoint.PushRelay.Tests.TestSite;

namespace Watchpoint.PushRelay.Tests;

/// <summary>The node and the relay together, and many sites at the same time (spec PSH §3, §4).</summary>
public sealed class NodeTests(RelayDatabase database)
{
    [Fact]
    public async Task PSH_I_001_From_an_alarm_in_the_node_to_Apple_and_Google()
    {
        await using var fake = await FakeProviders.StartAsync();
        await using var relay = await RelayHarness.StartAsync(database, fake.Settings());
        await using var node = await Node.StartAsync(database, relay);

        // Two phones before the site is registered: they wait, and are told with the registration.
        var iphone = (await node.Phones.RegisterAsync(Node.User, new PushPhoneRegistration(PushPlatform.Apns, Apple, RelayHarness.App, "fr"), RelayHarness.Ct)).Value;
        var android = (await node.Phones.RegisterAsync(Node.User, new PushPhoneRegistration(PushPlatform.Fcm, Google, RelayHarness.App, "ar"), RelayHarness.Ct)).Value;
        (iphone.Pending, android.Pending).ShouldBe((true, true));
        (await node.Push.RegisterAsync(relay.Code(node.Site), UserId.New(), RelayHarness.Ct)).IsSuccess.ShouldBeTrue();

        // An alarm arrives at both, and only the phones can read it.
        await node.SendAsync("Porte forcée - باب");
        (await node.OutcomesAsync()).ShouldBe(["Sent"]);
        var (apple, google) = (fake.Apple.ShouldHaveSingleItem(), fake.Google.ShouldHaveSingleItem());
        foreach (var arrived in new[] { apple, google })
        {
            foreach (var said in new[] { "forc", "Door 1", "HQ", "Nadia", "Karim", Node.User.ToString() })
            {
                arrived.Body.GetRawText().ShouldNotContain(said, Case.Sensitive);
            }
        }

        foreach (var (phone, ours) in new[] { (iphone, apple.Body.GetProperty("wp")), (android, google.Body.GetProperty("message").GetProperty("data")) })
        {
            var read = Open(phone, ours);
            read.GetProperty("title").GetString().ShouldBe("[Critical] Porte forcée - باب");
            read.GetProperty("kind").GetString().ShouldBe("alarm.raised");
            read.GetRawText().ShouldNotContain("Karim");
        }

        // Apple has a bad minute: the message is there later, as the same one. Google says that the app is gone: so is the phone.
        var first = true;
        fake.AnswerOfApple = (http, arrived) => first && !(first = false) ? FakeProviders.Says(503, new { reason = "ServiceUnavailable" })(http, arrived) : Task.CompletedTask;
        fake.AnswerOfGoogle = FakeProviders.Says(404, FakeProviders.GoogleError("NOT_FOUND", "UNREGISTERED"));
        await node.SendAsync("Second");
        (await node.OutcomesAsync())[1].ShouldStartWith("Failed notifications.push.");
        (await node.Phones.ListAsync(Node.User, RelayHarness.Ct)).ShouldHaveSingleItem().Id.ShouldBe(iphone.Id);
        relay.Time.Advance(TimeSpan.FromMinutes(1));
        await node.Keeper.RunOnceAsync(RelayHarness.Ct);
        (await node.OutcomesAsync()).ShouldBe(["Sent", "Sent"]);
        fake.Apple.Skip(1).Select(a => a.Headers["apns-id"]).Distinct().Count().ShouldBe(1, "one message for the phone, however often it is sent");

        // The licence is taken back: the site knows why, and a new code lets it in again with its phone and what was still to be said.
        (await relay.Portal().RevokeAsync(RelayHarness.Licence)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await node.SendAsync("Third");
        (await node.OutcomesAsync())[2].ShouldBe($"Failed {NotificationErrors.PushLicenceRevoked}");
        relay.Time.Advance(TimeSpan.FromMinutes(1));
        (await node.Push.RegisterAsync(relay.Code(node.Site), UserId.New(), RelayHarness.Ct)).IsSuccess.ShouldBeTrue();
        await node.Keeper.RunOnceAsync(RelayHarness.Ct);
        (await node.OutcomesAsync()).ShouldBe(["Sent", "Sent", "Sent"]);
        Open(iphone, fake.Apple.Last().Body.GetProperty("wp")).GetProperty("title").GetString().ShouldBe("[Critical] Third");

        // Who signs out is told nothing more, and the relay forgets the phone.
        (await node.Phones.RemoveAsync(Node.User, iphone.Id, RelayHarness.Ct)).ShouldBeTrue();
        await node.Keeper.RunOnceAsync(RelayHarness.Ct);
        (await relay.WithDbAsync(db => Task.FromResult(db.Tokens.Count()))).ShouldBe(0);
    }

    [Fact]
    public async Task PSH_I_004_Ten_thousand_messages_in_a_minute_from_a_hundred_sites()
    {
        const int Sites = 100, Calls = 10, InACall = 10;
        await using var fake = await FakeProviders.StartAsync();
        await using var relay = await RelayHarness.StartAsync(database, fake.Settings());
        var sites = new List<(TestSite Site, string Phone)>();
        for (var i = 0; i < Sites; i++)
        {
            var site = await relay.RegisteredAsync();
            sites.Add((site, i % 2 == 0 ? await site.AddPhoneAsync(Apple) : await site.AddPhoneAsync(Google, "fcm")));
        }

        // As nodes send them: every site on its own, one call after the other, encrypted texts of the usual length.
        var encrypted = Base64Url.EncodeToString(new byte[600]);
        var (watch, refused, slowest) = (Stopwatch.StartNew(), 0, TimeSpan.Zero);
        await Parallel.ForEachAsync(sites, new ParallelOptions { MaxDegreeOfParallelism = Sites, CancellationToken = RelayHarness.Ct }, async (one, _) =>
        {
            for (var call = 0; call < Calls; call++)
            {
                var messages = Enumerable.Range(0, InACall).Select(_ => Message(one.Phone)).ToArray();
                Array.ForEach(messages, m => m["encrypted"] = encrypted);
                var began = watch.Elapsed;
                var results = await one.Site.PushAsync(messages);
                Interlocked.Add(ref refused, results.Count(r => r != "sent"));
                lock (sites)
                {
                    slowest = slowest > watch.Elapsed - began ? slowest : watch.Elapsed - began;
                }
            }
        });

        TestContext.Current.TestOutputHelper!.WriteLine($"{Sites * Calls * InACall} messages in {watch.Elapsed.TotalSeconds:F1} s, the slowest call {slowest.TotalSeconds:F1} s");
        refused.ShouldBe(0);
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromMinutes(1));
        slowest.ShouldBeLessThan(Watchpoint.Notifications.Internal.Channels.Push.RelayClient.Timeout, "a node does not wait longer");
        (fake.Apple.Count, fake.Google.Count).ShouldBe((Sites * Calls * InACall / 2, Sites * Calls * InACall / 2));
        fake.Apple.Select(a => a.Headers["apns-id"]).Distinct().Count().ShouldBe(fake.Apple.Count);
    }

    /// <summary>Reads a message as the app does it: only from what the spec says (PSH §4.4), with nothing of the node's code.</summary>
    private static JsonElement Open(PushPhoneKey phone, JsonElement ours)
    {
        var bytes = Base64Url.DecodeFromChars(ours.GetProperty("encrypted").GetString());
        bytes[0].ShouldBe((byte)1);
        var text = new byte[bytes.Length - 1 - 12 - 16];
        using var aes = new AesGcm(Base64Url.DecodeFromChars(phone.Key), 16);
        aes.Decrypt(bytes.AsSpan(1, 12), bytes.AsSpan(13, text.Length), bytes.AsSpan(13 + text.Length), text,
            Encoding.UTF8.GetBytes($"watchpoint-push/1\n{phone.Id:D}\n{ours.GetProperty("id").GetString()}"));
        return JsonSerializer.Deserialize<JsonElement>(text);
    }
}
