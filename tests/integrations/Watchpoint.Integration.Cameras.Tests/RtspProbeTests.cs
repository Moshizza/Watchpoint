using System.Text;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Integration.Cameras.Auth;
using Watchpoint.Integration.Cameras.Rtsp;
using Watchpoint.Integration.Cameras.Tests.Support;
using Watchpoint.Kernel.Testing;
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
        return (new RtspProbe(credentials, false, guard, TimeSpan.FromSeconds(5), _time), guard);
    }

    [Fact]
    public async Task RTSP_U_011_A_stream_is_described_with_a_digest_and_its_codec_is_read()
    {
        await using var server = new RtspTestServer();
        var (probe, _) = Create();

        await probe.OptionsAsync(server.Stream, Ct);
        (await probe.DescribeAsync(server.Stream, Ct)).ShouldBe(new StreamDescription("h264", true));
        (await probe.DescribeAsync(server.Stream, Ct)).ShouldBe(new StreamDescription("h264", true));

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

        (await Should.ThrowAsync<CameraException>(async () => await probe.DescribeAsync(server.Stream, Ct))).Failure.ShouldBe(CameraFailure.Refused);

        server.Requests.Count.ShouldBe(2);
        guard.MayTry().ShouldBeFalse();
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
        (await Should.ThrowAsync<CameraException>(async () => await Create().Probe.DescribeAsync(server.Stream, Ct))).Failure.ToString().ShouldBe(expected);
    }

    [Fact]
    public async Task RTSP_U_011_Headers_without_an_end_are_cut_at_the_limit()
    {
        await using var server = new RtspTestServer { Challenge = null, Instead = new byte[RtspProbe.MaxAnswer * 2] };
        (await Should.ThrowAsync<CameraException>(async () => await Create().Probe.DescribeAsync(server.Stream, Ct))).Code.ShouldBe("size");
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
