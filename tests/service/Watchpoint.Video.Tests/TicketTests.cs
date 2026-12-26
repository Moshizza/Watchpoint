using Shouldly;
using Watchpoint.Identity.Contracts;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Kernel.Ids;
using Watchpoint.Registry.Contracts;
using Watchpoint.Rights.Contracts;
using Watchpoint.Testing.Ids;
using Watchpoint.Video.Contracts;
using Watchpoint.Video.Internal.Streams;
using Xunit;

namespace Watchpoint.Video.Tests;

/// <summary>Tickets and rights (VID §6).</summary>
public sealed class TicketTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task VID_U_009_A_ticket_is_good_once_for_thirty_seconds_and_one_address()
    {
        await using var node = await VideoHarness.StartAsync();
        string? Refusal(string? ticket, string address = "10.0.0.1") => node.Viewers.Admit(ticket, address) is { IsSuccess: false } refused ? refused.Error.Code.Value : null;

        var first = await node.TicketAsync();
        first.Ticket.Length.ShouldBe(43);
        first.WsUrl.ShouldBe("/video/v1/ws?ticket=" + first.Ticket);
        first.ExpiresAt.ShouldBe(node.Time.GetUtcNow().AddSeconds(30));
        var grant = node.Viewers.Admit(first.Ticket, "10.0.0.1").Value;
        (grant.Camera, grant.Requester).ShouldBe((VideoHarness.Camera, VideoHarness.Alice));
        Refusal(first.Ticket).ShouldBe(VideoErrors.TicketInvalid);

        var stolen = await node.TicketAsync();
        stolen.Ticket.ShouldNotBe(first.Ticket);
        Refusal(stolen.Ticket, "10.0.0.2").ShouldBe(VideoErrors.TicketInvalid);
        Refusal(stolen.Ticket).ShouldBe(VideoErrors.TicketInvalid, "a try from elsewhere uses it up");

        var late = await node.TicketAsync();
        node.Time.Advance(Tickets.Life);
        Refusal(late.Ticket).ShouldBe(VideoErrors.TicketExpired);
        Refusal(null).ShouldBe(VideoErrors.TicketInvalid);
        Refusal("x").ShouldBe(VideoErrors.TicketInvalid);
        Refusal(new string('A', 43)).ShouldBe(VideoErrors.TicketInvalid);
    }

    [Fact]
    public async Task VID_U_009_A_ticket_does_not_outlive_the_session_or_the_right()
    {
        await using var node = await VideoHarness.StartAsync();
        var first = await node.TicketAsync();
        var second = await node.TicketAsync();

        node.Grants.Denied["video.live"] = "common.forbidden";
        node.Viewers.Admit(first.Ticket, "10.0.0.1").Error.Code.Value.ShouldBe("common.forbidden");
        node.Grants.Denied.Clear();
        node.Sessions.Revoked[VideoHarness.Alice.Session] = true;
        node.Viewers.Admit(second.Ticket, "10.0.0.1").Error.Code.Value.ShouldBe(VideoErrors.TicketInvalid);
    }

    [Fact]
    public async Task VID_U_007_A_camera_that_a_person_does_not_see_is_not_there()
    {
        await using var node = await VideoHarness.StartAsync();
        async Task<string[]> RefusedAsync() =>
        [
            (await node.Service.RequestLiveAsync(VideoHarness.Camera, default, VideoHarness.Alice, Ct)).Error.Code.Value,
            (await node.Service.GetCapabilitiesAsync(VideoHarness.Camera, VideoHarness.Alice, Ct)).Error.Code.Value,
        ];

        node.Grants.Denied["video.live"] = RightsErrors.OutsideScheduleCode;
        (await RefusedAsync()).ShouldAllBe(c => c == RightsErrors.OutsideScheduleCode);
        node.Grants.Denied["video.live"] = "common.forbidden";
        (await RefusedAsync()).ShouldAllBe(c => c == "common.forbidden");
        node.Grants.Denied["operate.devices.view"] = "common.forbidden";
        var missing = RegistryErrors.DeviceNotFound(VideoHarness.Camera.Value.ToString("D")).Code.Value;
        (await RefusedAsync()).ShouldAllBe(c => c == missing);

        node.Cameras.Provider.Calls.ShouldBeEmpty("the connector is not asked");
        node.Grants.Asked.ShouldAllBe(a => a.Client == ClientKind.Desktop && a.User == VideoHarness.Alice.User && a.Target == new AuthorizationTarget.Device(VideoHarness.Camera));
    }

    [Fact]
    public async Task VID_U_013_A_person_has_so_many_streams_at_a_time()
    {
        await using var node = await VideoHarness.StartAsync(new VideoSettings { MaxStreamsPerUser = 2 });
        async Task<string?> AskAsync(VideoRequester who) => await node.Service.RequestLiveAsync(VideoHarness.Camera, StreamProfile.Main, who, Ct) is { IsSuccess: false } no ? no.Error.Code.Value : null;

        var viewer = await node.WatchAsync();
        (await AskAsync(VideoHarness.Alice)).ShouldBeNull();
        (await AskAsync(VideoHarness.Alice)).ShouldBe(VideoErrors.LimitReached);
        (await AskAsync(VideoHarness.Alice with { Session = SessionId.From(TestIds.Uuid(12)) })).ShouldBe(VideoErrors.LimitReached, "another session of the same person");
        (await AskAsync(VideoHarness.Alice with { User = TestIds.User(2) })).ShouldBeNull();

        await viewer.CloseAsync();
        await viewer.Served;
        (await AskAsync(VideoHarness.Alice)).ShouldBeNull();
        (await AskAsync(VideoHarness.Alice)).ShouldBe(VideoErrors.LimitReached);
        node.Time.Advance(Tickets.Life);
        (await AskAsync(VideoHarness.Alice)).ShouldBeNull("tickets that were not used are given back");
    }
}
