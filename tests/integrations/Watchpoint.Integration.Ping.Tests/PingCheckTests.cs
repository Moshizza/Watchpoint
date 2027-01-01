using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Shouldly;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Ping.Checks;
using Watchpoint.Integration.Sdk.Net;
using Watchpoint.Integration.Testing.Fakes;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Values;
using Xunit;

namespace Watchpoint.Integration.Ping.Tests;

/// <summary>An <see cref="ISecureHttp"/> that records the options and answers with a scripted handler.</summary>
internal sealed class RecordingHttp(Func<HttpRequestMessage, HttpResponseMessage> respond) : ISecureHttp
{
    public List<HttpClientOptions> Options { get; } = [];

    public List<HttpRequestMessage> Requests { get; } = [];

    public HttpClient CreateClient(HttpClientOptions options)
    {
        Options.Add(options);
        return new HttpClient(new Handler(this, respond)) { BaseAddress = options.BaseAddress };
    }

    private sealed class Handler(RecordingHttp owner, Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            owner.Requests.Add(request);
            return Task.FromResult(respond(request));
        }
    }
}

internal sealed class FixedProbe(DateTimeOffset? notAfter) : ICertificateProbe
{
    public int Calls { get; private set; }

    public ValueTask<DateTimeOffset?> GetNotAfterAsync(string host, int port, TimeSpan timeout, CancellationToken ct)
    {
        Calls++;
        return ValueTask.FromResult(notAfter);
    }
}

public sealed class PingCheckTests
{
    private static PingTarget Target(CheckKind kind, string address, int? port = null, int samples = 3, HttpOptions? http = null) =>
        new("t", "t", kind, address, port, TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(500), samples, 3, 2,
            TimeSpan.FromMilliseconds(200), 20, null, kind == CheckKind.Http ? http ?? HttpOptions.Default : null);

    private static IcmpCheck Icmp(FakeEcho echo) => new(echo, echo, TestTime.CreateProvider(), TimeSpan.Zero);

    [Fact]
    public async Task PING_U_007_Icmp_median_rtt_loss_and_dns_failure()
    {
        var echo = new FakeEcho();
        echo.Replies.Enqueue(new EchoReply(true, 30));
        echo.Replies.Enqueue(new EchoReply(false, 0));
        echo.Replies.Enqueue(new EchoReply(true, 10));
        echo.Replies.Enqueue(new EchoReply(true, 20));

        var result = await Icmp(echo).RunAsync(Target(CheckKind.Icmp, "10.0.0.1", samples: 4), CancellationToken.None);

        (result.Success, result.TimeMs, result.LossPercent).ShouldBe((true, 20d, 25d));
        IcmpCheck.Aggregate(4, [10, 30], 1).TimeMs.ShouldBe(20);
        IcmpCheck.Aggregate(3, [], 1).ShouldSatisfyAllConditions(r => r.Success.ShouldBeFalse(), r => r.LossPercent.ShouldBe(100));

        echo.Hosts["sw.example.test"] = [IPAddress.Parse("10.0.0.2")];
        (await Icmp(echo).RunAsync(Target(CheckKind.Icmp, "sw.example.test", samples: 1), CancellationToken.None)).Success.ShouldBeTrue();

        var dns = await Icmp(echo).RunAsync(Target(CheckKind.Icmp, "missing.example.test"), CancellationToken.None);
        (dns.Success, dns.Error, dns.LossPercent).ShouldBe((false, IcmpCheck.DnsError, 100d));

        echo.NotPermitted = true;
        (await Icmp(echo).RunAsync(Target(CheckKind.Icmp, "10.0.0.1"), CancellationToken.None)).Error.ShouldBe(IcmpCheck.NotPermittedError);
    }

    [Fact]
    public async Task PING_U_008_Tcp_success_refused_and_timeout()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var accept = listener.AcceptSocketAsync(TestContext.Current.CancellationToken);

        var ok = await new TcpCheck().RunAsync(Target(CheckKind.Tcp, "127.0.0.1", port), CancellationToken.None);
        ok.Success.ShouldBeTrue();
        ok.TimeMs.ShouldNotBeNull();
        using (var accepted = await accept)
        {
            var buffer = new byte[1];
            (await accepted.ReceiveAsync(buffer, SocketFlags.None, TestContext.Current.CancellationToken)).ShouldBe(0, "graceful close (FIN)");
        }

        listener.Stop();
        var refused = await new TcpCheck().RunAsync(Target(CheckKind.Tcp, "127.0.0.1", port), CancellationToken.None);
        (refused.Success, refused.Error).ShouldBe((false, TcpCheck.RefusedError));

        var hanging = new TcpCheck((_, _, ct) => new ValueTask(Task.Delay(Timeout.InfiniteTimeSpan, TimeProvider.System, ct)));
        var timeout = await hanging.RunAsync(Target(CheckKind.Tcp, "10.0.0.1", 80), CancellationToken.None);
        (timeout.Success, timeout.Error).ShouldBe((false, TcpCheck.TimeoutError));
    }

    [Fact]
    public async Task PING_U_030_An_http_body_is_traced_with_headers_and_secret_masked_and_only_while_tracing()
    {
        const string secret = "s3cr3t-header-value";
        var http = new RecordingHttp(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("healthy, you sent Bearer " + secret + " and literal-key-123") });
        var secrets = new TestSecretAccessor(new Dictionary<string, string> { [HttpCheck.SecretField] = secret });
        var tracing = false;
        var check = new HttpCheck(http, secrets, new FixedProbe(null), TestTime.CreateProvider()) { Tracing = () => tracing };
        var target = Target(CheckKind.Http, "http://service.test/health", null) with
        {
            Http = HttpOptions.Default with
            {
                Headers = new Dictionary<string, string> { ["Authorization"] = "Bearer {{secret}}", ["X-Key"] = "literal-key-123" },
                ContentMatch = "healthy",
                ContentRegex = new Regex("healthy", RegexOptions.None, TimeSpan.FromMilliseconds(100)),
            },
        };

        (await check.RunAsync(target, CancellationToken.None)).Excerpt.ShouldBeNull();
        tracing = true;
        var excerpt = (await check.RunAsync(target, CancellationToken.None)).Excerpt.ShouldNotBeNull();

        excerpt.ShouldContain("healthy, you sent *** and ***");
        excerpt.ShouldNotContain("s3cr3t");
    }

    [Fact]
    public async Task PING_U_010_Http_content_match_on_first_64KB_with_regex_timeout()
    {
        var body = new string('x', HttpCheck.MaxBody) + "MARKER";
        var http = new RecordingHttp(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("status: healthy " + body) });
        var check = new HttpCheck(http, new TestSecretAccessor(), new FixedProbe(null), TestTime.CreateProvider());
        HttpOptions Match(string pattern, string method = "GET") =>
            HttpOptions.Default with { Method = method, ContentMatch = pattern, ContentRegex = new Regex(pattern, RegexOptions.None, TimeSpan.FromMilliseconds(100)) };

        var matched = await check.RunAsync(Target(CheckKind.Http, "http://h.test/", http: Match("healthy") with { AllowHttp = true }), CancellationToken.None);
        (matched.Success, matched.StatusCode, matched.ContentMatched).ShouldBe((true, 200, true));

        using var beyond = new HttpCheck(http, new TestSecretAccessor(), new FixedProbe(null), TestTime.CreateProvider());
        var notMatched = await beyond.RunAsync(Target(CheckKind.Http, "http://h.test/", http: Match("MARKER") with { AllowHttp = true }), CancellationToken.None);
        (notMatched.Success, notMatched.ContentMatched).ShouldBe((true, false), "only the first 64 KB are read; a mismatch degrades");

        using var head = new HttpCheck(http, new TestSecretAccessor(), new FixedProbe(null), TestTime.CreateProvider());
        (await head.RunAsync(Target(CheckKind.Http, "http://h.test/", http: Match("MARKER", "HEAD") with { AllowHttp = true }), CancellationToken.None))
            .ContentMatched.ShouldBeNull("HEAD ignores contentMatch");

        var evil = new Regex("^(a+)+$", RegexOptions.None, TimeSpan.FromMilliseconds(100));
        HttpCheck.Matches(evil, new string('a', 5000) + "!").ShouldBeFalse("a regex timeout counts as not matched");

        var wrongStatus = new HttpCheck(new RecordingHttp(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)), new TestSecretAccessor(),
            new FixedProbe(null), TestTime.CreateProvider());
        var failed = await wrongStatus.RunAsync(Target(CheckKind.Http, "http://h.test/", http: HttpOptions.Default with { AllowHttp = true }), CancellationToken.None);
        (failed.Success, failed.StatusCode, failed.Error).ShouldBe((false, 503, HttpCheck.StatusError));
    }

    [Fact]
    public async Task PING_U_011_Http_certificate_expiry_days_probed_at_most_hourly()
    {
        var time = TestTime.CreateProvider();
        var probe = new FixedProbe(time.GetUtcNow().AddDays(10).AddHours(1));
        using var check = new HttpCheck(new RecordingHttp(_ => new HttpResponseMessage(HttpStatusCode.OK)), new TestSecretAccessor(), probe, time);
        var target = Target(CheckKind.Http, "https://h.test/");

        (await check.RunAsync(target, CancellationToken.None)).CertificateDays.ShouldBe(10);
        time.Advance(TimeSpan.FromMinutes(30));
        (await check.RunAsync(target, CancellationToken.None)).CertificateDays.ShouldBe(10);
        probe.Calls.ShouldBe(1);
        time.Advance(TimeSpan.FromHours(1));
        (await check.RunAsync(target, CancellationToken.None)).CertificateDays.ShouldBe(9);
        probe.Calls.ShouldBe(2);

        (await check.RunAsync(Target(CheckKind.Http, "http://h.test/", http: HttpOptions.Default with { AllowHttp = true }) with { Id = "plain" }, CancellationToken.None))
            .CertificateDays.ShouldBeNull("no certificate on plain http");
    }

    [Fact]
    public async Task PING_U_036_A_certificate_without_the_name_of_the_address_has_its_own_error()
    {
        using var check = new HttpCheck(new RecordingHttp(_ => throw new HttpRequestException("failed", new ServerNameException("10.0.0.1"))),
            new TestSecretAccessor(), new FixedProbe(null), TestTime.CreateProvider());

        var result = await check.RunAsync(Target(CheckKind.Http, "https://10.0.0.1/"), CancellationToken.None);

        (result.Success, result.Error).ShouldBe((false, HttpCheck.TlsNameError));
    }

    [Fact]
    public async Task PING_U_012_Tls_modes_are_passed_to_ISecureHttp_and_the_header_secret_is_never_logged()
    {
        const string secret = "s3cr3t-token-value";
        var http = new RecordingHttp(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        await using var h = await PingHarness.CreateAsync(
            new
            {
                targets = new object[]
                {
                    new { id = "pin", kind = "http", address = "https://a.test/x", http = new { tls = new { mode = "pin", pinSha256 = "AbC=" }, headers = new Dictionary<string, string> { ["Authorization"] = "Bearer {{secret}}", ["X-Site"] = "north" } } },
                    new { id = "ca", kind = "http", address = "https://b.test:8443/", http = new { tls = new { mode = "customCa", customCaPem = "-----BEGIN CERTIFICATE-----" } } },
                    new { id = "sys", kind = "http", address = "http://c.test/", http = new { allowHttp = true } },
                },
            },
            checks: (context, check, echo) => new PingCheckSet
            {
                Icmp = check,
                Tcp = check,
                Echo = echo,
                Resolver = echo,
                Http = new HttpCheck(http, context.Secrets, new FixedProbe(null), context.FakeTime),
            },
            secrets: new Dictionary<string, string> { [HttpCheck.SecretField] = secret });
        await h.StartAsync();

        foreach (var id in new[] { "pin", "ca", "sys" })
        {
            (await h.Connector.ExecuteAsync(new Abstractions.Model.ConnectorCommand(Guid.NewGuid(),
                new Abstractions.Model.DeviceHandle(new Abstractions.Model.DeviceKey(PingConnector.ServerNativeId, id), "net.http-endpoint", "1.0.0",
                    new Dictionary<string, WpValue>(), []), PingConnector.RefreshCommand, new Dictionary<string, WpValue>(), DateTimeOffset.MaxValue, 1,
                Abstractions.Model.CommandPriority.Normal), CancellationToken.None)).Outcome.ShouldBe(Abstractions.Model.CommandOutcome.Succeeded);
        }

        http.Options.Select(o => (o.BaseAddress.ToString(), o.PinnedPublicKeySha256, o.CustomCaPem is not null, o.AllowHttp, o.Timeout)).ShouldBe(
        [
            ("https://a.test/", "AbC=", false, false, TimeSpan.FromSeconds(2)),
            ("https://b.test:8443/", null, true, false, TimeSpan.FromSeconds(2)),
            ("http://c.test/", null, false, true, TimeSpan.FromSeconds(2)),
        ]);
        var request = http.Requests[0];
        request.Headers.Authorization!.ToString().ShouldBe("Bearer " + secret);
        request.Headers.GetValues("X-Site").ShouldBe(["north"]);
        h.Values("pin", "net.httpCheck.lastError").ShouldBe([WpValue.String(HttpCheck.StatusError)]);
        h.Logs.Entries.ShouldNotBeEmpty();
        h.Logs.Entries.ShouldAllBe(e => !e.RenderedMessage.Contains(secret, StringComparison.Ordinal));
        h.Context.Sink.Properties.ShouldAllBe(p => !p.Value.ToString().Contains(secret, StringComparison.Ordinal));
    }

    [Fact]
    public async Task PING_U_012_Missing_header_secret_fails_the_check_without_a_request()
    {
        var http = new RecordingHttp(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var check = new HttpCheck(http, new TestSecretAccessor(), new FixedProbe(null), TestTime.CreateProvider());
        var options = HttpOptions.Default with { Headers = new Dictionary<string, string> { ["Authorization"] = "Bearer {{secret}}" } };

        var result = await check.RunAsync(Target(CheckKind.Http, "https://a.test/", http: options), CancellationToken.None);

        (result.Success, result.Error).ShouldBe((false, HttpCheck.SecretMissingError));
        http.Requests.ShouldBeEmpty();
        Encoding.UTF8.GetByteCount(result.Error!).ShouldBeLessThan(200);
    }
}
