using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Simulator.Engine;
using Watchpoint.Integration.Simulator.Engine.Video;
using Watchpoint.Kernel.Values;
using Xunit;

namespace Watchpoint.Integration.Simulator.Tests;

/// <summary>The cameras of the simulator (C-SIM §6.7).</summary>
public sealed class SimulatedCameraTests
{
    private static readonly DateTimeOffset _now = new(2026, 12, 25, 10, 20, 30, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void SIM_U_042_A_site_has_cameras_only_when_asked()
    {
        SiteGenerator.Generate(new SimulatorSettings()).Devices.ShouldNotContain(d => d.TypeId == "video.camera");
        var cameras = SiteGenerator.Generate(new SimulatorSettings(Cameras: 3)).Devices.Where(d => d.TypeId == "video.camera").ToList();
        cameras.Select(c => c.NativeId).ShouldBe(["cam-0001", "cam-0002", "cam-0003"]);
        cameras.Select(c => c.UnsupportedOptionalCapabilities.Contains("ptz")).ShouldBe([false, true, false]);
    }

    [Fact]
    public async Task SIM_U_042_More_cameras_than_a_site_can_have_are_refused()
    {
        await using var connector = new SimulatorConnector();
        var refused = await connector.InitializeAsync(new TestConnectorContext(JsonSerializer.SerializeToElement(new { cameras = 201 }), new FakeTimeProvider(_now)), Ct);
        refused.Error.FieldErrors.Single().Path.ShouldBe("/cameras");
    }

    [Fact]
    public void SIM_U_043_The_pictures_are_h264_that_a_reader_of_the_standard_understands()
    {
        var frame = new VideoFrame(20, 12);
        var encoder = new RawH264Encoder(20, 12);
        var reader = new RawH264Reader();
        var motion = new CameraMotion();
        var wanted = new byte[384];
        for (var i = 0; i < 24; i++)
        {
            var at = _now.AddMinutes(2).AddMilliseconds(200 * i);
            if (i == 12)
            {
                motion.Move(1, 0.5, 1, TimeSpan.FromSeconds(1), at);
            }

            TestScene.Draw(frame, "cam-0001", motion.At(at), at);
            var types = reader.Read(encoder.Encode(frame, key: i == 20));

            types.ShouldBe(i is 0 or 20 ? [9, 7, 8, 5] : [9, 1]);
            reader.Size.ShouldBe((20, 12));
            for (var block = 0; block < 240; block++)
            {
                frame.ReadBlock(block, wanted);
                reader.Block(block).SequenceEqual(wanted).ShouldBeTrue($"picture {i}, block {block}");
            }

            // Nothing moves within a second: nothing is sent.
            if (i is 1 or 2)
            {
                reader.Sent.ShouldBe(0);
            }
        }
    }

    [Fact]
    public void SIM_U_044_A_camera_moves_until_its_limit()
    {
        var motion = new CameraMotion();
        motion.Move(0.5, 0, 0, TimeSpan.FromSeconds(1), _now);
        motion.At(_now.AddSeconds(0.5)).Pan.ShouldBe(15, 0.01);
        motion.At(_now.AddSeconds(5)).Pan.ShouldBe(30, 0.01, "it stopped by itself");
        motion.IsMoving(_now.AddSeconds(5)).ShouldBeFalse();

        motion.Move(1, 1, 1, TimeSpan.FromSeconds(1), _now.AddSeconds(5));
        motion.Stop(_now.AddSeconds(5.5));
        var stopped = motion.At(_now.AddSeconds(9));
        stopped.ShouldBe(motion.At(_now.AddSeconds(5.5)));
        stopped.Zoom.ShouldBe(Math.Sqrt(2), 0.01);

        motion.Go(_ => new CameraView(190, 90, 50), _now.AddSeconds(9));
        motion.At(_now.AddSeconds(9)).ShouldBe(new CameraView(-170, 45, 10), "all the way round, but not over the top");
    }

    [Fact]
    public async Task SIM_U_045_The_stream_needs_its_password_and_shows_the_time()
    {
        await using var connector = await StartAsync();
        var source = (await connector.GetLiveSourceAsync(Camera(1), StreamProfile.Main, Ct)).Value;
        source.Url.IsLoopback.ShouldBeTrue();
        source.Url.UserInfo.ShouldBeEmpty();
        using var client = new HttpClient();

        (await client.GetAsync(source.Url, Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        client.DefaultRequestHeaders.Authorization = Basic(source.Credentials! with { Password = "guess" });
        (await client.GetAsync(source.Url, Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        client.DefaultRequestHeaders.Authorization = Basic(source.Credentials);
        (await client.GetAsync(new Uri(source.Url, "/live/cam-9999/main"), Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var frame = new VideoFrame(20, 12);
        TestScene.Draw(frame, "cam-0001", CameraView.Home, _now);
        (await FirstPictureAsync(client, source.Url, frame)).ShouldBeTrue();

        var small = new VideoFrame(10, 6);
        TestScene.Draw(small, "cam-0001", CameraView.Home, _now);
        (await FirstPictureAsync(client, (await connector.GetLiveSourceAsync(Camera(1), StreamProfile.Sub, Ct)).Value.Url, small)).ShouldBeTrue();
    }

    [Fact]
    public async Task SIM_U_046_A_recording_shows_the_time_asked_for_and_there_is_none_in_the_gaps()
    {
        await using var connector = await StartAsync();
        var start = _now.AddHours(-3).AddMinutes(1);
        var source = (await connector.GetPlaybackSourceAsync(Camera(1), start, 2, Ct)).Value;
        using var client = new HttpClient();
        client.DefaultRequestHeaders.Authorization = Basic(source.Credentials!);
        var frame = new VideoFrame(20, 12);
        TestScene.Draw(frame, "cam-0001", CameraView.Home, start);
        (await FirstPictureAsync(client, source.Url, frame)).ShouldBeTrue();

        foreach (var none in new[] { _now.AddMinutes(1), _now.AddDays(-8), new DateTimeOffset(2026, 12, 25, 8, 57, 0, TimeSpan.Zero) })
        {
            (await connector.GetPlaybackSourceAsync(Camera(1), none, 1, Ct)).Error.Code.Value.ShouldBe(VideoProviderErrors.NoRecording);
        }

        (await connector.GetPlaybackSourceAsync(Camera(3), start, 1, Ct)).Error.Code.Value.ShouldBe(VideoProviderErrors.Unsupported);
        (await connector.GetCapabilitiesAsync(Camera(3), Ct)).Value.Playback.ShouldBeFalse();
        (await connector.GetCapabilitiesAsync(Camera(2), Ct)).Value.Ptz.ShouldBe(PtzFeatures.None);

        (await connector.CreateBookmarkAsync(Camera(1), start, null, "Porte", Ct)).IsSuccess.ShouldBeTrue();
        var timeline = (await connector.GetTimelineAsync(Camera(1), new(2026, 12, 25, 7, 0, 0, TimeSpan.Zero), new(2026, 12, 26, 0, 0, 0, TimeSpan.Zero), Ct)).Value;
        timeline.Recordings.Select(r => (r.From.Hour, r.To.Hour, r.To.Minute)).ShouldBe([(7, 7, 55), (8, 8, 55), (9, 10, 20)]);
        timeline.Motion.Count.ShouldBe(21);
        timeline.Bookmarks.ShouldBe([new(start, null, "Porte")]);
    }

    [Fact]
    public async Task SIM_U_050_A_picture_is_a_png_of_now_or_of_the_recording()
    {
        await using var connector = await StartAsync();
        var live = (await connector.GetSnapshotAsync(Camera(1), null, Ct)).Value;
        (live.ContentType, live.At).ShouldBe(("image/png", _now));
        var pixels = Pixels(live.Image.ToArray());

        (await connector.PtzAsync(Camera(1), new PtzOperation.ClickToCentre(0.9, 0.5, 2), Ct)).IsSuccess.ShouldBeTrue();
        Pixels((await connector.GetSnapshotAsync(Camera(1), null, Ct)).Value.Image.ToArray()).ShouldNotBe(pixels, "the camera looks elsewhere");
        var recorded = (await connector.GetSnapshotAsync(Camera(1), _now.AddHours(-3).AddMinutes(1), Ct)).Value;
        recorded.At.ShouldBe(_now.AddHours(-3).AddMinutes(1));
        Pixels(recorded.Image.ToArray()).ShouldNotBe(pixels);

        (await connector.GetSnapshotAsync(Camera(3), _now.AddHours(-3).AddMinutes(1), Ct)).Error.Code.Value.ShouldBe(VideoProviderErrors.Unsupported);
        (await connector.GetSnapshotAsync(Camera(4), null, Ct)).Error.Code.Value.ShouldBe(VideoProviderErrors.Unsupported);
        ((await connector.GetCapabilitiesAsync(Camera(4), Ct)).Value.Snapshot, (await connector.GetCapabilitiesAsync(Camera(1), Ct)).Value.Snapshot).ShouldBe((false, true));
        (await connector.GetSnapshotAsync(Camera(1), _now.AddDays(-8), Ct)).Error.Code.Value.ShouldBe(VideoProviderErrors.NoRecording);
    }

    [Fact]
    public async Task SIM_U_051_The_last_hour_is_recorded_at_any_minute()
    {
        var now = new DateTimeOffset(2026, 12, 25, 10, 58, 30, TimeSpan.Zero);
        var time = new FakeTimeProvider(now);
        await using var connector = await StartAsync(time);
        var justNow = now.AddSeconds(-10);
        (await connector.CreateBookmarkAsync(Camera(1), justNow, null, "Porte", Ct)).IsSuccess.ShouldBeTrue();
        (await connector.GetSnapshotAsync(Camera(1), justNow, Ct)).IsSuccess.ShouldBeTrue();
        (await connector.GetPlaybackSourceAsync(Camera(1), justNow, 1, Ct)).IsSuccess.ShouldBeTrue();

        // The end of the hour before the last is a gap, that of the last is none yet.
        (await connector.GetPlaybackSourceAsync(Camera(1), now.AddMinutes(-121.5), 1, Ct)).Error.Code.Value.ShouldBe(VideoProviderErrors.NoRecording);
        (await connector.GetPlaybackSourceAsync(Camera(1), now.AddMinutes(-61.5), 1, Ct)).IsSuccess.ShouldBeTrue();
        var recordings = (await connector.GetTimelineAsync(Camera(1), now.AddHours(-3), now, Ct)).Value.Recordings;
        recordings.ShouldBe([new(now.AddMinutes(-178.5), now.AddMinutes(-123.5)), new(now.AddMinutes(-118.5), now)]);

        // What the timeline shows plays from its start a little later too.
        time.Advance(TimeSpan.FromSeconds(2));
        (await connector.GetPlaybackSourceAsync(Camera(1), recordings[^1].From, 1, Ct)).IsSuccess.ShouldBeTrue();
    }

    /// <summary>The rows of a PNG file of 320×192, each with its filter byte.</summary>
    private static byte[] Pixels(byte[] file)
    {
        file[..8].ShouldBe([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        (BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(16)), BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(20))).ShouldBe((320, 192));
        var length = BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(33));
        Encoding.ASCII.GetString(file, 37, 4).ShouldBe("IDAT");

        // The checksum of the last, empty part is the same in every PNG file.
        file[^12..].ShouldBe([0, 0, 0, 0, 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82]);
        using var packed = new ZLibStream(new MemoryStream(file, 41, length), CompressionMode.Decompress);
        using var rows = new MemoryStream();
        packed.CopyTo(rows);
        rows.Length.ShouldBe(192 * ((320 * 3) + 1));
        return rows.ToArray();
    }

    [Fact]
    public async Task SIM_U_047_Presets_are_reached_by_command_and_by_ptz_and_an_unknown_one_is_refused()
    {
        await using var connector = await StartAsync();
        (await connector.GetPresetsAsync(Camera(1), Ct)).Value.Select(p => p.Id).ShouldBe(["1", "2", "3"]);

        (await ExecuteAsync(connector, 1, "ptz.gotoPreset", ("preset", WpValue.String("2")))).Outcome.ShouldBe(CommandOutcome.Succeeded);
        connector.Cameras.ViewOf("cam-0001").ShouldBe(new CameraView(90, -10, 2));
        (await ExecuteAsync(connector, 1, "ptz.gotoPreset", ("preset", WpValue.String("9")))).Failure.ShouldBe(FailureCategory.InvalidState);
        (await ExecuteAsync(connector, 1, "ptz.home")).Outcome.ShouldBe(CommandOutcome.Succeeded);
        connector.Cameras.ViewOf("cam-0001").ShouldBe(CameraView.Home);
        (await ExecuteAsync(connector, 2, "ptz.home")).Outcome.ShouldNotBe(CommandOutcome.Succeeded);

        (await connector.PtzAsync(Camera(1), new PtzOperation.GotoPreset("3"), Ct)).IsSuccess.ShouldBeTrue();
        (await connector.PtzAsync(Camera(1), new PtzOperation.ClickToCentre(1, 0.5, 2), Ct)).IsSuccess.ShouldBeTrue();
        connector.Cameras.ViewOf("cam-0001").ShouldBe(new CameraView(-150, -20, 2));
        (await connector.PtzAsync(Camera(1), new PtzOperation.Focus(1), Ct)).Error.Code.Value.ShouldBe(VideoProviderErrors.Unsupported);
        (await connector.PtzAsync(Camera(2), new PtzOperation.Stop(), Ct)).Error.Code.Value.ShouldBe(VideoProviderErrors.Unsupported);

        connector.EmbeddedSite!.GetDeviceState("cam-0001")!.IsOnline = false;
        (await connector.PtzAsync(Camera(1), new PtzOperation.Home(), Ct)).Error.Code.Value.ShouldBe(VideoProviderErrors.Offline);
        (await connector.GetLiveSourceAsync(Camera(1), StreamProfile.Main, Ct)).Error.Code.Value.ShouldBe(VideoProviderErrors.Offline);
    }

    [Fact]
    public async Task SIM_U_048_An_export_is_a_file_with_the_pictures_of_each_camera()
    {
        var time = new FakeTimeProvider(_now);
        await using var connector = await StartAsync(time);
        var from = _now.AddHours(-1);
        (await connector.StartExportAsync(new([Camera(1), Camera(3)], from, from.AddMinutes(1), "application/zip", null), Ct)).Error.Code.Value.ShouldBe(VideoProviderErrors.Unsupported);

        var export = (await connector.StartExportAsync(new([Camera(1), Camera(2)], from, from.AddMinutes(1), "application/zip", null), Ct)).Value;
        (await connector.GetExportStatusAsync(export, Ct)).Value.State.ShouldBe(VideoExportState.Running);
        time.Advance(TimeSpan.FromSeconds(2));
        VideoExportStatus status;
        while ((status = (await connector.GetExportStatusAsync(export, Ct)).Value).State == VideoExportState.Running)
        {
            await Task.Yield();
        }

        status.State.ShouldBe(VideoExportState.Ready);
        using var file = new MemoryStream();
        while ((await connector.ReadExportAsync(export, file.Length, 1000, Ct)).Value is { Length: > 0 } part)
        {
            file.Write(part.Span);
        }

        file.Length.ShouldBe(status.Bytes!.Value);
        using var archive = new ZipArchive(file);
        archive.Entries.Select(e => e.Name).ShouldBe(["cam-0001.h264", "cam-0002.h264"]);
        (await connector.GetExportStatusAsync(new("gone"), Ct)).Value.State.ShouldBe(VideoExportState.Failed);
    }

    [Fact]
    public async Task SIM_U_048_An_export_holds_at_most_an_hour_of_pictures()
    {
        var time = new FakeTimeProvider(_now);
        await using var connector = await StartAsync(time);
        var from = _now.AddHours(-3);

        var tooLong = (await connector.StartExportAsync(new([Camera(1), Camera(2)], from, from.AddMinutes(30).AddSeconds(1), "application/zip", null), Ct)).Value;

        var status = (await connector.GetExportStatusAsync(tooLong, Ct)).Value;
        status.State.ShouldBe(VideoExportState.Failed);
        status.Message!.Key.ShouldBe("errors.exportTooLong");
        (await connector.ReadExportAsync(tooLong, 0, 1000, Ct)).IsSuccess.ShouldBeFalse();

        var longest = (await connector.StartExportAsync(new([Camera(1), Camera(2), Camera(2)], from, from.AddMinutes(30), "application/zip", null), Ct)).Value;
        (await connector.GetExportStatusAsync(longest, Ct)).Value.State.ShouldBe(VideoExportState.Running);
    }

    private static DeviceHandle Camera(int number) => new(new("sim-root", $"cam-{number:D4}"), "video.camera", "1.0", new Dictionary<string, WpValue>(), []);

    private static async Task<SimulatorConnector> StartAsync(FakeTimeProvider? time = null)
    {
        var context = new TestConnectorContext(JsonSerializer.SerializeToElement(new { cameras = 3 }), time ?? new FakeTimeProvider(_now));
        var connector = new SimulatorConnector();
        (await connector.InitializeAsync(context, Ct)).IsSuccess.ShouldBeTrue();
        return connector;
    }

    private static ValueTask<ConnectorCommandResult> ExecuteAsync(SimulatorConnector connector, int camera, string command, params (string Name, WpValue Value)[] arguments) =>
        connector.ExecuteAsync(new ConnectorCommand(Guid.CreateVersion7(), Camera(camera), command, arguments.ToDictionary(a => a.Name, a => a.Value), _now.AddMinutes(1), 1, CommandPriority.Normal), Ct);

    private static AuthenticationHeaderValue Basic(StreamCredentials credentials) =>
        new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials.User + ":" + credentials.Password)));

    /// <summary>Whether the first picture of a stream is the wanted one.</summary>
    private static async Task<bool> FirstPictureAsync(HttpClient client, Uri url, VideoFrame wanted)
    {
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var picture = new RawH264Encoder(wanted.BlocksWide, wanted.BlocksHigh).Encode(wanted, key: true);
        var received = new byte[picture.Length];
        await (await response.Content.ReadAsStreamAsync(Ct)).ReadExactlyAsync(received, Ct);
        return received.AsSpan().SequenceEqual(picture);
    }
}
