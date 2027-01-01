using System.Text.Json;
using Shouldly;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Cameras.Tests.Support;
using Watchpoint.Kernel.Values;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.Integration.Cameras.Tests;

/// <summary>The supervision of the cameras and the inventory.</summary>
public sealed class CameraSessionTests
{
    private static readonly TimeSpan _minute = TimeSpan.FromMinutes(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static WpValue? Streaming(CameraHarness h) => h.Context.Sink.Properties.LastOrDefault(p => p.PropertyPath == "video.streaming")?.Value;

    [Fact]
    public async Task RTSP_U_025_A_camera_is_known_and_online_and_its_stream_is_looked_at()
    {
        await using var h = await CameraHarness.CreateAsync();

        (await h.RoundAsync()).ShouldBe(new CameraState(Connectivity.Online, null, false, null, "available"));

        h.Health()!.Faults.ShouldBeNull();
        Streaming(h).ShouldBe(WpValue.Enum("available"));
        var camera = (await h.Connector.DescribeAsync(Ct)).Devices.Single();
        camera.VendorName.ShouldBe("Camera gate");
        camera.TypeId.ShouldBe("video.camera");
        camera.UnsupportedOptionalCapabilities.ShouldBe(["tamper"]);
        camera.VendorAttributes.ToDictionary(a => a.Key, a => a.Value).ShouldBe(new Dictionary<string, WpValue>
        {
            ["address"] = WpValue.String("127.0.0.1"),
            ["manufacturer"] = WpValue.String("Acme & Söhne"),
            ["model"] = WpValue.String("Dome \u0627"),
            ["firmware"] = WpValue.String("1.2.3"),
            ["serial"] = WpValue.String("SN-1"),
            ["codec"] = WpValue.String("h264"),
        }, ignoreOrder: true);
        h.Logs.WithEventId(5500).ShouldHaveSingleItem();

        // Nothing changes: the camera is asked for its clock only, and nothing is said.
        var (requests, reports) = (h.Device.Requests.Count, h.Context.Sink.DeviceHealths.Count);
        await h.RoundAsync(after: _minute);
        (h.Device.Requests.Count, h.Context.Sink.DeviceHealths.Count).ShouldBe((requests + 1, reports));
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    public async Task RTSP_U_025_A_camera_that_cannot_move_or_must_not_says_so(bool knowsPtz, bool allowed, bool expected)
    {
        await using var h = await CameraHarness.CreateAsync(x => [new { id = "gate", deviceServiceUrl = x.Device.Address, ptz = allowed ? "auto" : "off" }]);
        h.Device.KnowsPtz = knowsPtz;
        await h.RoundAsync();

        (await h.Connector.DescribeAsync(Ct)).Devices.Single().UnsupportedOptionalCapabilities.Contains("ptz").ShouldBe(!expected);
    }

    [Fact]
    public async Task RTSP_U_010_A_clock_that_is_wrong_is_a_fault_until_it_is_right()
    {
        await using var h = await CameraHarness.CreateAsync();
        h.Device.ClockOffset = TimeSpan.FromHours(-2);
        (await h.RoundAsync()).ShouldBe(new CameraState(Connectivity.Online, null, true, null, "available"));
        h.Health()!.Faults.ShouldBe(["clockDrift"]);

        h.Device.ClockOffset = TimeSpan.FromSeconds(9);
        (await h.RoundAsync())!.ClockDrift.ShouldBeTrue("not back yet");
        h.Device.ClockOffset = TimeSpan.Zero;
        (await h.RoundAsync())!.ClockDrift.ShouldBeFalse();
        h.Device.ClockOffset = TimeSpan.FromSeconds(9);
        (await h.RoundAsync())!.ClockDrift.ShouldBeFalse("not wrong enough");
        h.Logs.WithEventId(5502).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task RTSP_U_010_A_camera_is_offline_after_three_failures_and_then_asked_more_and_more_rarely()
    {
        await using var h = await CameraHarness.CreateAsync();
        await h.RoundAsync();
        h.Gate.NextIn().ShouldBe(_minute);
        h.Device.Instead["GetSystemDateAndTime"] = Drop;

        (await h.RoundAsync())!.Connectivity.ShouldBe(Connectivity.Online);
        h.Gate.NextIn().ShouldBe(CameraSession.SoonAgain);
        (await h.RoundAsync())!.Connectivity.ShouldBe(Connectivity.Online);
        (await h.RoundAsync()).ShouldBe(new CameraState(Connectivity.Offline, null, false, CameraProblems.Unreachable, "failed"));
        h.Logs.WithEventId(5501).ShouldHaveSingleItem();

        var waits = new List<double>();
        for (var i = 0; i < 5; i++)
        {
            waits.Add(h.Gate.NextIn().TotalMinutes);
            await h.RoundAsync();
        }

        waits.ShouldBe([1, 2, 4, 5, 5]);

        h.Device.Instead.Clear();
        (await h.RoundAsync())!.Connectivity.ShouldBe(Connectivity.Online);
        h.Gate.NextIn().ShouldBe(_minute);
        h.Logs.WithEventId(5503).ShouldHaveSingleItem();
        h.Device.Count("GetProfiles").ShouldBe(2, "what it has is asked for anew: it may be another one");
    }

    [Theory]
    [InlineData(DeviceAuth.UsernameToken, 1)]
    [InlineData(DeviceAuth.Digest, 2)]
    public async Task RTSP_U_022_The_supervision_tries_a_wrong_password_again_only_now_and_then(DeviceAuth auth, int requests)
    {
        await using var h = await CameraHarness.CreateAsync(password: "wrong");
        h.Device.Auth = auth;
        int Tries() => h.Device.Requests.Count(r => r.Action != "GetSystemDateAndTime");

        (await h.RoundAsync()).ShouldBe(new CameraState(Connectivity.Degraded, "configError", false, CameraProblems.PasswordRefused, "failed"));
        h.Health()!.Faults.ShouldBe(["configError"]);
        Tries().ShouldBe(requests);

        for (var i = 0; i < 60; i++)
        {
            (await h.RoundAsync(after: _minute))!.Reason.ShouldBe(CameraProblems.PasswordRefused);
        }

        // After 2, 4, 8 and 16 minutes, and after 32 more.
        Tries().ShouldBeLessThanOrEqualTo(requests * 5);
        h.Logs.WithEventId(5504).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task RTSP_U_010_A_stream_that_fails_is_a_fault_and_its_address_is_asked_for_again()
    {
        await using var h = await CameraHarness.CreateAsync();
        await h.RoundAsync();
        h.Rtsp.Instead = "RTSP/1.0 404 Not Found\r\nCSeq: 1\r\n\r\n"u8.ToArray();

        (await h.RoundAsync(after: CameraSession.StreamInterval)).ShouldBe(new CameraState(Connectivity.Degraded, "commFail", false, CameraProblems.StreamFailed, "failed"));
        Streaming(h).ShouldBe(WpValue.Enum("failed"));
        await h.RoundAsync(after: _minute);
        h.Device.Count("GetStreamUri").ShouldBe(4);
        await h.RoundAsync(after: _minute);
        h.Device.Count("GetStreamUri").ShouldBe(4, "not in every round");

        h.Rtsp.Instead = null;
        (await h.RoundAsync(after: _minute)).ShouldBe(new CameraState(Connectivity.Online, null, false, null, "available"));
    }

    [Fact]
    public async Task RTSP_U_010_A_camera_that_answers_rubbish_is_there_and_does_not_work()
    {
        await using var h = await CameraHarness.CreateAsync();
        foreach (var action in new[] { "GetSystemDateAndTime", "GetServices", "GetCapabilities" })
        {
            h.Device.Instead[action] = c => c.Response.Body.WriteAsync("<a>"u8.ToArray()).AsTask();
        }

        (await h.RoundAsync()).ShouldBe(new CameraState(Connectivity.Degraded, "commFail", false, CameraProblems.OnvifFailed, "failed"));
        h.Device.Instead.Clear();
        (await h.RoundAsync(after: _minute))!.Connectivity.ShouldBe(Connectivity.Online);
    }

    [Fact]
    public async Task RTSP_U_004_A_profile_of_the_settings_that_is_not_there_is_a_fault_of_the_settings()
    {
        await using var h = await CameraHarness.CreateAsync(x => [new { id = "gate", deviceServiceUrl = x.Device.Address, profileMain = "gone", subUrl = "rtsp://10.0.0.9/small" }]);

        var state = await h.RoundAsync();

        (state!.Fault, state.Reason, state.Streaming).ShouldBe(("configError", CameraProblems.ProfileMissing, "available"));
        h.Gate.Streams!.Main!.AbsolutePath.ShouldBe("/p-main");
        h.Gate.Streams.Sub.ShouldBe(new Uri("rtsp://10.0.0.9/small"));
    }

    [Fact]
    public async Task RTSP_U_012_A_camera_with_RTSP_only_is_a_device_and_supervised()
    {
        await using var h = await CameraHarness.CreateAsync(x => [new { id = "yard", mode = "rtsp", mainUrl = x.Rtsp.Stream }]);

        (await h.RoundAsync("yard")).ShouldBe(new CameraState(Connectivity.Online, null, false, null, "available"));
        var camera = (await h.Connector.DescribeAsync(Ct)).Devices.Single();
        (camera.NativeId, camera.VendorName, camera.VendorAttributes["codec"]).ShouldBe(("yard", "yard", WpValue.String("h264")));
        camera.UnsupportedOptionalCapabilities.ShouldBe(["ptz", "tamper"]);

        int Described() => h.Rtsp.Requests.Count(r => r.StartsWith("DESCRIBE", StringComparison.Ordinal));
        var described = Described();
        await h.RoundAsync("yard", _minute);
        Described().ShouldBe(described, "between two looks at the stream the server is only asked whether it is there");

        await h.Rtsp.DisposeAsync();
        for (var i = 0; i < CameraSession.OfflineAfter; i++)
        {
            await h.RoundAsync("yard", _minute);
        }

        h.Health("yard")!.Connectivity.ShouldBe(Connectivity.Offline);
    }

    [Fact]
    public async Task RTSP_U_026_Cameras_that_hang_leave_half_of_the_requests_to_the_others()
    {
        await using var hanging = await OnvifTestDevice.StartAsync(TimeProvider.System);
        var release = new TaskCompletionSource();
        hanging.Instead["GetSystemDateAndTime"] = _ => release.Task;
        await using var h = await CameraHarness.CreateAsync(x => [CameraHarness.Onvif("gate", x.Device), .. Enumerable.Range(0, 6).Select(i => CameraHarness.Onvif("dead" + i, hanging))], requests: 4);
        var dead = Enumerable.Range(0, 6).Select(i => h.Connector.Cameras["dead" + i]).ToList();

        // None of them answers once: one after the other, as four places allow.
        foreach (var camera in dead)
        {
            var (before, round) = (hanging.Requests.Count, camera.RoundAsync(CommandPriority.Background, false, true, Ct).AsTask());
            await CameraHarness.UntilAsync(() => hanging.Requests.Count > before, "asked");
            h.Context.FakeTime.Advance(TimeSpan.FromSeconds(5));
            await round;
        }

        var asked = hanging.Requests.Count;
        var again = dead.Select(c => c.RoundAsync(CommandPriority.Background, false, true, Ct).AsTask()).ToList();
        await CameraHarness.UntilAsync(() => hanging.Requests.Count == asked + 2, "two at once");

        // The clock stands still: they all wait, and the good camera has its round.
        (await h.RoundAsync())!.Connectivity.ShouldBe(Connectivity.Online);
        hanging.Requests.Count.ShouldBe(asked + 2);

        release.SetResult();
        await Task.WhenAll(again);
    }

    [Fact]
    public async Task RTSP_U_026_Connecting_waits_for_no_camera_and_stopping_ends_all_rounds()
    {
        await using var h = await CameraHarness.CreateAsync();
        var release = new TaskCompletionSource();
        h.Device.Instead["GetSystemDateAndTime"] = _ => release.Task;

        await h.Connector.StartAsync(Ct);
        await CameraHarness.UntilAsync(() => h.Device.Count("GetSystemDateAndTime") == 1, "the first round");
        h.Context.Sink.ServerHealths.ShouldContain(s => s.ServerNativeId == "cameras" && s.Connectivity == Connectivity.Online);
        h.Context.Health.Status.ShouldBe(ConnectionStatus.Connected);

        await h.Connector.StopAsync(Ct);
        h.Context.Sink.TrackCallsAfterStop = true;
        release.SetResult();
        h.Context.FakeTime.Advance(TimeSpan.FromHours(1));
        h.Context.Sink.CallsAfterStopCount.ShouldBe(0);
        h.Device.Count("GetSystemDateAndTime").ShouldBe(1);
    }

    [Fact]
    public async Task RTSP_U_027_What_is_known_of_a_camera_is_reported_once_and_kept_over_a_restart()
    {
        await using var h = await CameraHarness.CreateAsync();
        await h.Connector.StartAsync(Ct);
        await CameraHarness.UntilAsync(() => h.Health() is not null, "the first round");
        var before = await h.Context.Store.GetAsync(CamerasConnector.InventoryHashKey, Ct);
        await CameraHarness.UntilAsync(() =>
        {
            h.Context.FakeTime.Advance(TimeSpan.FromSeconds(1));
            return h.Context.Sink.InventoryChanges.Count > 0;
        }, "the inventory");
        h.Context.Sink.InventoryChanges.ShouldHaveSingleItem().Devices.Single().VendorAttributes["model"].ShouldBe(WpValue.String("Dome \u0627"));
        await Eventually.UntilAsync(async () => await h.Context.Store.GetAsync(CamerasConnector.InventoryHashKey, Ct) is { } now && !now.SequenceEqual(before!), ct: Ct);
        await h.Connector.StopAsync(Ct);

        await h.RestartAsync();
        var camera = (await h.Connector.DescribeAsync(Ct)).Devices.Single();
        camera.VendorAttributes["serial"].ShouldBe(WpValue.String("SN-1"));
        camera.UnsupportedOptionalCapabilities.ShouldBe(["tamper"]);
    }

    [Fact]
    public async Task RTSP_U_028_A_camera_that_is_switched_off_is_not_asked_and_reported_anew_when_it_is_on()
    {
        await using var h = await CameraHarness.CreateAsync();
        await h.RoundAsync();
        var requests = h.Device.Requests.Count;
        h.Context.Devices.Disable(h.Gate.Key);

        (await h.RoundAsync(after: _minute)).ShouldBeNull();
        h.Device.Requests.Count.ShouldBe(requests);

        var reports = h.Context.Sink.DeviceHealths.Count;
        var handle = new DeviceHandle(h.Gate.Key, "video.camera", "1.0.0", new Dictionary<string, WpValue>(), []);
        h.Context.Devices.Add(handle);
        await h.Connector.RefreshAsync(new RefreshScope([handle], false), Ct);
        h.Context.Sink.DeviceHealths.Skip(reports).ShouldNotBeEmpty();
        h.Health()!.Connectivity.ShouldBe(Connectivity.Online);
    }

    [Fact]
    public async Task RTSP_U_023_Neither_a_log_nor_a_report_nor_the_store_holds_the_user_or_the_password()
    {
        await using var h = await CameraHarness.CreateAsync(password: "hunter-2-wrong");
        h.Device.StreamUri = $"rtsp://{OnvifTestDevice.User}:hunter-2-wrong@192.168.77.10:{h.Rtsp.Port}/{{0}}";
        h.Device.Auth = DeviceAuth.None;
        await h.RoundAsync();
        h.Device.Auth = DeviceAuth.Digest;
        await h.Connector.TestAsync(Ct);
        h.Device.Instead["GetSystemDateAndTime"] = Drop;
        for (var i = 0; i < CameraSession.OfflineAfter; i++)
        {
            await h.RoundAsync(after: TimeSpan.FromDays(1));
        }

        h.Logs.Entries.ShouldNotBeEmpty();
        var said = string.Join('\n', h.Logs.Entries.Select(e => e.RenderedMessage + e.Exception))
            + JsonSerializer.Serialize(h.Context.Sink.DeviceHealths) + string.Join('\n', h.Context.Sink.Properties)
            + string.Join('\n', (await h.Connector.DescribeAsync(Ct)).Devices.SelectMany(d => d.VendorAttributes)) + h.Gate.Streams;
        said.ShouldNotContain("hunter");
        said.ShouldNotContain("watch:");
    }

    [Fact]
    public async Task RTSP_U_018_The_connection_test_says_what_is_wrong_and_reports_nothing()
    {
        await using var h = await CameraHarness.CreateAsync(x => [CameraHarness.Onvif("gate", x.Device), new { id = "yard", mode = "rtsp", mainUrl = "rtsp://127.0.0.1:1/x" }]);

        var result = await h.Connector.TestAsync(Ct);
        result.Success.ShouldBeTrue();
        result.Message!.Args["good"].ShouldBe(1);
        result.Message.Args["wrong"].ShouldBe("yard");
        result.Identity!.Extra["camera.yard"].ShouldBe("warning: unreachable");

        h.Device.Instead["GetServices"] = c => OnvifTestDevice.FaultAsync(c, "NotAuthorized");
        result = await h.Connector.TestAsync(Ct);
        (result.Success, result.Failure, result.Message!.Key).ShouldBe((false, FailureCategory.AuthenticationFailed, "messages.problem.passwordRefused"));
        result.Message.Args["camera"].ShouldBe("Camera gate");
        h.Context.Sink.DeviceHealths.ShouldBeEmpty();
        h.Context.Sink.InventoryChanges.ShouldBeEmpty();
    }

    private static Task Drop(Microsoft.AspNetCore.Http.HttpContext context)
    {
        // The connection ends without an answer.
        context.Abort();
        return Task.CompletedTask;
    }
}
