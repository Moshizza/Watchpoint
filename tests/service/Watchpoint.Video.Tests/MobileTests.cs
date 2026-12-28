using Shouldly;
using Watchpoint.Identity.Contracts;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Rights.Contracts;
using Watchpoint.Video.Contracts;
using Xunit;

namespace Watchpoint.Video.Tests;

public sealed class MobileTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task VID_U_059_A_phone_has_live_video_and_nothing_else()
    {
        await using var node = await VideoHarness.StartAsync();
        var phone = VideoHarness.Alice with { Client = ClientKind.Mobile };

        (await node.Service.RequestLiveAsync(VideoHarness.Camera, StreamProfile.Sub, phone, Ct)).IsSuccess.ShouldBeTrue();
        (await node.Service.GetCapabilitiesAsync(VideoHarness.Camera, phone, Ct)).IsSuccess.ShouldBeTrue();

        (await node.Service.MoveAsync(VideoHarness.Camera, new PtzRequest(PtzAction.Home), phone, Ct)).Error.Code.Value.ShouldBe(RightsErrors.ClientKindCode);
        node.Lock.Moves.ShouldBeEmpty();
        var now = node.Time.GetUtcNow();
        node.Rights.CheckPlayback(VideoHarness.Camera, phone, now.AddMinutes(-1)).Error.Code.Value.ShouldBe(RightsErrors.ClientKindCode);
        node.Rights.CheckExport([VideoHarness.Camera], phone, now.AddMinutes(-1), now).Error.Code.Value.ShouldBe(RightsErrors.ClientKindCode);
        node.Rights.CheckPlayback(VideoHarness.Camera, VideoHarness.Alice, now.AddMinutes(-1)).IsSuccess.ShouldBeTrue();

        // Who does not see the camera does not hear that it is there.
        node.Grants.Denied["operate.devices.view"] = "common.forbidden";
        node.Rights.CheckPlayback(VideoHarness.Camera, phone, now.AddMinutes(-1)).Error.Code.Value.ShouldNotBe(RightsErrors.ClientKindCode);
    }
}
