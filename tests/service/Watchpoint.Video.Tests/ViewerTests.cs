using System.Net.WebSockets;
using System.Text;
using Shouldly;
using Watchpoint.Audit.Contracts;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Kernel.Ids;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Ids;
using Watchpoint.Video.Contracts;
using Watchpoint.Video.Internal.Proxy;
using Xunit;

namespace Watchpoint.Video.Tests;

/// <summary>Somebody who watches: what passes between them and the gateway, and how it ends (VID §4, §6).</summary>
public sealed class ViewerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task VID_U_010_An_offer_reaches_the_gateway_without_the_addresses_of_the_client()
    {
        await using var node = await VideoHarness.StartAsync();
        var viewer = await node.WatchAsync();

        await viewer.SendAsync(SignalMessage.Candidate, "candidate:1 1 udp 1 192.0.2.7 5000 typ host");
        await viewer.ConnectAsync();

        var offer = viewer.Gateway.Received.ShouldHaveSingleItem().Value;
        offer.ShouldNotContain("192.0.2.7");
        offer.ShouldNotContain("candidate");
        offer.ShouldContain("a=ice-pwd:0123456789012345678901\r\n");
        viewer.Gateway.Stream.ShouldBe(node.Go2rtc.Streams.Single().Key);
        viewer.Gateway.Agent.ShouldStartWith("wp-viewer-");
        await viewer.Gateway.SendAsync(SignalMessage.Candidate, "candidate:2");
        (await viewer.ReadMessageAsync()).ShouldBe(new SignalMessage(SignalMessage.Candidate, "candidate:2"));
        await viewer.CloseAsync();
        await viewer.Served;
    }

    [Fact]
    public async Task VID_U_135_The_direction_of_an_offer_is_that_of_its_pictures()
    {
        // As Firefox writes it: a direction for the whole session, and at the picture the one that counts.
        const string session = "v=0\r\na=sendrecv\r\na=fingerprint:sha-256 AA:BB\r\na=group:BUNDLE 0\r\n";
        const string rest = "a=ice-pwd:0123456789012345678901\r\na=ice-ufrag:abcd\r\n";
        const string picture = "m=video 9 UDP/TLS/RTP/SAVPF 102\r\nc=IN IP4 0.0.0.0\r\n";
        await using var node = await VideoHarness.StartAsync();
        var viewer = await node.WatchAsync();
        await viewer.SendAsync(SignalMessage.Offer, session + picture + "a=recvonly\r\n" + rest);
        await Eventually.UntilAsync(() => viewer.Gateway.Received.Count == 1, ct: Ct);
        await viewer.CloseAsync();
        await viewer.Served;

        // Who sends in one of them is refused, also when it is not written there and so counts from the session or by default.
        foreach (var offer in new[]
        {
            session + picture + "a=sendrecv\r\n" + rest,
            session + picture + rest,
            session.Replace("a=sendrecv\r\n", string.Empty, StringComparison.Ordinal) + picture + rest,
            session + picture + "a=recvonly\r\n" + rest + picture + "a=sendonly\r\n",
            session + picture + "a=recvonly\r\na=sendonly\r\n" + rest,
            session + rest,
        })
        {
            Signalling.CleanOffer(offer).ShouldBeNull(offer);
        }
    }

    [Fact]
    public void VID_U_136_An_offer_is_read_line_by_line_in_one_strict_way()
    {
        Signalling.CleanOffer(VideoHarness.Offer).ShouldNotBeNull();
        Signalling.CleanOffer(VideoHarness.Offer.Replace("\r\n", "\n", StringComparison.Ordinal)).ShouldNotBeNull().ShouldNotContain("192.0.2.7");

        // A control character other than the end of a line, wherever it stands.
        foreach (var sign in new[] { "\r", "\0", "\t", "\v", "\f", "\u001b", "\u007f", "\u0085" })
        {
            Signalling.CleanOffer(VideoHarness.Offer.Replace("a=recvonly", $"a=recvonly{sign}a=x", StringComparison.Ordinal)).ShouldBeNull($"U+{(int)sign[0]:X4}");
            Signalling.CleanOffer(VideoHarness.Offer.Replace("s:sha", $"s:{sign}sha", StringComparison.Ordinal).Replace("t:sha", $"t:{sign}sha", StringComparison.Ordinal)).ShouldBeNull($"U+{(int)sign[0]:X4}");
        }

        // A line of another form.
        foreach (var line in new[] { "", " a=x", "a", "a x", "=x", "1=x", "A=x", "ab=x", "a =x" })
        {
            Signalling.CleanOffer(VideoHarness.Offer.Replace("a=recvonly\r\n", $"a=recvonly\r\n{line}\r\n", StringComparison.Ordinal)).ShouldBeNull(line);
        }

        Signalling.CleanOffer(VideoHarness.Offer.TrimEnd()).ShouldBeNull("its last line has no end");
    }

    [Fact]
    public async Task VID_U_010_Without_WebRTC_the_media_come_through_the_connection()
    {
        await using var node = await VideoHarness.StartAsync();
        var viewer = await node.WatchAsync();

        await viewer.SendAsync(SignalMessage.Mse, "avc1.640029,avc1.42E01E,mp4a.40.2");
        await Eventually.UntilAsync(() => viewer.Gateway.Received.Count == 1, ct: Ct);
        await viewer.Gateway.SendAsync(SignalMessage.Mse, "video/mp4; codecs=\"avc1.42C00D\"");
        var media = Enumerable.Range(0, 200_000).Select(i => (byte)i).ToArray();
        await viewer.Gateway.SendAsync(media);

        (await viewer.ReadMessageAsync())!.Value.ShouldBe("video/mp4; codecs=\"avc1.42C00D\"");
        (await viewer.ReadAsync()).ShouldBe(media);
        await viewer.CloseAsync();
        await viewer.Served;
        await viewer.Gateway.Done;
        viewer.Gateway.Received.Count.ShouldBe(1, "nothing but the end of the connection is needed");
    }

    public static TheoryData<string> Refused() =>
    [
        "no json",
        "[]",
        """{"type":"webrtc","value":"x"}""",
        """{"type":"hls","value":""}""",
        """{"type":"mse","value":"a\"b"}""",
        new SignalMessageText(SignalMessage.Offer, "v=0").ToString(),
        new SignalMessageText(SignalMessage.Offer, VideoHarness.Offer.Replace("recvonly", "sendrecv", StringComparison.Ordinal)).ToString(),
        new SignalMessageText(SignalMessage.Offer, VideoHarness.Offer.Replace("recvonly", "sendonly", StringComparison.Ordinal)).ToString(),
        new SignalMessageText(SignalMessage.Offer, new string('a', Viewer.MaxMessageBytes)).ToString(),
    ];

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task VID_U_067_Anything_else_ends_the_stream_and_does_not_reach_the_gateway(string message)
    {
        await using var node = await VideoHarness.StartAsync();
        var viewer = await node.WatchAsync();

        await viewer.SendAsync(Encoding.UTF8.GetBytes(message));

        (await viewer.ReadAsync()).ShouldBeNull();
        viewer.Reason.ShouldBe(EndReasons.Protocol);
        await viewer.Served;
        viewer.Gateway.Received.ShouldBeEmpty();
    }

    [Fact]
    public async Task VID_U_067_A_viewer_has_one_offer()
    {
        await using var node = await VideoHarness.StartAsync();
        var viewer = await node.WatchAsync();
        await viewer.ConnectAsync();

        await viewer.SendAsync(SignalMessage.Offer, VideoHarness.Offer);

        (await viewer.ReadAsync()).ShouldBeNull();
        viewer.Reason.ShouldBe(EndReasons.Protocol);
        await viewer.Served;
        AssertEnded(viewer);
    }

    [Theory]
    [InlineData("session")]
    [InlineData("right")]
    [InlineData("camera")]
    public async Task VID_U_011_A_stream_ends_with_the_session_and_with_the_right(string lost)
    {
        await using var node = await VideoHarness.StartAsync();
        var viewer = await node.WatchAsync();
        await viewer.ConnectAsync();
        var end = viewer.ReadAsync();
        node.Time.Advance(TimeSpan.FromSeconds(5));
        end.IsCompleted.ShouldBeFalse();

        switch (lost)
        {
            case "session":
                node.Sessions.Revoked[VideoHarness.Alice.Session] = true;
                break;
            case "right":
                node.Grants.Denied["video.live"] = "common.forbidden";
                break;
            default:
                node.Grants.Denied["operate.devices.view"] = "common.forbidden";
                break;
        }

        await node.AdvanceAsync(TimeSpan.FromSeconds(1), () => end.IsCompleted);

        (await end).ShouldBeNull();
        viewer.Status.ShouldBe((WebSocketCloseStatus)4000);
        viewer.Reason.ShouldBe(lost == "session" ? EndReasons.SessionRevoked : EndReasons.RightLost);
        await viewer.Served;
        AssertEnded(viewer);
        node.Viewers.Count.ShouldBe(0);
        node.Logs.WithEventId(3312).Count().ShouldBe(1);
    }

    [Fact]
    public async Task VID_U_073_A_stream_ends_with_its_camera()
    {
        await using var node = await VideoHarness.StartAsync();
        var viewer = await node.WatchAsync();
        await viewer.ConnectAsync();
        var end = viewer.ReadAsync();
        node.Time.Advance(TimeSpan.FromSeconds(3));
        end.IsCompleted.ShouldBeFalse();

        node.Cameras.InUse = false;
        await node.AdvanceAsync(TimeSpan.FromSeconds(1), () => end.IsCompleted);

        viewer.Reason.ShouldBe(EndReasons.CameraGone);
        await viewer.Served;
        AssertEnded(viewer);
    }

    [Theory]
    [InlineData(2, 2)]
    [InlineData(48, 12)]
    public async Task VID_U_074_A_stream_does_not_outlive_its_session(int sessionHours, int streamHours)
    {
        await using var node = await VideoHarness.StartAsync();
        var asked = node.Time.GetUtcNow();
        node.Sessions.End = asked.AddHours(sessionHours);
        var viewer = await node.WatchAsync();
        await viewer.ConnectAsync();
        var end = viewer.ReadAsync();
        node.Time.Advance(TimeSpan.FromHours(streamHours) - TimeSpan.FromSeconds(5));
        await Task.Yield();
        end.IsCompleted.ShouldBeFalse();

        await node.AdvanceAsync(TimeSpan.FromSeconds(5), () => end.IsCompleted);

        node.Time.GetUtcNow().ShouldBeGreaterThanOrEqualTo(asked.AddHours(streamHours));
        viewer.Reason.ShouldBe(EndReasons.SessionEnded);
        await viewer.Served;
        AssertEnded(viewer);
    }

    [Fact]
    public async Task VID_U_069_A_node_that_cannot_read_who_was_signed_out_shows_video_until_the_sign_in_is_over()
    {
        await using var node = await VideoHarness.StartAsync();
        var viewer = await node.WatchAsync();
        await viewer.ConnectAsync();
        var end = viewer.ReadAsync();
        node.Sessions.MayMissRevocations = true;

        node.Time.Advance(TimeSpan.FromMinutes(9));
        await node.TicketAsync();
        end.IsCompleted.ShouldBeFalse("operators keep their picture while the database is down");
        await node.AdvanceAsync(TimeSpan.FromMinutes(1), () => end.IsCompleted);

        node.Time.GetUtcNow().ShouldBeGreaterThanOrEqualTo(VideoHarness.Alice.SignedUntil!.Value);
        viewer.Reason.ShouldBe(EndReasons.Unconfirmed);
        await viewer.Served;
        AssertEnded(viewer);
    }

    [Fact]
    public async Task VID_U_069_Otherwise_a_stream_goes_on_when_the_sign_in_was_renewed()
    {
        await using var node = await VideoHarness.StartAsync();
        var viewer = await node.WatchAsync();
        var end = viewer.ReadAsync();
        for (var minute = 0; minute < 20; minute++)
        {
            node.Time.Advance(TimeSpan.FromMinutes(1));
            await Task.Yield();
        }

        end.IsCompleted.ShouldBeFalse();
        await viewer.CloseAsync();
        await viewer.Served;
    }

    [Fact]
    public async Task VID_U_011_Somebody_else_goes_on()
    {
        await using var node = await VideoHarness.StartAsync();
        var bob = VideoHarness.Alice with { User = TestIds.User(2), Session = SessionId.From(TestIds.Uuid(12)) };
        var (first, second) = (await node.WatchAsync(), await node.WatchAsync(bob));
        var end = first.ReadAsync();
        var other = second.ReadAsync();

        node.Sessions.Revoked[VideoHarness.Alice.Session] = true;
        await node.AdvanceAsync(TimeSpan.FromSeconds(1), () => end.IsCompleted);
        await first.Served;

        other.IsCompleted.ShouldBeFalse();
        node.Viewers.Count.ShouldBe(1);
        await second.CloseAsync();
        await second.Served;
    }

    [Fact]
    public async Task VID_U_011_The_media_end_when_the_client_leaves_while_its_offer_is_passed_on()
    {
        await using var node = await VideoHarness.StartAsync();
        node.Go2rtc.SendsSlowly = true;
        using var gone = new CancellationTokenSource();
        var viewer = await node.WatchAsync(gone: gone);
        await viewer.ConnectAsync();

        await gone.CancelAsync();

        await Eventually.UntilAsync(() => viewer.Gateway.Received.Count == 2, ct: Ct);
        await node.AdvanceAsync(TimeSpan.FromSeconds(1), () => viewer.Served.IsCompleted);
        await viewer.Served;
        await viewer.Gateway.Done;
        AssertEnded(viewer);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task VID_U_011_The_media_end_when_the_client_leaves(bool politely)
    {
        await using var node = await VideoHarness.StartAsync();
        using var gone = new CancellationTokenSource();
        var viewer = await node.WatchAsync(gone: gone);
        await viewer.ConnectAsync();

        if (politely)
        {
            await viewer.CloseAsync();
        }
        else
        {
            await gone.CancelAsync();
        }

        await viewer.Served;
        await viewer.Gateway.Done;
        AssertEnded(viewer);
    }

    [Fact]
    public async Task VID_U_011_An_end_that_the_gateway_does_not_confirm_is_logged()
    {
        await using var node = await VideoHarness.StartAsync();
        node.Go2rtc.IgnoresOffers = true;
        var viewer = await node.WatchAsync();
        await viewer.SendAsync(SignalMessage.Offer, VideoHarness.Offer);
        await Eventually.UntilAsync(() => viewer.Gateway.Received.Count == 1, ct: Ct);

        await viewer.CloseAsync();
        await node.AdvanceUntilAsync(() => viewer.Served.IsCompleted);

        await viewer.Served;
        node.Logs.WithEventId(3314).Count().ShouldBe(1);
    }

    [Fact]
    public async Task VID_U_068_A_stream_that_the_client_cannot_show_says_so()
    {
        await using var node = await VideoHarness.StartAsync();
        node.Go2rtc.OfferError = "codecs not matched: video:H265 => video:VP8, rtsp://10.0.0.5/live";
        var viewer = await node.WatchAsync();
        await viewer.SendAsync(SignalMessage.Offer, VideoHarness.Offer);

        (await viewer.ReadMessageAsync()).ShouldBe(new SignalMessage(SignalMessage.Error, VideoErrors.CodecUnsupported));
        await viewer.CloseAsync();
        await viewer.Served;
        viewer.Gateway.Received.Count.ShouldBe(1, "there is nothing to end");

        node.Go2rtc.OfferError = "dial tcp 10.0.0.5:554: i/o timeout";
        var second = await node.WatchAsync();
        await second.SendAsync(SignalMessage.Offer, VideoHarness.Offer);
        (await second.ReadMessageAsync())!.Value.ShouldBe(VideoProviderErrors.SourceFailed);
        await second.CloseAsync();
        await second.Served;

        node.Service.List().Single().FailuresLastHour.ShouldBe(2);
        node.Time.Advance(TimeSpan.FromMinutes(61));
        node.Service.List().Single().FailuresLastHour.ShouldBe(0);
    }

    [Fact]
    public async Task VID_U_010_Without_the_gateway_the_client_is_told()
    {
        await using var node = await VideoHarness.StartAsync();
        var viewer = await node.WatchAsync();
        viewer.Gateway.Cut();
        (await viewer.ReadAsync()).ShouldBeNull();
        viewer.Reason.ShouldBe(EndReasons.GatewayLost);
        await viewer.Served;

        node.Go2rtc.RefusesSignalling = true;
        var second = await node.WatchAsync();
        (await second.ReadAsync()).ShouldBeNull();
        second.Reason.ShouldBe(EndReasons.GatewayLost);
        await second.Served;
        node.Viewers.Count.ShouldBe(0);
    }

    [Fact]
    public async Task VID_U_014_A_view_is_audited_once_in_ten_minutes()
    {
        await using var node = await VideoHarness.StartAsync();
        async Task LookAsync(VideoRequester who)
        {
            var viewer = await node.WatchAsync(who);
            await viewer.CloseAsync();
            await viewer.Served;
        }

        await node.TicketAsync();
        node.Audit.Records.ShouldBeEmpty("a ticket is not a view");
        await LookAsync(VideoHarness.Alice);
        await LookAsync(VideoHarness.Alice);
        await LookAsync(VideoHarness.Alice with { User = TestIds.User(2) });
        node.Audit.Records.Count.ShouldBe(2);
        node.Time.Advance(Viewers.AuditWindow + TimeSpan.FromSeconds(1));
        await LookAsync(VideoHarness.Alice);
        node.Audit.Records.Count.ShouldBe(3);

        var record = node.Audit.Records.First();
        record.Action.Value.ShouldBe("video.liveViewed");
        record.Outcome.ShouldBe(AuditOutcome.Success);
        record.Actor.DisplayName.ShouldBe("Alice Martin");
        record.Objects.ShouldHaveSingleItem().ShouldBe(new AuditObjectRef("registry.device", VideoHarness.Camera.Value, "Gate"));
        record.Details!.Value.GetRawText().ShouldBe("""{"profile":"Main"}""");
    }

    /// <summary>The gateway got the offer that ends the stream: the same client, with credentials nobody knows.</summary>
    private static void AssertEnded(TestViewer viewer)
    {
        viewer.Gateway.Received.Count.ShouldBe(2);
        var (first, last) = (viewer.Gateway.Received[0].Value, viewer.Gateway.Received[1].Value);
        last.ShouldNotBe(first);
        last.ShouldNotContain("a=ice-ufrag:abcd");
        last.ShouldNotContain("0123456789012345678901");
        last.ShouldContain("a=fingerprint:sha-256 AA:BB");
    }

    private sealed record SignalMessageText(string Type, string Value)
    {
        public override string ToString() => Encoding.UTF8.GetString(new SignalMessage(Type, Value).ToBytes());
    }
}
