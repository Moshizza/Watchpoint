using Shouldly;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Ids;
using Watchpoint.Video.Contracts;
using Watchpoint.Video.Internal.Pictures;
using Xunit;
using FileInfo = Watchpoint.Files.Contracts.FileInfo;

namespace Watchpoint.Video.Tests;

/// <summary>Pictures out of the live stream, for cameras whose system gives none (spec VID §10).</summary>
[Trait("layer", "U")]
[Trait("spec", "VID")]
public sealed class FrameTests : IAsyncLifetime
{
    private readonly FakePictureFiles _files = new();
    private VideoHarness _video = null!;
    private PictureService _service = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _video = await VideoHarness.StartAsync();
        _video.Cameras.Provider.GivesPictures = false;
        _files.Time = _video.Time;
        var pictures = new PictureFiles(_files, new VideoSettings());
        _service = new PictureService(_video.Rights, _video.Cameras, new PictureTests.Channel(_video.Cameras.Provider, pictures), pictures, _video.Frames, _files, _video.Audit, _video.Names, _video.Time);
    }

    public ValueTask DisposeAsync() => _video.DisposeAsync();

    [Fact]
    public async Task VID_U_121_A_camera_whose_system_gives_no_picture_has_one_of_its_live_stream()
    {
        var picture = (await TakeAsync()).Value;

        (picture.Name, picture.ContentType, picture.Size, picture.CreatedBy).ShouldBe(("Gate 2026-12-25 10-00-00.jpg", "image/jpeg", 4, VideoHarness.Alice.User));
        PictureFiles.Of(picture).ShouldBe((VideoHarness.Camera, _video.Time.GetUtcNow(), false));
        _video.Audit.Records.ShouldHaveSingleItem().Action.Value.ShouldBe("video.snapshotTaken");
        var alarm = (await _service.TakeAsync(VideoHarness.Camera, null, VideoHarness.Alice, AlarmId.New(), Ct)).Value;
        alarm.ExpiresAt.ShouldBeNull("the picture of an alarm goes with it");

        // The one of the system comes first.
        _video.Cameras.Provider.GivesPictures = true;
        (await TakeAsync()).Value.Size.ShouldBe(3);
        await IdleAsync();
    }

    [Fact]
    public async Task VID_U_122_Where_there_is_no_picture_nothing_is_stored_and_the_camera_says_so()
    {
        (await _service.TakeAsync(VideoHarness.Camera, _video.Time.GetUtcNow().AddHours(-1), VideoHarness.Alice, null, Ct)).Error.Code.Value.ShouldBe(VideoProviderErrors.Unsupported, "a recording");
        (await CanAsync()).ShouldBeTrue();
        _video.Go2rtc.HasDecoder = false;
        (await CanAsync()).ShouldBeFalse();
        (await TakeAsync()).Error.Code.Value.ShouldBe(VideoProviderErrors.Unsupported, "without FFmpeg");
        (_video.Go2rtc.HasDecoder, _video.Go2rtc.Installed) = (true, false);
        (await CanAsync()).ShouldBeFalse();

        _video.Go2rtc.Installed = true;
        _video.Go2rtc.Frame = (_, _) => Task.FromResult<Result<byte[]>>("<html>"u8.ToArray());
        (await TakeAsync()).Error.Code.Value.ShouldBe(VideoProviderErrors.SourceFailed, "not a picture");
        _video.Go2rtc.Frame = (_, _) => Task.FromResult<Result<byte[]>>(VideoErrors.GatewayUnavailableError());
        (await TakeAsync()).Error.Code.Value.ShouldBe(VideoErrors.GatewayUnavailable);
        _files.All.ShouldBeEmpty();
        _video.Audit.Records.ShouldBeEmpty();

        async Task<bool> CanAsync() => (await _video.Service.GetCapabilitiesAsync(VideoHarness.Camera, VideoHarness.Alice, Ct)).Value.Snapshot;
    }

    [Fact]
    public async Task VID_U_123_One_picture_of_a_camera_and_so_many_of_a_node_are_taken_at_a_time()
    {
        var (running, asked, go) = (0, 0, new TaskCompletionSource());
        _video.Go2rtc.Frame = async (_, ct) =>
        {
            Interlocked.Increment(ref asked);
            Interlocked.Increment(ref running);
            await go.Task.WaitAsync(ct);
            Interlocked.Decrement(ref running);
            return (byte[])[0xFF, 0xD8, 0xFF];
        };
        var all = Enumerable.Range(1, Frames.MaxAtOnce + 2).SelectMany(i => new[] { _video.Frames.TakeAsync(TestIds.Device(i)), _video.Frames.TakeAsync(TestIds.Device(i)) }).ToList();
        await Eventually.UntilAsync(() => running == Frames.MaxAtOnce, ct: Ct);
        go.SetResult();
        (await Task.WhenAll(all)).ShouldAllBe(r => r.IsSuccess);
        asked.ShouldBe(Frames.MaxAtOnce + 2, "two who ask for the same camera share one");
        await _video.Frames.TakeAsync(TestIds.Device(1));
        asked.ShouldBe(Frames.MaxAtOnce + 3, "a later one is a new one");
    }

    [Fact]
    public async Task VID_U_124_A_camera_that_sends_nothing_ends_after_the_limit_and_holds_nobody_up()
    {
        var waits = 0;
        _video.Go2rtc.Frame = async (_, ct) =>
        {
            Interlocked.Increment(ref waits);
            await Task.Delay(Timeout.InfiniteTimeSpan, TimeProvider.System, ct);
            return new byte[1];
        };
        var all = Enumerable.Range(1, Frames.MaxAtOnce + 1).Select(i => _video.Frames.TakeAsync(TestIds.Device(i))).ToList();
        await Eventually.UntilAsync(() => waits == Frames.MaxAtOnce, ct: Ct);
        _video.Time.Advance(Frames.Limit);
        (await Task.WhenAll(all)).ShouldAllBe(r => !r.IsSuccess && r.Error.Code.Value == VideoProviderErrors.SourceFailed);

        _video.Go2rtc.Frame = (_, _) => Task.FromResult<Result<byte[]>>((byte[])[0xFF, 0xD8, 0xFF]);
        (await _video.Frames.TakeAsync(TestIds.Device(1))).IsSuccess.ShouldBeTrue();
        await IdleAsync();
    }

    /// <summary>Nothing holds the streams any more: they go like those without a viewer.</summary>
    private async Task IdleAsync()
    {
        _video.Go2rtc.Streams.ShouldNotBeEmpty();
        _video.Time.Advance(_video.Settings.StreamIdleTimeout);
        await _video.Broker.TidyAsync(Ct);
        _video.Go2rtc.Streams.ShouldBeEmpty();
    }

    private Task<Result<FileInfo>> TakeAsync() => _service.TakeAsync(VideoHarness.Camera, null, VideoHarness.Alice, null, Ct);
}
