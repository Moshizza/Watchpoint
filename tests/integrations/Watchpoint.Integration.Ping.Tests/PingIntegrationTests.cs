using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Shouldly;
using Watchpoint.Integration.Ping.Checks;
using Watchpoint.Integration.Sdk.Net;
using Watchpoint.Integration.Testing.Fakes;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Values;
using Watchpoint.Testing.Net;
using Xunit;

namespace Watchpoint.Integration.Ping.Tests;

/// <summary>A Kestrel server with a plain endpoint and an HTTPS endpoint whose leaf certificate is issued by a test CA.</summary>
internal sealed class KestrelTarget : IAsyncDisposable
{
    // Built at run time: a fixture, not a credential (keeps the secret scanner quiet).
    public static readonly string Secret = string.Join("-", "fixture", "header", "value");

    private readonly WebApplication _app;

    private KestrelTarget(WebApplication app, X509Certificate2 ca, X509Certificate2 leaf, int httpPort, int httpsPort)
    {
        _app = app;
        Ca = ca;
        Leaf = leaf;
        HttpPort = httpPort;
        HttpsPort = httpsPort;
    }

    public X509Certificate2 Ca { get; }

    public X509Certificate2 Leaf { get; }

    public int HttpPort { get; }

    public int HttpsPort { get; }

    public string Pin => Convert.ToBase64String(SHA256.HashData(Leaf.PublicKey.ExportSubjectPublicKeyInfo()));

    public static async Task<KestrelTarget> StartAsync()
    {
        var (ca, leaf) = Certificates();
        var httpPort = TestPorts.Free();
        var httpsPort = TestPorts.Free();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Listen(IPAddress.Loopback, httpPort);
            k.Listen(IPAddress.Loopback, httpsPort, o => o.UseHttps(leaf));
        });
        var app = builder.Build();
        app.MapGet("/ok", () => "status: healthy");
        app.MapGet("/missing", () => Results.NotFound());
        app.MapGet("/auth", (HttpRequest r) => r.Headers.Authorization == "Bearer " + Secret ? Results.Ok("authorized") : Results.Unauthorized());
        await app.StartAsync();
        return new KestrelTarget(app, ca, leaf, httpPort, httpsPort);
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        Ca.Dispose();
        Leaf.Dispose();
    }

    private static (X509Certificate2 Ca, X509Certificate2 Leaf) Certificates()
    {
        var now = DateTimeOffset.UtcNow;
        using var caKey = RSA.Create(2048);
        var caRequest = new CertificateRequest("CN=Watchpoint Ping Test CA", caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        caRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        var ca = caRequest.CreateSelfSigned(now.AddDays(-1), now.AddDays(365));

        using var leafKey = RSA.Create(2048);
        var leafRequest = new CertificateRequest("CN=localhost", leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        san.AddDnsName("localhost");
        leafRequest.CertificateExtensions.Add(san.Build());
        leafRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var issued = leafRequest.Create(ca, now.AddDays(-1), now.AddDays(20).AddHours(1), [1, 2, 3, 4]);
        var leaf = X509CertificateLoader.LoadPkcs12(issued.CopyWithPrivateKey(leafKey).Export(X509ContentType.Pkcs12), null);
        return (ca, leaf);
    }
}

public sealed class PingIntegrationTests
{
    private static PingTarget Target(CheckKind kind, string address, int? port = null, int samples = 2, HttpOptions? http = null, string id = "t") =>
        new(id, id, kind, address, port, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(2), samples, 1, 1, TimeSpan.FromMilliseconds(500), 20, null,
            kind == CheckKind.Http ? http ?? HttpOptions.Default : null);

    private static HttpCheck Http() => new(SecureHttp.Instance, new TestSecretAccessor(new Dictionary<string, string> { [HttpCheck.SecretField] = KestrelTarget.Secret }),
        TlsCertificateProbe.Instance, TimeProvider.System);

    /// <summary>The clock of the machine; it notes how long each pause is to be.</summary>
    private sealed class RecordingTime : TimeProvider
    {
        private readonly ConcurrentQueue<TimeSpan> _pauses = new();

        public IReadOnlyCollection<TimeSpan> Pauses => _pauses;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _pauses.Enqueue(dueTime);
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }

    [Fact]
    public async Task PING_I_001_Icmp_against_localhost_and_an_unroutable_address()
    {
        var time = new RecordingTime();
        var icmp = new IcmpCheck(SystemEchoSender.Instance, DnsResolver.Instance, time, IcmpCheck.DefaultSpacing);
        if (!await icmp.PermittedAsync(CancellationToken.None))
        {
            Assert.Skip("ICMP is not permitted on this host (no unprivileged ICMP socket and no ping utility)");
        }

        var up = await icmp.RunAsync(Target(CheckKind.Icmp, "127.0.0.1", samples: 3), CancellationToken.None);
        (up.Success, up.LossPercent).ShouldBe((true, 0d));
        up.TimeMs!.Value.ShouldBeLessThan(100);

        // The pauses as asked for, not as measured: a timer counts whole milliseconds and may end a part of one early. What is measured is the whole round.
        time.Pauses.ShouldBe([TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(200)], "3 echos spaced 200 ms apart");
        up.ElapsedMs.ShouldBeGreaterThan(300);

        var localhost = await icmp.RunAsync(Target(CheckKind.Icmp, "localhost", samples: 1), CancellationToken.None);
        localhost.Success.ShouldBeTrue();

        var down = await icmp.RunAsync(Target(CheckKind.Icmp, "192.0.2.1", samples: 2) with { Timeout = TimeSpan.FromMilliseconds(300) }, CancellationToken.None);
        if (down.Success)
        {
            Assert.Skip("This host's network answers echo requests for TEST-NET-1 (sandboxed network); the unroutable case runs in CI");
        }

        (down.Success, down.LossPercent, down.Error).ShouldBe((false, 100d, IcmpCheck.TimeoutError));
    }

    [Fact]
    public async Task PING_I_002_Tcp_against_a_listener_and_a_closed_port_through_the_connector()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var open = ((IPEndPoint)listener.LocalEndpoint).Port;
        var closed = TestPorts.Free();

        using var context = new TestConnectorContext(PingHarness.Settings(new
        {
            defaults = new { downAfter = 1, upAfter = 1 },
            targets = new object[]
            {
                new { id = "open", kind = "tcp", address = "127.0.0.1", port = open },
                new { id = "closed", kind = "tcp", address = "127.0.0.1", port = closed },
            },
        }), TestTime.CreateProvider());
        await using var connector = new PingConnector();
        (await connector.InitializeAsync(context, CancellationToken.None)).IsSuccess.ShouldBeTrue();
        await connector.StartAsync(CancellationToken.None);
        await PingHarness.Eventually(() => context.Scheduler.Jobs.Count == 1);

        await context.Scheduler.TriggerAsync(TimeSpan.Zero, TestContext.Current.CancellationToken);
        context.FakeTime.Advance(TimeSpan.FromSeconds(15));
        await PingHarness.Eventually(() => context.Sink.DeviceHealths.Count(h => h.Connectivity != Connectivity.Unknown) == 2);

        context.Sink.DeviceHealths.Single(h => h.Device.NativeId == "open" && h.Connectivity != Connectivity.Unknown).Connectivity.ShouldBe(Connectivity.Online);
        context.Sink.DeviceHealths.Single(h => h.Device.NativeId == "closed" && h.Connectivity != Connectivity.Unknown).Connectivity.ShouldBe(Connectivity.Offline);
        context.Sink.Properties.ShouldContain(p => p.Device.NativeId == "open" && p.PropertyPath == "net.tcpCheck.connectTime");
        context.Sink.Events.Select(e => (e.Device.NativeId, e.EventPath)).ShouldBe([("closed", "net.tcpCheck.wentDown")]);
        await connector.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task PING_I_003_Http_status_ranges_and_content_match_against_Kestrel()
    {
        await using var server = await KestrelTarget.StartAsync();
        using var check = Http();
        var plain = HttpOptions.Default with { AllowHttp = true };
        string Url(string path) => $"http://127.0.0.1:{server.HttpPort}{path}";

        (await check.RunAsync(Target(CheckKind.Http, Url("/ok"), http: plain, id: "a"), CancellationToken.None)).StatusCode.ShouldBe(200);
        var missing = await check.RunAsync(Target(CheckKind.Http, Url("/missing"), http: plain, id: "b"), CancellationToken.None);
        (missing.Success, missing.StatusCode, missing.Error).ShouldBe((false, 404, HttpCheck.StatusError));
        var expected404 = plain with { ExpectedStatus = PingSettingsParser.ParseExpectedStatus("404")! };
        (await check.RunAsync(Target(CheckKind.Http, Url("/missing"), http: expected404, id: "c"), CancellationToken.None)).Success.ShouldBeTrue();

        var match = plain with { ContentMatch = "healthy", ContentRegex = new System.Text.RegularExpressions.Regex("healthy") };
        (await check.RunAsync(Target(CheckKind.Http, Url("/ok"), http: match, id: "d"), CancellationToken.None)).ContentMatched.ShouldBe(true);
        var noMatch = plain with { ContentMatch = "broken", ContentRegex = new System.Text.RegularExpressions.Regex("broken") };
        (await check.RunAsync(Target(CheckKind.Http, Url("/ok"), http: noMatch, id: "e"), CancellationToken.None)).ContentMatched.ShouldBe(false);

        var auth = plain with { Headers = new Dictionary<string, string> { ["Authorization"] = "Bearer {{secret}}" } };
        (await check.RunAsync(Target(CheckKind.Http, Url("/auth"), http: auth, id: "f"), CancellationToken.None)).StatusCode.ShouldBe(200);
        (await check.RunAsync(Target(CheckKind.Http, Url("/auth"), http: plain, id: "g"), CancellationToken.None)).StatusCode.ShouldBe(401);
    }

    [Fact]
    public async Task PING_I_003_Https_with_a_test_certificate_pin_custom_ca_and_system_trust()
    {
        await using var server = await KestrelTarget.StartAsync();
        using var check = Http();
        var url = $"https://127.0.0.1:{server.HttpsPort}/ok";

        var pinned = await check.RunAsync(Target(CheckKind.Http, url, http: HttpOptions.Default with { Tls = TlsMode.Pin, PinSha256 = server.Pin }, id: "pin"),
            CancellationToken.None);
        (pinned.Success, pinned.StatusCode).ShouldBe((true, 200));
        pinned.CertificateDays.ShouldBe(20);

        var customCa = await check.RunAsync(
            Target(CheckKind.Http, url, http: HttpOptions.Default with { Tls = TlsMode.CustomCa, CustomCaPem = server.Ca.ExportCertificatePem() }, id: "ca"),
            CancellationToken.None);
        customCa.Success.ShouldBeTrue();

        var wrongPin = await check.RunAsync(
            Target(CheckKind.Http, url, http: HttpOptions.Default with { Tls = TlsMode.Pin, PinSha256 = Convert.ToBase64String(new byte[32]) }, id: "wrong"),
            CancellationToken.None);
        (wrongPin.Success, wrongPin.Error).ShouldBe((false, HttpCheck.TlsError));

        var untrusted = await check.RunAsync(Target(CheckKind.Http, url, id: "system"), CancellationToken.None);
        (untrusted.Success, untrusted.Error).ShouldBe((false, HttpCheck.TlsError), "no 'ignore errors': the test CA is not in the system store");
    }

    [Fact]
    public async Task PING_I_004_A_thousand_targets_at_30s_with_64_concurrency_skip_no_round_and_stay_under_5_percent_cpu()
    {
        const int targets = 1000;
        const int rounds = 3;
        var interval = TimeSpan.FromSeconds(30);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(512);
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var stop = new CancellationTokenSource();
        var accepting = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                using var socket = await listener.AcceptSocketAsync(stop.Token);
            }
        }, CancellationToken.None);

        using var context = new TestConnectorContext(PingHarness.Settings(new
        {
            maxConcurrency = 64,
            defaults = new { interval = "PT30S", timeout = "PT2S" },
            targets = Enumerable.Range(0, targets).Select(i => new { id = "t" + i, kind = "tcp", address = "127.0.0.1", port }).ToArray(),
        }), TestTime.CreateProvider())
        {
            Gate = new TestRequestGate(64),
        };
        await using var connector = new PingConnector();
        (await connector.InitializeAsync(context, CancellationToken.None)).IsSuccess.ShouldBeTrue();
        await connector.StartAsync(CancellationToken.None);
        await PingHarness.Eventually(() => context.Scheduler.Jobs.Count == 1);

        var cpu = Process.GetCurrentProcess().TotalProcessorTime;
        const int steps = 100;
        for (var round = 0; round < rounds; round++)
        {
            await context.Scheduler.TriggerAsync(round == 0 ? TimeSpan.Zero : interval / steps, TestContext.Current.CancellationToken);
            for (var step = 1; step < steps; step++)
            {
                var due = (round * targets) + Math.Min(targets, (step * targets / steps) + 1);
                context.FakeTime.Advance(interval / steps);
                try
                {
                    await PingHarness.Eventually(() => context.Metrics.Requests.Count >= due, 20_000);
                }
                catch (TimeoutException)
                {
                    throw new TimeoutException($"round {round} step {step}: {context.Metrics.Requests.Count} checks, {due} due, skipped {connector.SkippedRounds}, failed {context.Metrics.Requests.Count(r => !r.Success)}");
                }
            }
        }

        // The last targets of the last round start in the final step of the interval.
        context.FakeTime.Advance(interval / steps);
        await PingHarness.Eventually(() => context.Metrics.Requests.Count == rounds * targets, 20_000);

        var used = Process.GetCurrentProcess().TotalProcessorTime - cpu;
        connector.SkippedRounds.ShouldBe(0);
        context.Metrics.Requests.ShouldAllBe(r => r.Success);
        used.ShouldBeLessThan(interval * rounds * 0.05, $"CPU {used.TotalMilliseconds:F0} ms for {rounds} rounds of {targets} targets");

        await connector.StopAsync(CancellationToken.None);
        await stop.CancelAsync();
        listener.Stop();
        await Should.ThrowAsync<Exception>(async () => await accepting);
    }
}
