using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Cameras.Auth;
using Watchpoint.Integration.Cameras.Onvif;
using Watchpoint.Integration.Cameras.Tests.Support;
using Watchpoint.Integration.Sdk.Net;
using Watchpoint.Kernel.Testing;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.Integration.Cameras.Tests;

public sealed class OnvifClientTests : IAsyncLifetime
{
    private readonly FakeTimeProvider _time = TestTime.CreateProvider();
    private OnvifTestDevice _device = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _device = await OnvifTestDevice.StartAsync(_time);

    public async ValueTask DisposeAsync() => await _device.DisposeAsync();

    private sealed record Camera(HttpClient Http, OnvifClient Client, CameraAddress Address, DeviceService Device, AccessGuard Guard) : IDisposable
    {
        public void Dispose() => Http.Dispose();
    }

    private Camera Connect(string password = OnvifTestDevice.Password, bool allowBasic = false)
    {
        var http = SecureHttp.Instance.CreateClient(new HttpClientOptions(_device.Address, Timeout.InfiniteTimeSpan, AllowHttp: true) { FollowRedirects = false });
        var credentials = new CameraCredentials(OnvifTestDevice.User, password);
        var guard = new AccessGuard(_time);
        var client = new OnvifClient(http, credentials, new Authenticator(credentials, allowBasic), guard, TimeSpan.FromSeconds(5), _time);
        var address = new CameraAddress(_device.Address);
        return new Camera(http, client, address, new DeviceService(client, address), guard);
    }

    private static async Task<CameraException> FailsAsync(Func<Task> call) => await Should.ThrowAsync<CameraException>(call);

    [Fact]
    public async Task RTSP_U_001_The_user_token_has_the_time_of_the_camera()
    {
        _device.ClockOffset = TimeSpan.FromHours(3);
        using var camera = Connect();
        (await FailsAsync(async () => await camera.Device.GetInformationAsync(Ct))).Failure.ShouldBe(CameraFailure.Refused);

        camera.Client.ClockOffset = (await camera.Device.GetTimeAsync(Ct))!.Value - _time.GetUtcNow();

        camera.Client.ClockOffset.ShouldBe(TimeSpan.FromHours(3));
        _time.Advance(AccessGuard.First);
        (await new DeviceService(camera.Client, camera.Address, SignIn.Supervision).GetInformationAsync(Ct)).ShouldBe(new DeviceInformation("Acme & Söhne", "Dome \u0627", "1.2.3", "SN-1"));
        camera.Guard.Refusal.ShouldBeNull();
        _device.Requests[1].ShouldBe(new DeviceRequest("GetSystemDateAndTime", "/onvif/device_service", false, null));
    }

    [Fact]
    public async Task RTSP_U_021_A_camera_that_asks_for_HTTP_digest_gets_it_and_no_token_any_more()
    {
        _device.Auth = DeviceAuth.Digest;
        using var camera = Connect();

        await camera.Device.GetInformationAsync(Ct);
        await camera.Device.GetInformationAsync(Ct);

        _device.Requests.Select(r => (r.Token, Digest: r.Header is not null)).ShouldBe([(true, false), (false, true), (false, true)]);
    }

    [Theory]
    [InlineData(DeviceAuth.UsernameToken, 1)]
    [InlineData(DeviceAuth.Digest, 2)]
    public async Task RTSP_U_022_A_wrong_password_is_sent_no_more_often_than_needed_to_know(DeviceAuth auth, int requests)
    {
        _device.Auth = auth;
        using var camera = Connect(password: "wrong");

        (await FailsAsync(async () => await camera.Device.GetInformationAsync(Ct))).Failure.ShouldBe(CameraFailure.Refused);

        _device.Requests.Count.ShouldBe(requests);
        camera.Guard.Refusal.ShouldNotBeNull();
    }

    [Theory]
    [InlineData(DeviceAuth.UsernameToken)]
    [InlineData(DeviceAuth.Digest)]
    public async Task RTSP_U_030_While_the_camera_refuses_the_password_nothing_that_shows_it_is_sent(DeviceAuth auth)
    {
        _device.Auth = auth;
        using var camera = Connect(password: "wrong");
        await FailsAsync(async () => await camera.Device.GetInformationAsync(Ct));
        var sent = _device.Requests.Count;
        var (next, service) = (_time.GetUtcNow() + AccessGuard.First, new Uri(_device.Address, "/onvif/ptz"));
        Func<Task>[] persons =
        [
            async () => await new PtzService(camera.Client, service, "p").MoveAsync(1, 0, 0, TimeSpan.FromSeconds(1), Ct),
            async () => await camera.Client.GetAsync(new Uri(_device.Address, "/snap.jpg"), 1000, Ct),
            async () => await new EventsService(camera.Client, camera.Address, service).PullAsync(new EventSubscription(service, [], EventsService.Term), TimeSpan.Zero, TimeSpan.FromSeconds(5), Ct),
        ];
        async Task NobodyAsync()
        {
            foreach (var person in persons)
            {
                var failure = await FailsAsync(person);
                (failure.Failure, failure.NextTry).ShouldBe((CameraFailure.Refused, next));
            }
        }

        await NobodyAsync();
        var supervision = new DeviceService(camera.Client, camera.Address, SignIn.Supervision);
        await FailsAsync(async () => await supervision.GetInformationAsync(Ct));
        _device.Requests.Count.ShouldBe(sent);

        // It is time: for the supervision, once at a time.
        _time.Advance(AccessGuard.First);
        await NobodyAsync();
        _device.Requests.Count.ShouldBe(sent);
        var (arrived, release) = (new TaskCompletionSource(), new TaskCompletionSource());
        _device.Instead["GetDeviceInformation"] = async c =>
        {
            arrived.SetResult();
            await release.Task;
            await OnvifTestDevice.FaultAsync(c, "NotAuthorized");
        };
        var first = FailsAsync(async () => await supervision.GetInformationAsync(Ct));
        await arrived.Task;
        await FailsAsync(async () => await supervision.GetInformationAsync(Ct));
        release.SetResult();
        await first;
        _device.Requests.Count.ShouldBe(sent + 1);
        camera.Guard.Refusal!.NextTry.ShouldBe(_time.GetUtcNow() + (2 * AccessGuard.First));
        (await camera.Device.GetTimeAsync(Ct)).ShouldNotBeNull("what needs no password goes on");

        _time.Advance(2 * AccessGuard.First);
        _device.Instead.Clear();
        _device.Secret = "wrong";
        await supervision.GetInformationAsync(Ct);
        await camera.Device.GetInformationAsync(Ct);
    }

    [Fact]
    public async Task RTSP_U_030_Before_the_password_is_known_to_be_good_one_request_shows_it_and_the_others_wait()
    {
        var release = new TaskCompletionSource();
        _device.Instead["GetDeviceInformation"] = async c =>
        {
            await release.Task;
            await OnvifTestDevice.FaultAsync(c, "NotAuthorized");
        };
        using var camera = Connect(password: "wrong");

        var all = Enumerable.Range(0, 5).Select(_ => FailsAsync(async () => await camera.Device.GetInformationAsync(Ct))).ToList();
        await Eventually.UntilAsync(() => _device.Requests.Count > 0, ct: Ct);
        release.SetResult();

        (await Task.WhenAll(all)).ShouldAllBe(f => f.Failure == CameraFailure.Refused);
        _device.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task RTSP_U_023_The_password_goes_out_in_clear_only_when_the_settings_allow_it()
    {
        _device.Auth = DeviceAuth.Basic;
        using (var camera = Connect())
        {
            (await FailsAsync(async () => await camera.Device.GetInformationAsync(Ct))).Failure.ShouldBe(CameraFailure.ClearPasswordOnly);
            _device.Requests.ShouldAllBe(r => r.Header == null);
        }

        using var allowed = Connect(allowBasic: true);
        (await allowed.Device.GetInformationAsync(Ct)).Model.ShouldNotBeNull();
    }

    [Theory]
    [InlineData("ActionNotSupported", 500, nameof(CameraFailure.NotSupported))]
    [InlineData("NotAuthorized", 200, nameof(CameraFailure.Refused))]
    [InlineData("ConfigurationConflict", 500, nameof(CameraFailure.Fault))]
    public async Task RTSP_U_002_A_fault_is_read_by_its_innermost_code_and_its_text_goes_nowhere(string code, int status, string expected)
    {
        _device.Instead["GetDeviceInformation"] = c => OnvifTestDevice.FaultAsync(c, code, status);
        using var camera = Connect();

        var failure = await FailsAsync(async () => await camera.Device.GetInformationAsync(Ct));

        failure.Failure.ToString().ShouldBe(expected);
        failure.Code.ShouldBe(code);
        failure.ToString().ShouldNotContain(OnvifTestDevice.User + "<");
        failure.Message.ShouldNotContain("no,");
    }

    [Fact]
    public async Task RTSP_U_024_An_answer_that_is_no_answer_is_refused()
    {
        using var camera = Connect();
        async Task<CameraFailure> With(string body, int status = 200)
        {
            _device.Instead["GetDeviceInformation"] = c =>
            {
                c.Response.StatusCode = status;
                return c.Response.WriteAsync(body);
            };
            return (await FailsAsync(async () => await camera.Device.GetInformationAsync(Ct))).Failure;
        }

        const string envelope = "<e:Envelope xmlns:e=\"http://www.w3.org/2003/05/soap-envelope\"><e:Body>{0}</e:Body></e:Envelope>";
        (await With(string.Empty)).ShouldBe(CameraFailure.BadAnswer);
        (await With("<html>")).ShouldBe(CameraFailure.BadAnswer);
        (await With("<html>", 404)).ShouldBe(CameraFailure.NotSupported);
        (await With("<html/>", 503)).ShouldBe(CameraFailure.Fault);
        (await With("<!DOCTYPE a [<!ENTITY b \"c\">]>" + envelope.Replace("{0}", "&b;", StringComparison.Ordinal))).ShouldBe(CameraFailure.BadAnswer);
        (await With("<!DOCTYPE a SYSTEM \"http://127.0.0.1:1/x\">" + envelope)).ShouldBe(CameraFailure.BadAnswer);
        (await With(envelope.Replace("{0}", new StringBuilder().Insert(0, "<a>", 100).Insert(300, "</a>", 100).ToString(), StringComparison.Ordinal))).ShouldBe(CameraFailure.BadAnswer);
        (await With(envelope.Replace("{0}", new string('x', OnvifClient.MaxAnswer), StringComparison.Ordinal))).ShouldBe(CameraFailure.BadAnswer);
    }

    [Fact]
    public async Task RTSP_U_024_An_answer_without_an_end_is_cut_at_the_limit()
    {
        _device.Instead["GetDeviceInformation"] = async c =>
        {
            var part = new byte[64 * 1024];
            while (!c.RequestAborted.IsCancellationRequested)
            {
                await c.Response.Body.WriteAsync(part, c.RequestAborted);
            }
        };
        using var camera = Connect();

        (await FailsAsync(async () => await camera.Device.GetInformationAsync(Ct))).Failure.ShouldBe(CameraFailure.BadAnswer);
    }

    [Fact]
    public async Task RTSP_U_024_A_camera_that_hangs_is_given_up_after_the_time_limit()
    {
        var asked = new TaskCompletionSource();
        _device.Instead["GetDeviceInformation"] = async c =>
        {
            asked.SetResult();
            await new TaskCompletionSource().Task.WaitAsync(c.RequestAborted);
        };
        using var camera = Connect();
        var call = FailsAsync(async () => await camera.Device.GetInformationAsync(Ct));
        await asked.Task.WaitAsync(Ct);

        _time.Advance(TimeSpan.FromSeconds(4.9));
        call.IsCompleted.ShouldBeFalse();
        _time.Advance(TimeSpan.FromSeconds(0.2));

        (await call).Failure.ShouldBe(CameraFailure.Timeout);
    }

    [Fact]
    public async Task RTSP_U_024_A_redirect_is_not_followed()
    {
        await using var other = await OnvifTestDevice.StartAsync(_time);
        _device.Instead["GetDeviceInformation"] = c =>
        {
            c.Response.StatusCode = StatusCodes.Status307TemporaryRedirect;
            c.Response.Headers.Location = other.Address.ToString();
            return Task.CompletedTask;
        };
        using var camera = Connect();

        (await FailsAsync(async () => await camera.Device.GetInformationAsync(Ct))).Failure.ShouldBe(CameraFailure.Fault);
        other.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task RTSP_U_024_No_connection_and_no_TLS_are_told_apart()
    {
        using var camera = Connect();
        var tls = new Uri(_device.Address.ToString().Replace("http:", "https:", StringComparison.Ordinal));
        (await FailsAsync(async () => await new DeviceService(camera.Client, new CameraAddress(tls)).GetTimeAsync(Ct))).Failure.ShouldBe(CameraFailure.Tls);
        await _device.DisposeAsync();
        (await FailsAsync(async () => await camera.Device.GetTimeAsync(Ct))).Failure.ShouldBe(CameraFailure.Unreachable);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RTSP_U_003_The_services_are_asked_for_in_both_ways_and_used_at_the_configured_address(bool knowsGetServices)
    {
        _device.KnowsGetServices = knowsGetServices;
        using var camera = Connect();

        var services = await camera.Device.GetServicesAsync(Ct);

        var root = _device.Address.GetLeftPart(UriPartial.Authority);
        services.Media.ShouldBe(new Uri(root + "/onvif/media"));
        services.Media2.ShouldBe(knowsGetServices ? new Uri(root + "/onvif/media2") : null);
        services.Events.ShouldBe(knowsGetServices ? null : new Uri(root + "/onvif/events"));
    }

    [Theory]
    [InlineData("http://cam.example:8080/onvif/device_service", "http://10.0.0.9/a?b=c", "http://cam.example:8080/a?b=c")]
    [InlineData("http://cam.example:8080/onvif/device_service", "http://10.0.0.9:8000/a", "http://cam.example:8000/a")]
    [InlineData("http://cam.example/onvif/device_service", "https://10.0.0.9:8443/a", "http://cam.example/a")]
    [InlineData("https://cam.example/onvif/device_service", "http://u:p@evil.example/a#f", "https://cam.example/a")]
    [InlineData("http://[2001:db8::1]:81/onvif/device_service", "http://10.0.0.9/{a}", "http://[2001:db8::1]:81/%7Ba%7D")]
    [InlineData("http://cam.example/onvif/device_service", "file:///etc/passwd", null)]
    [InlineData("http://cam.example/onvif/device_service", "exec:ffmpeg", null)]
    [InlineData("http://cam.example/onvif/device_service", "/a", null)]
    [InlineData("http://cam.example/onvif/device_service", null, null)]
    public void RTSP_U_003_Only_path_query_and_port_of_a_reported_address_are_used(string configured, string? reported, string? expected)
    {
        var address = new CameraAddress(new Uri(configured));
        address.LearnOwn("http://10.0.0.9/onvif/device_service");
        address.Service(reported)?.AbsoluteUri.ShouldBe(expected);
        (address.Service(reported) is null).ShouldBe(expected is null);
    }

    [Theory]
    [InlineData("rtsp://u:p@10.0.0.9/live?x=1#exec", "rtsp://cam.example:554/live?x=1")]
    [InlineData("rtsp://10.0.0.9:8554/live", "rtsp://cam.example:8554/live")]
    [InlineData("rtsps://10.0.0.9/live", "rtsps://cam.example:322/live")]
    [InlineData("http://10.0.0.9/live", null)]
    public void RTSP_U_003_A_stream_is_on_the_configured_host(string reported, string? expected)
    {
        var stream = new CameraAddress(new Uri("https://cam.example/onvif/device_service")).Stream(reported);
        stream?.AbsoluteUri.ShouldBe(expected);
        (stream is null).ShouldBe(expected is null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RTSP_U_005_The_new_media_service_is_used_and_the_old_one_when_it_is_not_there(bool knowsMedia2)
    {
        _device.KnowsMedia2 = knowsMedia2;
        using var camera = Connect();
        var media = new MediaService(camera.Client, camera.Address, await camera.Device.GetServicesAsync(Ct));

        var profiles = await media.GetProfilesAsync(Ct);
        var stream = await media.GetStreamAsync(profiles[0].Token, Ct);
        var picture = await media.GetSnapshotAsync(profiles[0].Token, Ct);

        profiles[0].ShouldBe(knowsMedia2
            ? new MediaProfile("p-main", "p-main", "h265", 3840, 2160, 25, 4096, true, "ptz1", "node2")
            : new MediaProfile("old-main", "old-main", "h264", 1920, 1080, 25, 4096, false, null));
        stream.ShouldBe(new Uri($"rtsp://127.0.0.1:8554/{profiles[0].Token}?a=1"));
        picture.ShouldBe(new Uri(_device.Address, $"/snap/{profiles[0].Token}.jpg?x=1"));
        _device.Requests[^1].Path.ShouldBe(knowsMedia2 ? "/onvif/media2" : "/onvif/media");
    }

    [Fact]
    public void RTSP_U_004_The_largest_and_the_smallest_picture_are_main_and_sub()
    {
        static MediaProfile P(string token, string? codec, int width, double rate = 25) => new(token, null, codec, width, width / 2, rate, null, false, null);
        (string?, string?, bool) Choose(IReadOnlyList<MediaProfile> profiles, string? main = null, string? sub = null)
        {
            var (m, s, missing) = ProfileSelection.Choose(profiles, main, sub);
            return (m?.Token, s?.Token, missing);
        }

        IReadOnlyList<MediaProfile> all = [P("mid", "h264", 1280), P("jpeg", "mjpeg", 8000), P("big5", "h265", 3840), P("big4", "h264", 3840, 10), P("big4fast", "h264", 3840), P("small", "h264", 640), P("odd", null, 9000)];
        Choose(all).ShouldBe(("big4fast", "small", false));
        Choose(all, main: "big5").ShouldBe(("big5", "small", false));
        Choose(all, sub: "jpeg").ShouldBe(("big4fast", "jpeg", false));
        Choose(all, main: "gone").ShouldBe(("big4fast", "small", true));
        Choose([P("one", "h264", 640)]).ShouldBe(("one", null, false));
        Choose([P("jpeg", "mjpeg", 640)]).ShouldBe(("jpeg", null, false));
        Choose([]).ShouldBe((null, null, false));
    }

    [Fact]
    public async Task RTSP_U_015_A_picture_is_fetched_with_the_user_and_has_a_limit()
    {
        _device.Auth = DeviceAuth.Digest;
        _device.Instead["GET"] = async c =>
        {
            if (c.Request.Headers.Authorization.Count == 0)
            {
                c.Response.StatusCode = 401;
                c.Response.Headers.WWWAuthenticate = DigestCheck.Challenge;
                return;
            }

            c.Response.ContentType = "image/jpeg";
            await c.Response.Body.WriteAsync(new byte[1000]);
        };
        using var camera = Connect();
        var address = new Uri(_device.Address, "/snap/1.jpg?x=1");

        var (content, type) = await camera.Client.GetAsync(address, 1000, Ct);

        (content.Length, type).ShouldBe((1000, "image/jpeg"));
        _device.Requests[^1].Header!.ShouldContain("uri=\"/snap/1.jpg?x=1\"");
        (await FailsAsync(async () => await camera.Client.GetAsync(address, 999, Ct))).Failure.ShouldBe(CameraFailure.BadAnswer);
    }
}
