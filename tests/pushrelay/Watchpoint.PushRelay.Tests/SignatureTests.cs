using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Watchpoint.Licensing.Format;
using Watchpoint.PushRelay.Requests;
using Xunit;
using static Watchpoint.PushRelay.Tests.TestSite;

namespace Watchpoint.PushRelay.Tests;

/// <summary>Every request of a site is signed, for this one time (spec PSH §3.2).</summary>
public sealed class SignatureTests(RelayDatabase database)
{
    private const string Renew = "/v1/tokens/renew";
    private static readonly object _body = new { relayTokens = new[] { "a" } };

    [Fact]
    public void PSH_U_002_What_is_signed_is_written_down()
    {
        // The node signs with the same code; this value keeps a change of it from going unnoticed.
        Encoding.UTF8.GetString(PushRelaySignature.Content("POST", "/v1/push", "site", 1_800_000_000_123, "{}"u8)).ShouldBe(
            "watchpoint-push-relay/1\nPOST\n/v1/push\nsite\n1800000000123\n44136fa355b3678a1146ad16f7e8649e94fb4fc21fe77e8310c060f61caaff8a");
    }

    [Fact]
    public async Task PSH_U_002_A_request_counts_with_its_own_signature_only()
    {
        await using var relay = await RelayHarness.StartAsync(database);
        var site = await relay.RegisteredAsync();
        var other = await relay.RegisteredAsync();

        HttpRequestMessage Changed(Action<HttpRequestMessage> change)
        {
            var request = site.Request(HttpMethod.Post, Renew, _body);
            change(request);
            return request;
        }

        void Header(HttpRequestMessage request, string name, string? value)
        {
            request.Headers.Remove(name);
            if (value is not null)
            {
                request.Headers.TryAddWithoutValidation(name, value);
            }
        }

        foreach (var (what, request) in new (string, HttpRequestMessage)[]
        {
            ("another body", Changed(r => r.Content = new StringContent("""{"relayTokens":["b"]}"""))),
            ("another path", Changed(r => r.RequestUri = new Uri("/v1/tokens", UriKind.Relative))),
            ("a query", Changed(r => r.RequestUri = new Uri(Renew + "?a=b", UriKind.Relative))),
            ("another site", Changed(r => Header(r, "X-Wp-Site", other.Id))),
            ("no site", Changed(r => Header(r, "X-Wp-Site", null))),
            ("an unknown site", Changed(r => Header(r, "X-Wp-Site", Guid.NewGuid().ToString()))),
            ("another time", Changed(r => Header(r, "X-Wp-Ts", (relay.Time.GetUtcNow().ToUnixTimeMilliseconds() + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)))),
            ("no time", Changed(r => Header(r, "X-Wp-Ts", null))),
            ("a time that is none", Changed(r => Header(r, "X-Wp-Ts", "9223372036854775807"))),
            ("no signature", Changed(r => Header(r, "X-Wp-Sig", null))),
            ("a signature that is none", Changed(r => Header(r, "X-Wp-Sig", "AAAA"))),
            ("another signature", Changed(r => Header(r, "X-Wp-Sig", Convert.ToBase64String(new byte[64])))),
        })
        {
            (await RefusalAsync(site.SendAsync(request))).ShouldBe((401, "relay.signature.refused"), what);
        }

        (await site.SendAsync(Changed(_ => { }))).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task PSH_U_003_A_request_is_good_for_five_minutes_before_and_after_its_time()
    {
        await using var relay = await RelayHarness.StartAsync(database);
        var site = await relay.RegisteredAsync();
        foreach (var (seconds, good) in new[] { (-301, false), (-300, true), (300, true), (301, false) })
        {
            var answer = site.SendAsync(site.Request(HttpMethod.Post, Renew, _body, offset: TimeSpan.FromSeconds(seconds)));
            if (good)
            {
                (await answer).StatusCode.ShouldBe(HttpStatusCode.OK, $"{seconds}");
            }
            else
            {
                (await RefusalAsync(answer)).ShouldBe((401, "relay.signature.clock"), $"{seconds}");
            }
        }
    }

    [Fact]
    public async Task PSH_U_004_A_request_counts_once_in_every_region_and_as_long_as_its_time_is_good()
    {
        await using var relay = await RelayHarness.StartAsync(database);
        await using var second = await relay.SecondAsync();
        var site = await relay.RegisteredAsync();

        // The longest that a request can be good: signed by a clock that is five minutes ahead.
        var at = relay.Time.GetUtcNow();
        HttpRequestMessage Same() => site.Request(HttpMethod.Post, Renew, _body, offset: at + TimeSpan.FromMinutes(5) - relay.Time.GetUtcNow());

        (await site.SendAsync(Same())).StatusCode.ShouldBe(HttpStatusCode.OK);
        foreach (var instance in new[] { relay, second })
        {
            site.Relay = instance;
            (await RefusalAsync(site.SendAsync(Same()))).ShouldBe((401, "relay.signature.refused"));
        }

        relay.Time.Advance(TimeSpan.FromMinutes(10));
        await relay.Services.GetRequiredService<Cleaning>().CleanAsync(RelayHarness.Ct);
        (await RefusalAsync(site.SendAsync(Same()))).ShouldBe((401, "relay.signature.refused"));

        relay.Time.Advance(TimeSpan.FromMinutes(2));
        await relay.Services.GetRequiredService<Cleaning>().CleanAsync(RelayHarness.Ct);
        (await relay.WithDbAsync(db => db.TakenRequests.CountAsync(RelayHarness.Ct))).ShouldBe(0, "nothing is kept longer than needed");
        (await RefusalAsync(site.SendAsync(Same()))).ShouldBe((401, "relay.signature.clock"));
    }

    [Fact]
    public async Task PSH_U_004_The_same_request_at_the_same_moment_counts_once()
    {
        await using var relay = await RelayHarness.StartAsync(database);
        await using var second = await relay.SecondAsync();
        var site = await relay.RegisteredAsync();
        var answers = await Task.WhenAll(Enumerable.Range(0, 8).Select(async i =>
        {
            using var client = (i % 2 == 0 ? relay : second).Client();
            return (await client.SendAsync(site.Request(HttpMethod.Post, Renew, _body), RelayHarness.Ct)).StatusCode;
        }));
        answers.Count(a => a == HttpStatusCode.OK).ShouldBe(1);
        answers.Count(a => a == HttpStatusCode.Unauthorized).ShouldBe(7);
    }
}
