using Shouldly;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Cameras.Auth;
using Watchpoint.Integration.Cameras.Tests.Support;
using Watchpoint.Kernel.Security;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Values;
using Xunit;

namespace Watchpoint.Integration.Cameras.Tests;

/// <summary>What the node asks of a camera for a person: streams, pictures, moves.</summary>
public sealed class CameraVideoTests
{
    private const PtzFeatures Everything = PtzFeatures.ContinuousMove | PtzFeatures.Presets | PtzFeatures.Home | PtzFeatures.ClickToCentre | PtzFeatures.AreaZoom;
    private static readonly byte[] _jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DeviceHandle Camera(string id = CameraHarness.GateId) =>
        new(new DeviceKey(CamerasConnector.ServerNativeId, id), "video.camera", "1.0.0", new Dictionary<string, WpValue>(), []);

    private static ConnectorCommand Command(string name, string? preset = null, string id = CameraHarness.GateId) => new(Guid.Empty, Camera(id), name,
        preset is null ? new Dictionary<string, WpValue>() : new Dictionary<string, WpValue> { ["preset"] = WpValue.String(preset) }, default, 1, CommandPriority.Normal);

    [Fact]
    public async Task RTSP_U_013_The_capabilities_are_what_the_camera_said()
    {
        await using var h = await CameraHarness.CreateAsync();
        (await h.Connector.GetCapabilitiesAsync(Camera(), Ct)).Value.ShouldBe(new VideoCapabilities { Live = true }, "nothing is known yet, and nobody waits for the camera");
        h.Device.Requests.ShouldBeEmpty();

        await h.RoundAsync();

        (await h.Connector.GetCapabilitiesAsync(Camera(), Ct)).Value.ShouldBe(new VideoCapabilities { Live = true, SubStream = true, Snapshot = true, Audio = true, Ptz = Everything });
        (await h.Connector.GetCapabilitiesAsync(Camera("other"), Ct)).Error.Code.Value.ShouldBe(VideoProviderErrors.NoProvider);
    }

    [Theory]
    [InlineData(false, true, PtzFeatures.ContinuousMove | PtzFeatures.Presets | PtzFeatures.Home)]
    [InlineData(true, false, PtzFeatures.ContinuousMove | PtzFeatures.Presets | PtzFeatures.ClickToCentre | PtzFeatures.AreaZoom)]
    public async Task RTSP_U_006_Only_what_the_node_of_the_profile_can_is_offered(bool picture, bool home, PtzFeatures expected)
    {
        await using var h = await CameraHarness.CreateAsync();
        (h.Device.Ptz.KnowsPicture, h.Device.Ptz.KnowsHome) = (picture, home);
        await h.RoundAsync();

        (await h.Connector.GetCapabilitiesAsync(Camera(), Ct)).Value.Ptz.ShouldBe(expected);
        foreach (PtzOperation operation in picture ? [new PtzOperation.Home(), new PtzOperation.Focus(1), new PtzOperation.Iris(1)] : new PtzOperation[] { new PtzOperation.ClickToCentre(0, 0, null), new PtzOperation.AreaZoom(0, 0, 1, 1) })
        {
            (await h.Connector.PtzAsync(Camera(), operation, Ct)).Error.Code.Value.ShouldBe(VideoProviderErrors.Unsupported);
        }

        h.Device.Ptz.Done.ShouldBeEmpty();
    }

    [Fact]
    public async Task RTSP_U_006_A_camera_that_does_not_describe_its_node_can_do_the_least()
    {
        await using var h = await CameraHarness.CreateAsync();
        h.Device.Instead["GetNodes"] = c => OnvifTestDevice.FaultAsync(c, "ActionNotSupported");
        await h.RoundAsync();

        (await h.Connector.GetCapabilitiesAsync(Camera(), Ct)).Value.Ptz.ShouldBe(PtzFeatures.ContinuousMove | PtzFeatures.Presets);
    }

    [Fact]
    public async Task RTSP_U_006_Moves_presets_and_home_reach_the_camera()
    {
        await using var h = await CameraHarness.CreateAsync();
        await h.RoundAsync();
        foreach (PtzOperation operation in new PtzOperation[]
        {
            new PtzOperation.ContinuousMove(0.5, -0.25, 0, TimeSpan.FromSeconds(1)), new PtzOperation.Stop(), new PtzOperation.GotoPreset("2"), new PtzOperation.Home(),
        })
        {
            (await h.Connector.PtzAsync(Camera(), operation, Ct)).IsSuccess.ShouldBeTrue();
        }

        // An axis that stands still is named too: it may have been moving.
        h.Device.Ptz.Done.ShouldBe(["ContinuousMove p-main PanTilt(0.5 -0.25) Zoom(0) PT1S", "Stop p-main PanTilt() Zoom()", "GotoPreset p-main 2", "GotoHomePosition p-main"]);
        (await h.Connector.GetPresetsAsync(Camera(), Ct)).Value.ShouldBe([new PtzPreset("1", "Door"), new PtzPreset("2", "2")]);
        (await h.Connector.PtzAsync(Camera(), new PtzOperation.GotoPreset("9"), Ct)).Error.Code.Value.ShouldBe(VideoProviderErrors.PresetNotFound);
    }

    [Theory]
    [InlineData(0.5, 0.5, null, "PanTilt(0 0 TranslationSpaceFov)")]
    [InlineData(1.0, 0.0, null, "PanTilt(1 1 TranslationSpaceFov)")]
    [InlineData(0.0, 0.75, 2.0, "PanTilt(-1 -0.5 TranslationSpaceFov) Zoom(2 TranslationSpaceFov)")]
    public async Task RTSP_U_007_A_click_is_a_point_from_the_middle_upwards(double x, double y, double? factor, string expected)
    {
        await using var h = await CameraHarness.CreateAsync();
        await h.RoundAsync();

        (await h.Connector.PtzAsync(Camera(), new PtzOperation.ClickToCentre(x, y, factor), Ct)).IsSuccess.ShouldBeTrue();

        h.Device.Ptz.Done.ShouldBe(["RelativeMove p-main " + expected]);
    }

    [Fact]
    public async Task RTSP_U_007_An_area_is_its_middle_and_as_close_as_all_of_it_fits()
    {
        await using var h = await CameraHarness.CreateAsync();
        await h.RoundAsync();

        (await h.Connector.PtzAsync(Camera(), new PtzOperation.AreaZoom(0.5, 0, 0.25, 0.5), Ct)).IsSuccess.ShouldBeTrue();
        (await h.Connector.PtzAsync(Camera(), new PtzOperation.AreaZoom(0, 0, 0, 0), Ct)).IsSuccess.ShouldBeTrue();

        h.Device.Ptz.Done.ShouldBe(["RelativeMove p-main PanTilt(0.25 0.5 TranslationSpaceFov) Zoom(2 TranslationSpaceFov)",
            "RelativeMove p-main PanTilt(-1 1 TranslationSpaceFov) Zoom(100 TranslationSpaceFov)"]);
    }

    [Fact]
    public async Task RTSP_U_029_A_camera_without_a_limit_for_moves_is_stopped_by_the_connector()
    {
        await using var h = await CameraHarness.CreateAsync();
        (h.Device.Ptz.KnowsTimeout, h.Device.Ptz.KnowsZoom) = (false, false);
        await h.Connector.StartAsync(Ct);
        await CameraHarness.UntilAsync(() => h.Gate.State is not null, "the camera is known");
        var move = new PtzOperation.ContinuousMove(0.5, 0, 1, TimeSpan.FromSeconds(1));
        (await h.Connector.PtzAsync(Camera(), move, Ct)).IsSuccess.ShouldBeTrue();
        h.Context.FakeTime.Advance(TimeSpan.FromMilliseconds(900));
        (await h.Connector.PtzAsync(Camera(), move, Ct)).IsSuccess.ShouldBeTrue();
        h.Context.FakeTime.Advance(TimeSpan.FromMilliseconds(900));
        h.Device.Ptz.Done.ShouldBe(["ContinuousMove p-main PanTilt(0.5 0)", "ContinuousMove p-main PanTilt(0.5 0)"], "the time begins again with each move; there is no zoom");

        h.Context.FakeTime.Advance(TimeSpan.FromMilliseconds(100));
        await CameraHarness.UntilAsync(() => h.Device.Ptz.Done.Count == 3, "the connector stops it");
        h.Device.Ptz.Done[^1].ShouldStartWith("Stop ");

        // Somebody else's word ends the waiting, and so does the end of the connection.
        await h.Connector.PtzAsync(Camera(), move, Ct);
        await h.Connector.PtzAsync(Camera(), new PtzOperation.GotoPreset("1"), Ct);
        h.Context.FakeTime.Advance(TimeSpan.FromSeconds(5));
        await h.Connector.PtzAsync(Camera(), move, Ct);
        await h.Connector.StopAsync(Ct);
        h.Device.Ptz.Done.Skip(3).Select(d => d.Split(' ')[0]).ShouldBe(["ContinuousMove", "GotoPreset", "ContinuousMove", "Stop"]);
    }

    [Fact]
    public async Task RTSP_U_014_A_live_source_has_the_user_beside_the_address()
    {
        await using var h = await CameraHarness.CreateAsync();

        // Nobody has looked at the camera yet: the question does.
        var main = (await h.Connector.GetLiveSourceAsync(Camera(), StreamProfile.Auto, Ct)).Value;
        var sub = (await h.Connector.GetLiveSourceAsync(Camera(), StreamProfile.Sub, Ct)).Value;

        main.ShouldBe(new StreamSource(new Uri($"rtsp://127.0.0.1:{h.Rtsp.Port}/p-main"), new StreamCredentials(OnvifTestDevice.User, OnvifTestDevice.Password), null, "h264", main.Audio));
        (sub.Url.AbsolutePath, sub.Codec).ShouldBe(("/p-sub", "h264"));
        main.ToString().ShouldNotContain(OnvifTestDevice.User);
        h.Device.Count("GetSystemDateAndTime").ShouldBe(1, "a camera that is known is not asked again");
    }

    [Fact]
    public async Task RTSP_U_014_A_camera_that_was_gone_is_looked_at_when_somebody_wants_to_see_it()
    {
        await using var h = await CameraHarness.CreateAsync();
        h.Device.Down = true;
        (await h.Connector.GetLiveSourceAsync(Camera(), StreamProfile.Main, Ct)).Error.Code.Value.ShouldBe(VideoProviderErrors.Offline);

        h.Device.Down = false;
        (await h.Connector.GetLiveSourceAsync(Camera(), StreamProfile.Main, Ct)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task RTSP_U_022_The_gateway_does_not_get_a_password_that_the_stream_refused()
    {
        await using var h = await CameraHarness.CreateAsync(password: "wrong-9999");
        h.Device.Auth = DeviceAuth.None;

        (await h.Connector.GetLiveSourceAsync(Camera(), StreamProfile.Main, Ct)).Error.Code.Value.ShouldBe(VideoProviderErrors.SignInRefused);

        h.Gate.Problem.ShouldBe(CameraProblems.PasswordRefused);
        h.Gate.Streams!.Main.ShouldNotBeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RTSP_U_032_The_gateway_gets_no_password_that_it_would_send_in_clear(bool fromTheBeginning)
    {
        await using var h = await CameraHarness.CreateAsync();
        if (!fromTheBeginning)
        {
            (await h.Connector.GetLiveSourceAsync(Camera(), StreamProfile.Main, Ct)).IsSuccess.ShouldBeTrue();
            h.Context.FakeTime.Advance(CameraSession.StreamInterval);
        }

        h.Rtsp.Challenge = "Basic realm=\"c\"\r\nWWW-Authenticate: " + DigestCheck.Challenge;
        if (!fromTheBeginning)
        {
            await h.RoundAsync();
        }

        (await h.Connector.GetLiveSourceAsync(Camera(), StreamProfile.Main, Ct)).Error.Code.Value.ShouldBe(VideoProviderErrors.SourceFailed);
        h.Gate.State!.Reason.ShouldBe(CameraProblems.PasswordInClear);
        h.Rtsp.Requests.ShouldAllBe(r => !r.Contains("Basic"));

        h.Rtsp.Challenge = DigestCheck.Challenge;
        await h.RoundAsync(after: AccessGuard.First);
        (await h.Connector.GetLiveSourceAsync(Camera(), StreamProfile.Main, Ct)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task RTSP_U_032_A_stream_that_could_not_be_asked_is_not_handed_over_and_asked_when_somebody_wants_it()
    {
        await using var h = await CameraHarness.CreateAsync();
        h.Rtsp.Instead = "RTSP/1.0 404 Not Found\r\nCSeq: 1\r\n\r\n"u8.ToArray();
        (await h.Connector.GetLiveSourceAsync(Camera(), StreamProfile.Main, Ct)).Error.Code.Value.ShouldBe(VideoProviderErrors.SourceFailed);

        h.Rtsp.Instead = null;
        (await h.Connector.GetLiveSourceAsync(Camera(), StreamProfile.Main, Ct)).IsSuccess.ShouldBeTrue("it does not wait for the next round");
    }

    [Fact]
    public async Task RTSP_U_032_A_sub_stream_of_another_server_is_asked_too()
    {
        await using var other = new RtspTestServer { Challenge = "Basic realm=\"c\"" };
        await using var h = await CameraHarness.CreateAsync(x => [new { id = "gate", deviceServiceUrl = x.Device.Address, subUrl = other.Stream }]);

        (await h.Connector.GetLiveSourceAsync(Camera(), StreamProfile.Sub, Ct)).Error.Code.Value.ShouldBe(VideoProviderErrors.SourceFailed);

        h.Gate.Problem.ShouldBe(CameraProblems.PasswordInClear);
    }

    [Fact]
    public async Task RTSP_U_033_A_stream_whose_certificate_is_another_one_by_now_is_not_handed_over()
    {
        await using var h = await CameraHarness.CreateAsync();
        (await h.Connector.GetLiveSourceAsync(Camera(), StreamProfile.Main, Ct)).IsSuccess.ShouldBeTrue();
        h.Device.StreamUri = $"rtsps://192.168.77.10:{h.Device.Address.Port}/{{0}}";

        // A day later the camera reports another address; what listens there has no certificate that is trusted.
        await h.RoundAsync(after: CameraSession.StreamsValid);

        h.Gate.Problem.ShouldBe(CameraProblems.CertificateNotTrusted);
        (await h.Connector.GetLiveSourceAsync(Camera(), StreamProfile.Main, Ct)).Error.Code.Value.ShouldBe(VideoProviderErrors.SourceFailed);
    }

    [Fact]
    public async Task RTSP_U_034_The_main_stream_is_not_held_back_by_the_silent_server_of_the_sub_stream()
    {
        var other = new RtspTestServer();
        await other.DisposeAsync();
        await using var h = await CameraHarness.CreateAsync(x => [new { id = "gate", deviceServiceUrl = x.Device.Address, subUrl = other.Stream }]);

        (await LiveAsync(h, StreamProfile.Main)).ShouldBeNull();
        (await LiveAsync(h, StreamProfile.Sub)).ShouldBe(VideoProviderErrors.SourceFailed, "nobody has seen what is there");
        h.Gate.Problem.ShouldBeNull("the camera is its main stream");
    }

    [Fact]
    public async Task RTSP_U_034_The_sub_stream_is_not_held_back_by_the_silent_server_of_the_main_stream()
    {
        await using var other = new RtspTestServer();
        await using var h = await CameraHarness.CreateAsync(x => [new { id = "gate", deviceServiceUrl = x.Device.Address, subUrl = other.Stream }]);
        await h.Rtsp.DisposeAsync();

        (await LiveAsync(h, StreamProfile.Sub)).ShouldBeNull();
        (await LiveAsync(h, StreamProfile.Main)).ShouldBe(VideoProviderErrors.SourceFailed);
    }

    [Fact]
    public async Task RTSP_U_034_A_sub_stream_with_the_wrong_certificate_holds_back_itself_alone()
    {
        using var certificate = TestCertificate.Create();
        await using var other = new RtspTestServer(certificate);
        await using var h = await CameraHarness.CreateAsync(x => [new { id = "gate", deviceServiceUrl = x.Device.Address, subUrl = other.Stream }]);

        (await LiveAsync(h, StreamProfile.Sub)).ShouldBe(VideoProviderErrors.SourceFailed);
        (await LiveAsync(h, StreamProfile.Main)).ShouldBeNull();
        h.Gate.Problem.ShouldBe(CameraProblems.CertificateNotTrusted);
        other.Requests.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RTSP_U_034_A_stream_that_moved_to_a_server_nobody_has_seen_is_not_handed_over(bool sameAddressWithoutTls)
    {
        using var certificate = TestCertificate.Create();
        await using var encrypted = new RtspTestServer(certificate);
        var nobody = new RtspTestServer();
        await nobody.DisposeAsync();
        await using var h = await CameraHarness.CreateAsync(x =>
            [new { id = "gate", deviceServiceUrl = x.Device.Address, pinSha256 = Convert.ToHexString(ServerCertificate.PublicKeySha256(certificate)) }]);
        h.Device.StreamUri = $"rtsps://192.168.77.10:{encrypted.Port}/{{0}}";
        (await LiveAsync(h, StreamProfile.Main)).ShouldBeNull();

        h.Device.StreamUri = sameAddressWithoutTls ? $"rtsp://192.168.77.10:{encrypted.Port}/{{0}}" : $"rtsps://192.168.77.10:{nobody.Port}/{{0}}";
        await h.RoundAsync(after: CameraSession.StreamsValid);

        h.Gate.Problem.ShouldBe(CameraProblems.StreamFailed);
        (await LiveAsync(h, StreamProfile.Main)).ShouldBe(VideoProviderErrors.SourceFailed);
        (await LiveAsync(h, StreamProfile.Sub)).ShouldBe(VideoProviderErrors.SourceFailed);
    }

    [Fact]
    public async Task RTSP_U_034_A_server_that_wants_the_clear_password_by_now_counts_as_not_seen()
    {
        await using var other = new RtspTestServer();
        await using var h = await CameraHarness.CreateAsync(x => [new { id = "gate", deviceServiceUrl = x.Device.Address, subUrl = other.Stream }]);
        (await LiveAsync(h, StreamProfile.Sub)).ShouldBeNull();
        other.Challenge = "Basic realm=\"c\"";
        await h.RoundAsync(after: CameraSession.StreamInterval);

        // The main stream is good again and opens the guard; the other server cannot be asked any more.
        await other.DisposeAsync();
        await h.RoundAsync(after: AccessGuard.First);

        (await LiveAsync(h, StreamProfile.Main)).ShouldBeNull();
        (await LiveAsync(h, StreamProfile.Sub)).ShouldBe(VideoProviderErrors.SourceFailed);
    }

    [Fact]
    public async Task RTSP_U_015_A_picture_is_one_or_an_error()
    {
        await using var h = await CameraHarness.CreateAsync();
        (await h.Connector.GetSnapshotAsync(Camera(), null, Ct)).Error.Code.Value.ShouldBe(VideoProviderErrors.Unsupported, "the node takes one from the stream");
        await h.RoundAsync();
        async Task<string> AskAsync(byte[] answer)
        {
            h.Device.Instead["GET"] = async c =>
            {
                c.Response.ContentType = "text/html";
                await c.Response.Body.WriteAsync(answer);
            };
            var picture = await h.Connector.GetSnapshotAsync(Camera(), null, Ct);
            return picture.TryGetValue(out var image, out var error) ? $"{image.ContentType} {image.Image.Length}" : error.Code.Value;
        }

        (await AskAsync(_jpeg)).ShouldBe("image/jpeg 7");
        (await AskAsync([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0])).ShouldBe("image/png 9");
        (await AskAsync("<html>"u8.ToArray())).ShouldBe(VideoProviderErrors.SourceFailed);
        (await AskAsync([.. _jpeg, .. new byte[VideoSnapshot.MaxBytes]])).ShouldBe(VideoProviderErrors.PictureTooLarge);
        (await h.Connector.GetSnapshotAsync(Camera(), TestTime.CreateProvider().GetUtcNow(), Ct)).Error.Code.Value.ShouldBe(VideoProviderErrors.Unsupported);
    }

    [Fact]
    public async Task RTSP_U_016_Commands_move_the_camera_and_look_at_it()
    {
        await using var h = await CameraHarness.CreateAsync();
        (await h.Connector.ExecuteAsync(Command("health.refresh"), Ct)).Outcome.ShouldBe(CommandOutcome.Succeeded);
        h.Health()!.Connectivity.ShouldBe(Connectivity.Online);

        (await h.Connector.ExecuteAsync(Command("ptz.home"), Ct)).Outcome.ShouldBe(CommandOutcome.Succeeded);
        (await h.Connector.ExecuteAsync(Command("ptz.gotoPreset", "1"), Ct)).Outcome.ShouldBe(CommandOutcome.Succeeded);
        h.Device.Ptz.Done.ShouldBe(["GotoHomePosition p-main", "GotoPreset p-main 1"]);

        async Task<(CommandOutcome, FailureCategory?, string?)> RunAsync(ConnectorCommand command)
        {
            var result = await h.Connector.ExecuteAsync(command, Ct);
            return (result.Outcome, result.Failure, result.Message?.Key);
        }

        (await RunAsync(Command("ptz.gotoPreset", "9"))).ShouldBe((CommandOutcome.Failed, FailureCategory.InvalidState, CamerasMessages.PresetNotFound));
        (await RunAsync(Command("ptz.home", id: "other"))).ShouldBe((CommandOutcome.Failed, FailureCategory.InvalidState, CamerasMessages.CameraUnknown));
        (await RunAsync(Command("ptz.gotoPreset"))).Item1.ShouldBe(CommandOutcome.NotSupported);
        (await RunAsync(Command("openable.open"))).Item1.ShouldBe(CommandOutcome.NotSupported);
        h.Device.Instead["GotoHomePosition"] = c => OnvifTestDevice.FaultAsync(c, "NoHomePosition");
        (await RunAsync(Command("ptz.home"))).ShouldBe((CommandOutcome.Failed, FailureCategory.RefusedBySystem, CamerasMessages.MoveRefused));
        h.Device.Down = true;
        (await RunAsync(Command("ptz.home"))).ShouldBe((CommandOutcome.Failed, FailureCategory.DeviceOffline, CamerasMessages.CameraOffline));
    }

    [Fact]
    public async Task RTSP_U_016_A_command_ends_at_its_deadline_when_the_camera_hangs()
    {
        await using var h = await CameraHarness.CreateAsync();
        await h.RoundAsync();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        h.Device.Instead["GotoHomePosition"] = async c =>
        {
            var gone = new TaskCompletionSource();
            await using var ends = c.RequestAborted.Register(gone.SetResult);
            await deadline.CancelAsync();
            await gone.Task;
        };

        await Should.ThrowAsync<OperationCanceledException>(async () => await h.Connector.ExecuteAsync(Command("ptz.home"), deadline.Token));

        (await h.Connector.ExecuteAsync(Command("ptz.gotoPreset", "1"), Ct)).Outcome.ShouldBe(CommandOutcome.Succeeded, "it holds up nothing");
    }

    [Fact]
    public async Task RTSP_U_022_A_move_that_is_refused_is_not_sent_again_at_once()
    {
        await using var h = await CameraHarness.CreateAsync();
        await h.RoundAsync();
        h.Device.Instead["ContinuousMove"] = c => OnvifTestDevice.FaultAsync(c, "NotAuthorized");
        for (var i = 0; i < 5; i++)
        {
            var refused = (await h.Connector.PtzAsync(Camera(), new PtzOperation.ContinuousMove(1, 0, 0, TimeSpan.FromSeconds(1)), Ct)).Error;
            (refused.Code.Value, refused.Args["minutes"]).ShouldBe((VideoProviderErrors.SignInRefused, 2), "it says when it is tried again");
        }

        h.Device.Count("ContinuousMove").ShouldBe(1);
        (await h.Connector.GetSnapshotAsync(Camera(), null, Ct)).Error.Code.Value.ShouldBe(VideoProviderErrors.SignInRefused);
        h.Device.Count("GET").ShouldBe(0);
        var command = await h.Connector.ExecuteAsync(Command("ptz.home"), Ct);
        (command.Failure, command.Message!.Key, command.Message.Args["minutes"]).ShouldBe((FailureCategory.AuthenticationFailed, CamerasMessages.PasswordNotSent, 2));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RTSP_U_029_A_move_that_the_camera_had_accepted_is_ended_although_it_refuses_the_password_now(bool byPerson)
    {
        await using var h = await CameraHarness.CreateAsync();
        h.Device.Ptz.KnowsTimeout = false;
        await h.RoundAsync();
        var move = new PtzOperation.ContinuousMove(0.5, 0, 0, TimeSpan.FromSeconds(1));
        (await h.Connector.PtzAsync(Camera(), move, Ct)).IsSuccess.ShouldBeTrue();
        h.Device.Instead["GetPresets"] = c => OnvifTestDevice.FaultAsync(c, "NotAuthorized");
        (await h.Connector.GetPresetsAsync(Camera(), Ct)).Error.Code.Value.ShouldBe(VideoProviderErrors.SignInRefused);

        // It is not sent, and so the move before it still has to end.
        (await h.Connector.PtzAsync(Camera(), move, Ct)).Error.Code.Value.ShouldBe(VideoProviderErrors.SignInRefused);
        h.Device.Count("ContinuousMove").ShouldBe(2, "once with a limit, which it does not know, and once without");
        h.Device.Instead["Stop"] = c => OnvifTestDevice.FaultAsync(c, "NotAuthorized");
        if (byPerson)
        {
            await h.Connector.PtzAsync(Camera(), new PtzOperation.Stop(), Ct);
        }

        h.Context.FakeTime.Advance(TimeSpan.FromSeconds(1));
        await CameraHarness.UntilAsync(() => h.Device.Count("Stop") == 1, "it goes out");

        await h.Connector.PtzAsync(Camera(), new PtzOperation.Stop(), Ct);
        await h.Gate.Video.EndAsync(Ct);
        h.Device.Count("Stop").ShouldBe(1, "once");
        h.Gate.Refusal!.NextTry.ShouldBe(h.Context.FakeTime.GetUtcNow() + AccessGuard.First - TimeSpan.FromSeconds(1), "that was no try");
    }

    [Fact]
    public async Task RTSP_U_012_A_camera_with_RTSP_only_has_its_streams_and_nothing_else()
    {
        await using var h = await CameraHarness.CreateAsync(x => [new { id = "gate", mode = "rtsp", mainUrl = $"rtsp://127.0.0.1:{x.Rtsp.Port}/one" }]);

        var source = (await h.Connector.GetLiveSourceAsync(Camera(), StreamProfile.Sub, Ct)).Value;

        source.Url.AbsolutePath.ShouldBe("/one", "there is no sub stream");
        var can = (await h.Connector.GetCapabilitiesAsync(Camera(), Ct)).Value;
        (can.Live, can.SubStream, can.Snapshot, can.Ptz).ShouldBe((true, false, false, PtzFeatures.None));
        (await h.Connector.PtzAsync(Camera(), new PtzOperation.Stop(), Ct)).Error.Code.Value.ShouldBe(VideoProviderErrors.Unsupported);
        (await h.Connector.GetPresetsAsync(Camera(), Ct)).Value.ShouldBeEmpty();
    }

    /// <summary>The error, or <see langword="null"/> when the gateway gets the source.</summary>
    private static async Task<string?> LiveAsync(CameraHarness h, StreamProfile profile) =>
        (await h.Connector.GetLiveSourceAsync(Camera(), profile, Ct)).TryGetValue(out _, out var error) ? null : error.Code.Value;
}
