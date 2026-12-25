using Shouldly;
using Watchpoint.Integration.Abstractions;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Testing.Fakes;
using Watchpoint.Integrations.Hosting.Tests.Harness;
using Watchpoint.Integrations.Loading;
using Watchpoint.Integrations.Loading.Video;
using Watchpoint.Integrations.Testing;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;
using Xunit;

namespace Watchpoint.Integrations.Hosting.Tests;

/// <summary>The video provider contract on its way through an isolated host (VID §5, IHO §5).</summary>
[Trait("layer", "U")]
[Trait("spec", "VID")]
public sealed class VideoBridgeTests
{
    private static readonly DeviceHandle _camera = new(new("srv", "cam-1"), "video.camera", "1.0.0", new Dictionary<string, WpValue> { ["channel"] = WpValue.Int(3) }, ["ptz"]);
    private static readonly DateTimeOffset _t0 = ScriptedVideoProvider.T0;

    private static readonly TestDeviceMap _cameras = Cameras();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task VID_U_028_Every_call_through_an_isolated_host_gives_what_the_provider_gives()
    {
        var connector = new VideoProbeConnector();
        await using var harness = await HostHarness.StartAsync(_ => connector);
        await using var remote = harness.Connector();
        var context = HostHarness.Context();
        context.Devices.Add(_camera);
        (await remote.InitializeAsync(context, Ct)).IsSuccess.ShouldBeTrue();
        ConnectorFeatures.Has<IVideoProvider>(remote, out var bridged).ShouldBeTrue();
        var direct = new ScriptedVideoProvider();

        (await DescribeAsync(bridged)).ShouldBe(await DescribeAsync(direct));
        connector.Calls.ShouldBe(direct.Calls);
        connector.Calls.Count.ShouldBe(20, "every method and every PTZ operation was called");

        await bridged.GetPresetsAsync(_camera, Ct);
        var seen = connector.LastCamera.ShouldNotBeNull();
        (seen.Key, seen.TypeId, seen.Attributes["channel"]).ShouldBe((_camera.Key, "video.camera", WpValue.Int(3)));
        seen.UnsupportedOptionalCapabilities.ShouldBe(["ptz"]);

        // The host has the devices of the connection: another one is nobody's camera.
        (await bridged.GetPresetsAsync(_camera with { Key = new("srv", "cam-2") }, Ct)).Error.Code.Value.ShouldBe(VideoProviderErrors.NoProvider);
        connector.Calls.Count.ShouldBe(21);

        // A refusal keeps its code, its kind and its arguments.
        connector.Refusal = VideoProviderErrors.UnsupportedError("playback");
        foreach (var error in new[]
        {
            (await bridged.GetLiveSourceAsync(_camera, StreamProfile.Main, Ct)).Error, (await bridged.PtzAsync(_camera, new PtzOperation.Stop(), Ct)).Error,
            (await bridged.GetSnapshotAsync(_camera, null, Ct)).Error, (await bridged.ReadExportAsync(new("e-1"), 0, 1, Ct)).Error,
        })
        {
            (error.Code.Value, error.Kind, error.Args["feature"]).ShouldBe((VideoProviderErrors.Unsupported, ErrorKind.Unprocessable, "playback"));
        }
    }

    [Fact]
    public async Task VID_U_064_The_largest_picture_passes_the_host_and_a_larger_one_is_refused_there()
    {
        var connector = new VideoProbeConnector { Picture = new byte[VideoSnapshot.MaxBytes] };
        connector.Picture[^1] = 7;
        await using var harness = await HostHarness.StartAsync(_ => connector);
        await using var remote = harness.Connector();
        var context = HostHarness.Context();
        context.Devices.Add(_camera);
        await remote.InitializeAsync(context, Ct);
        IVideoProvider video = remote;

        (await video.GetSnapshotAsync(_camera, null, Ct)).Value.Image.Span.SequenceEqual(connector.Picture).ShouldBeTrue();
        connector.Picture = new byte[VideoSnapshot.MaxBytes + 1];
        var refused = (await video.GetSnapshotAsync(_camera, null, Ct)).Error;
        (refused.Code.Value, refused.Args["max"]).ShouldBe((VideoProviderErrors.PictureTooLarge, "5242880"));

        connector.ReadsTooMuch = true;
        (await video.ReadExportAsync(new("e-1"), 0, 3, Ct)).Error.Code.Value.ShouldBe(VideoProviderErrors.SourceFailed);
    }

    [Fact]
    public async Task VID_U_028_A_connector_without_video_does_not_report_it()
    {
        await using var harness = await HostHarness.StartAsync(_ => new ProbeConnector());
        await using var remote = harness.Connector();
        await remote.InitializeAsync(HostHarness.Context(), Ct);
        ConnectorFeatures.Has<IVideoProvider>(remote).ShouldBeFalse();
    }

    [Fact]
    public async Task VID_U_061_A_call_that_is_not_complete_is_refused_before_the_provider()
    {
        var provider = new ScriptedVideoProvider();
        foreach (var json in new[]
        {
            "{}", """{"method":"live"}""", """{"method":"delete","camera":null}""", """{"method":"ptz","camera":{"serverNativeId":"srv","nativeId":"cam-1"},"ptz":{"kind":"focus","values":[]}}""",
            """{"method":"exportStatus"}""", """{"method":"exportStatus","handle":"e","more":1}""", "[]", "null",
        })
        {
            await Should.ThrowAsync<System.Text.Json.JsonException>(async () => await VideoCalls.ServeAsync(provider, _cameras, new(System.Text.Encoding.UTF8.GetBytes(json), default), Ct), json);
        }

        provider.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task VID_U_012_No_text_of_the_contract_shows_a_password_or_a_token()
    {
        var provider = new ScriptedVideoProvider();
        var source = (await provider.GetLiveSourceAsync(_camera, StreamProfile.Main, Ct)).Value;
        source.ToString().ShouldBe("StreamSource { rtsps://10.0.0.5:322, h264 }");
        source.Credentials!.ToString().ShouldBe("StreamCredentials");
        (source with { Url = new Uri("rtsp://viewer:hunter2@10.0.0.5/live") }).ToString().ShouldNotContain("hunter2");
        new VideoExportRequest([_camera], _t0, _t0, "video/mp4", "hunter2").ToString().ShouldNotContain("hunter2");

        VideoMessage sent = default;
        await VideoCalls.Remote((message, ct) =>
        {
            sent = message;
            return VideoCalls.ServeAsync(provider, _cameras, message, ct);
        }).StartExportAsync(new([_camera], _t0, _t0, "video/mp4", "hunter2"), Ct);
        System.Text.Encoding.UTF8.GetString(sent.Json.Span).ShouldContain("hunter2", customMessage: "the provider gets it");
        sent.ToString().ShouldNotContain("hunter2");
    }

    private static TestDeviceMap Cameras()
    {
        var map = new TestDeviceMap();
        map.Add(_camera);
        return map;
    }

    /// <summary>Calls everything and writes down the answers.</summary>
    private static async Task<string> DescribeAsync(IVideoProvider video)
    {
        List<string> answers = [];
        var capabilities = (await video.GetCapabilitiesAsync(_camera, Ct)).Value;
        answers.Add($"{capabilities.Live} {capabilities.Playback} {string.Join('/', capabilities.PlaybackSpeeds)} {capabilities.Ptz} {string.Join('/', capabilities.ExportFormats)} {capabilities.Snapshot}");
        foreach (var source in new[] { await video.GetLiveSourceAsync(_camera, StreamProfile.Sub, Ct), await video.GetPlaybackSourceAsync(_camera, _t0, 0.5, Ct) })
        {
            answers.Add($"{source.Value.Url.AbsoluteUri} {source.Value.Credentials?.User} {source.Value.Credentials?.Password} {source.Value.ExpiresAt:O} {source.Value.Codec} {source.Value.Audio}");
        }

        var timeline = (await video.GetTimelineAsync(_camera, _t0, _t0.AddHours(1), Ct)).Value;
        answers.Add($"{string.Join('/', timeline.Recordings)} {timeline.Motion.Count} {string.Join('/', timeline.Bookmarks)}");
        foreach (var operation in new PtzOperation[]
        {
            new PtzOperation.ContinuousMove(-0.5, 1, 0, TimeSpan.FromSeconds(1)), new PtzOperation.Stop(), new PtzOperation.GotoPreset("1"), new PtzOperation.Home(),
            new PtzOperation.ClickToCentre(0.1, 0.9, null), new PtzOperation.ClickToCentre(0.1, 0.9, 2), new PtzOperation.AreaZoom(0, 0.25, 0.5, 0.5), new PtzOperation.Focus(-1), new PtzOperation.Iris(1),
        })
        {
            (await video.PtzAsync(_camera, operation, Ct)).IsSuccess.ShouldBeTrue();
        }

        answers.Add(string.Join('/', (await video.GetPresetsAsync(_camera, Ct)).Value));
        var picture = (await video.GetSnapshotAsync(_camera, _t0.AddMinutes(-1), Ct)).Value;
        answers.Add($"{Convert.ToHexString(picture.Image.Span)} {picture.ContentType} {picture.At:O}");
        var export = (await video.StartExportAsync(new([_camera, _camera], _t0, _t0.AddHours(1), "video/mp4", "pw"), Ct)).Value;
        var status = (await video.GetExportStatusAsync(export, Ct)).Value;
        answers.Add($"{status.State} {status.Progress} {status.Bytes} {status.ContentType} {status.Message?.Key} {status.Message?.Args["disk"]}");
        answers.Add(Convert.ToHexString((await video.ReadExportAsync(export, 4, 3, Ct)).Value.Span));
        (await video.ReadExportAsync(export, 10, 3, Ct)).Value.Length.ShouldBe(0);
        (await video.CreateBookmarkAsync(_camera, _t0, TimeSpan.FromSeconds(9), "Zeichen «é»", Ct)).IsSuccess.ShouldBeTrue();
        return string.Join('\n', answers);
    }

    private sealed class VideoProbeConnector : ScriptedVideoProvider, IConnector
    {
        public ValueTask<Result> InitializeAsync(IConnectorContext context, CancellationToken ct) => ValueTask.FromResult(Result.Success());

        public ValueTask<ConnectionTestResult> TestAsync(CancellationToken ct) => ValueTask.FromResult(new ConnectionTestResult(true, null, null, null));

        public ValueTask StartAsync(CancellationToken ct) => ValueTask.CompletedTask;

        public ValueTask StopAsync(CancellationToken ct) => ValueTask.CompletedTask;

        public ValueTask<InventorySnapshot> DescribeAsync(CancellationToken ct) => ValueTask.FromResult(new InventorySnapshot([], [], true));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
