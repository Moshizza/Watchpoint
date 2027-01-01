using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Cameras.Auth;
using Watchpoint.Integration.Cameras.Rtsp;
using Watchpoint.Integration.Cameras.Tests.Support;
using Watchpoint.Kernel.Security;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Values;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.Integration.Cameras.Tests;

public sealed class RtspProbeTests
{
    private readonly FakeTimeProvider _time = TestTime.CreateProvider();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private (RtspProbe Probe, AccessGuard Guard) Create(string password = OnvifTestDevice.Password)
    {
        var credentials = new CameraCredentials(OnvifTestDevice.User, password);
        var guard = new AccessGuard(_time);
        return (new RtspProbe(credentials, false, StreamTrust.Of(null, []), guard, TimeSpan.FromSeconds(5), _time), guard);
    }

    [Fact]
    public async Task RTSP_U_011_A_stream_is_described_with_a_digest_and_its_codec_is_read()
    {
        await using var server = new RtspTestServer();
        var (probe, _) = Create();

        await probe.OptionsAsync(server.Stream, Ct);
        (await probe.DescribeAsync(server.Stream, SignIn.Person, Ct)).ShouldBe(new StreamDescription("h264", true));
        (await probe.DescribeAsync(server.Stream, SignIn.Person, Ct)).ShouldBe(new StreamDescription("h264", true));

        server.Requests.Count.ShouldBe(5);
        server.Requests[3].ShouldNotContain("Authorization", customMessage: "a challenge is good for its connection only: on another one the server would count a wrong password");
        server.Requests[1].ShouldStartWith($"DESCRIBE {server.Stream} RTSP/1.0\nCSeq: 1\n");
        server.Requests.ShouldAllBe(r => !r.Contains(OnvifTestDevice.Password));
    }

    [Fact]
    public async Task RTSP_U_011_A_wrong_password_is_sent_once_and_remembered()
    {
        await using var server = new RtspTestServer();
        var (probe, guard) = Create("wrong");

        (await Should.ThrowAsync<CameraException>(async () => await probe.DescribeAsync(server.Stream, SignIn.Person, Ct))).Failure.ShouldBe(CameraFailure.Refused);

        server.Requests.Count.ShouldBe(2);
        guard.Refusal.ShouldNotBeNull();
    }

    [Theory]
    [InlineData("Basic realm=\"c\"", DigestCheck.Challenge, false, nameof(CameraFailure.ClearPasswordOnly))]
    [InlineData("Basic realm=\"c\"", null, false, nameof(CameraFailure.ClearPasswordOnly))]
    [InlineData(DigestCheck.Challenge, "Basic realm=\"c\"", false, null)]
    [InlineData("Basic realm=\"c\"", DigestCheck.Challenge, true, null)]
    public async Task RTSP_U_032_A_stream_whose_first_offer_is_the_clear_password_is_refused(string first, string? second, bool allowBasic, string? expected)
    {
        await using var server = new RtspTestServer { Challenge = second is null ? first : first + "\r\nWWW-Authenticate: " + second };
        var guard = new AccessGuard(_time);
        var probe = new RtspProbe(new CameraCredentials(OnvifTestDevice.User, OnvifTestDevice.Password), allowBasic, StreamTrust.Of(null, []), guard, TimeSpan.FromSeconds(5), _time);

        var failure = await Record.ExceptionAsync(async () => await probe.DescribeAsync(server.Stream, SignIn.Person, Ct)) as CameraException;

        failure?.Failure.ToString().ShouldBe(expected);
        (guard.Refusal is null).ShouldBe(expected is null);
        server.Requests.ShouldAllBe(r => !r.Contains("Authorization: Basic"));
    }

    [Theory]
    [InlineData("authority", true)]
    [InlineData("other authority", false)]
    [InlineData("other name", false)]
    [InlineData("pin", true)]
    [InlineData("other pin", false)]
    [InlineData("nothing", false)]
    public async Task RTSP_U_033_An_encrypted_stream_needs_the_certificate_of_the_settings(string has, bool trusted)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var (from, to) = (DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddYears(200));
        X509Certificate2 Authority(string name)
        {
            var request = new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            return request.CreateSelfSigned(from, to);
        }

        using var first = Authority("first");
        using var second = Authority("second");
        using var own = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var leaf = new CertificateRequest("CN=camera", own, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(has == "other name" ? IPAddress.Parse("10.0.0.9") : IPAddress.Loopback);
        leaf.CertificateExtensions.Add(names.Build());
        using var issued = leaf.Create(second, from, to, [1, 2, 3]);
        using var whole = issued.CopyWithPrivateKey(own);
        using var certificate = X509CertificateLoader.LoadPkcs12(whole.Export(X509ContentType.Pkcs12), null);
        await using var server = new RtspTestServer(certificate);

        // Two authorities in one text: the one that counts is the second.
        var pem = has is "authority" or "other name" ? first.ExportCertificatePem() + "\n" + second.ExportCertificatePem() : has == "other authority" ? first.ExportCertificatePem() : null;
        var pin = has == "pin" ? Convert.ToHexString(ServerCertificate.PublicKeySha256(certificate)) : has == "other pin" ? new string('a', 64) : null;
        await using var h = await CameraHarness.CreateAsync();
        h.Context.Settings = JsonSerializer.SerializeToElement(new { customCaPem = pem, cameras = new[] { new { id = "gate", mode = "rtsp", mainUrl = server.Stream, pinSha256 = pin } } });
        await h.RestartAsync();

        await h.RoundAsync();

        h.Gate.Problem.ShouldBe(trusted ? null : CameraProblems.CertificateNotTrusted);
        server.Requests.Any(r => r.StartsWith("DESCRIBE", StringComparison.Ordinal)).ShouldBe(trusted);
        server.Requests.Count.ShouldBe(trusted ? 3 : 0, "nothing is said to somebody else");
        var camera = new DeviceHandle(h.Gate.Key, "video.camera", "1.0.0", new Dictionary<string, WpValue>(), []);
        (await h.Connector.GetLiveSourceAsync(camera, StreamProfile.Main, Ct)).IsSuccess.ShouldBe(trusted, "nor does the gateway");
    }

    [Fact]
    public async Task RTSP_U_030_A_stream_that_refused_the_password_is_asked_again_by_the_supervision_alone()
    {
        await using var server = new RtspTestServer();
        var (probe, _) = Create("wrong");
        async Task<CameraException> FailsAsync(SignIn who) => await Should.ThrowAsync<CameraException>(async () => await probe.DescribeAsync(server.Stream, who, Ct));
        await FailsAsync(SignIn.Person);

        (await FailsAsync(SignIn.Person)).NextTry.ShouldBe(_time.GetUtcNow() + AccessGuard.First);
        await FailsAsync(SignIn.Supervision);
        _time.Advance(AccessGuard.First);
        await FailsAsync(SignIn.Person);
        server.Requests.Count.ShouldBe(2, "nothing was sent");

        server.Secret = "wrong";
        (await probe.DescribeAsync(server.Stream, SignIn.Supervision, Ct)).Codec.ShouldBe("h264");
        await probe.DescribeAsync(server.Stream, SignIn.Person, Ct);
    }

    [Theory]
    [InlineData("RTSP/1.0 404 Not Found\r\n\r\n", nameof(CameraFailure.NotSupported))]
    [InlineData("RTSP/1.0 302 Moved\r\nLocation: rtsp://127.0.0.1:1/\r\n\r\n", nameof(CameraFailure.Fault))]
    [InlineData("HTTP/1.1 200 OK\r\n\r\n", nameof(CameraFailure.BadAnswer))]
    [InlineData("RTSP/1.0 200 OK\r\nContent-Length: 99999999\r\n\r\n", nameof(CameraFailure.BadAnswer))]
    [InlineData("RTSP/1.0 200 OK\r\nContent-Length: 3\r\n\r\nv=0", nameof(CameraFailure.BadAnswer))]
    public async Task RTSP_U_011_An_answer_that_describes_no_stream_is_a_failure(string answer, string expected)
    {
        await using var server = new RtspTestServer { Challenge = null, Instead = Encoding.UTF8.GetBytes(answer) };
        (await Should.ThrowAsync<CameraException>(async () => await Create().Probe.DescribeAsync(server.Stream, SignIn.Person, Ct))).Failure.ToString().ShouldBe(expected);
    }

    [Fact]
    public async Task RTSP_U_011_Headers_without_an_end_are_cut_at_the_limit()
    {
        await using var server = new RtspTestServer { Challenge = null, Instead = new byte[RtspProbe.MaxAnswer * 2] };
        (await Should.ThrowAsync<CameraException>(async () => await Create().Probe.DescribeAsync(server.Stream, SignIn.Person, Ct))).Code.ShouldBe("size");
    }

    [Fact]
    public async Task RTSP_U_011_A_server_that_is_silent_is_given_up_after_the_time_limit()
    {
        await using var server = new RtspTestServer { Silent = true };
        var call = Should.ThrowAsync<CameraException>(async () => await Create().Probe.OptionsAsync(server.Stream, Ct));
        await Eventually.UntilAsync(() => server.Requests.Count == 1, ct: Ct);

        _time.Advance(TimeSpan.FromSeconds(5));

        (await call).Failure.ShouldBe(CameraFailure.Timeout);
    }

    [Theory]
    [InlineData("m=video 0 RTP/AVP 96\r\na=rtpmap:96 H265/90000", "h265", false)]
    [InlineData("m=audio 0 RTP/AVP 0\nm=video 0 RTP/AVP 26", "mjpeg", true)]
    [InlineData("m=video 0 RTP/AVP 96\r\na=rtpmap:96 VP8/90000", null, false)]
    public void RTSP_U_011_The_codec_of_a_description(string sdp, string? codec, bool audio) => RtspProbe.ReadSdp(sdp).ShouldBe(new StreamDescription(codec, audio));
}
