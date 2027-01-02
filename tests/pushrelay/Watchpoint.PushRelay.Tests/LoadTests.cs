using System.Buffers.Text;
using System.Diagnostics;
using Shouldly;
using Xunit;
using static Watchpoint.PushRelay.Tests.TestSite;

namespace Watchpoint.PushRelay.Tests;

/// <summary>Many sites at the same time.</summary>
public sealed class LoadTests(RelayDatabase database)
{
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
        slowest.ShouldBeLessThan(TimeSpan.FromSeconds(25), "a node does not wait longer");
        (fake.Apple.Count, fake.Google.Count).ShouldBe((Sites * Calls * InACall / 2, Sites * Calls * InACall / 2));
        fake.Apple.Select(a => a.Headers["apns-id"]).Distinct().Count().ShouldBe(fake.Apple.Count);
    }
}
