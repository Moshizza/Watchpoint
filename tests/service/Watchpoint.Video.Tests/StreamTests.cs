using Shouldly;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Integrations.Testing;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Ids;
using Watchpoint.Video.Contracts;
using Watchpoint.Video.Internal.Streams;
using Xunit;

namespace Watchpoint.Video.Tests;

/// <summary>Streams of cameras in the gateway: who makes the address, how long they stay (VID §4, §6).</summary>
public sealed class StreamTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("rtsp://10.0.0.5/live", "rtsp://viewer:c%40m3ra%3AS3cret%2F%3F%23@10.0.0.5/live#backchannel=0")]
    [InlineData("rtsps://cam.local:322/a?t=1&u=%2B", "rtsps://viewer:c%40m3ra%3AS3cret%2F%3F%23@cam.local:322/a?t=1&u=%2B#backchannel=0")]
    [InlineData("http://10.0.0.5/video.mp4", "http://viewer:c%40m3ra%3AS3cret%2F%3F%23@10.0.0.5/video.mp4")]
    [InlineData("exec:/bin/sh", null)]
    [InlineData("echo:/bin/sh", null)]
    [InlineData("expr:1", null)]
    [InlineData("ffmpeg:/etc/passwd", null)]
    [InlineData("ffmpeg:rtsp://10.0.0.5/live#video=copy", null)]
    [InlineData("file:///etc/passwd", null)]
    [InlineData("rtsp://10.0.0.5/live#video=copy", null)]
    [InlineData("http://10.0.0.5/x#input=file", null)]
    [InlineData("rtsp://a:b@10.0.0.5/live", null)]
    [InlineData("rtsp://10.0.0.5/live{input}", null)]
    [InlineData("rtsp://10.0.0.5/a b", null)]
    [InlineData("rtsp://10.0.0.5/a\nb", null)]
    [InlineData("rtmp://10.0.0.5/live", null)]
    [InlineData("webrtc:ws://10.0.0.5/live", null)]
    public void VID_U_066_Only_a_plain_address_of_a_stream_reaches_the_gateway(string address, string? given) =>
        StreamSources.For(new(new Uri(address), new("viewer", ScriptedVideoProvider.Password), null, null, false)).ShouldBe(given);

    [Fact]
    public async Task VID_U_066_An_address_that_is_none_of_a_stream_is_a_failed_source()
    {
        await using var node = await VideoHarness.StartAsync();
        node.Cameras.Provider.Source = new(new Uri("exec:/bin/true"), null, null, null, false);

        (await node.Service.RequestLiveAsync(VideoHarness.Camera, default, VideoHarness.Alice, Ct)).Error.Code.Value.ShouldBe(VideoProviderErrors.SourceFailed);

        node.Go2rtc.Calls.ShouldBeEmpty();
        node.Logs.WithEventId(3311).Count().ShouldBe(1);
    }

    [Fact]
    public async Task VID_U_034_No_two_streams_have_the_same_name_and_none_says_of_which_camera_it_is()
    {
        await using var node = await VideoHarness.StartAsync();
        var cameras = Enumerable.Range(1, 20).Select(i => TestIds.Device(i)).ToList();
        foreach (var camera in cameras)
        {
            foreach (var profile in new[] { StreamProfile.Main, StreamProfile.Sub, StreamProfile.Auto })
            {
                await node.Broker.GetAsync(camera, profile, VideoHarness.Ct);
            }
        }

        node.Go2rtc.Streams.Count.ShouldBe(60);
        node.Go2rtc.Streams.Keys.ShouldAllBe(n => !cameras.Any(c => n.Contains(c.Value.ToString("N"), StringComparison.Ordinal)));
    }

    [Fact]
    public async Task VID_U_005_Everybody_who_watches_a_camera_shares_its_stream()
    {
        await using var node = await VideoHarness.StartAsync();

        var ticket = await node.TicketAsync();
        await node.TicketAsync(VideoHarness.Alice with { User = TestIds.User(2) });

        node.Go2rtc.Calls.ShouldBe(["put"]);
        ticket.Info.ShouldBe(new StreamInfo(StreamProfile.Main, "h264", false));
        await node.TicketAsync(profile: StreamProfile.Sub);
        node.Go2rtc.Streams.Count.ShouldBe(2);
        node.Go2rtc.Streams.Keys.ShouldAllBe(k => k.Length == 32, "a name nobody can guess");
        node.Service.List().Single().Streams.ShouldBe(2);
    }

    [Fact]
    public async Task VID_U_004_A_stream_stays_as_long_as_somebody_watches_or_may_come()
    {
        await using var node = await VideoHarness.StartAsync(new VideoSettings { StreamIdleTimeout = TimeSpan.FromSeconds(20) });
        await node.TicketAsync();
        node.Time.Advance(TimeSpan.FromSeconds(29));
        await node.Broker.TidyAsync(Ct);
        node.Go2rtc.Streams.Count.ShouldBe(1, "the ticket is still good");

        var viewer = await node.WatchAsync();
        node.Time.Advance(TimeSpan.FromHours(1));
        await node.Broker.TidyAsync(Ct);
        node.Go2rtc.Streams.Count.ShouldBe(1);

        await viewer.CloseAsync();
        await viewer.Served;
        node.Time.Advance(TimeSpan.FromSeconds(19));
        await node.Broker.TidyAsync(Ct);
        node.Go2rtc.Streams.Count.ShouldBe(1);
        node.Time.Advance(TimeSpan.FromSeconds(1));
        await node.Broker.TidyAsync(Ct);

        node.Go2rtc.Streams.ShouldBeEmpty();
        node.Broker.Count.ShouldBe(0);
        await node.TicketAsync();
        node.Go2rtc.Calls.ShouldBe(["put", "delete", "put"]);
    }

    [Fact]
    public async Task VID_U_004_The_node_drops_what_nobody_uses_by_itself()
    {
        await using var node = await VideoHarness.StartAsync();
        node.Broker.Start();
        await node.TicketAsync();

        await node.AdvanceUntilAsync(() => node.Broker.Count == 0);

        await Eventually.UntilAsync(() => node.Go2rtc.Streams.IsEmpty, ct: Ct);
    }

    [Fact]
    public async Task VID_U_006_A_source_is_renewed_ten_seconds_before_it_ends()
    {
        await using var node = await VideoHarness.StartAsync();
        var live = node.Cameras.Provider;
        live.Source = live.Source with { ExpiresAt = node.Time.GetUtcNow().AddSeconds(40) };
        await node.TicketAsync();

        live.Source = live.Source with { Url = new Uri("rtsp://10.0.0.5/next"), ExpiresAt = node.Time.GetUtcNow().AddHours(1) };
        node.Time.Advance(TimeSpan.FromSeconds(29));
        await node.Broker.TidyAsync(Ct);
        node.Go2rtc.Calls.ShouldBe(["put"]);
        node.Time.Advance(TimeSpan.FromSeconds(1));
        await node.Broker.TidyAsync(Ct);

        node.Go2rtc.Calls.ShouldBe(["put", "delete", "put"]);
        node.Go2rtc.Streams.Single().Value.ShouldEndWith("@10.0.0.5/next#backchannel=0");
    }

    [Fact]
    public async Task VID_U_076_A_camera_with_a_new_address_starts_afresh_unless_somebody_watches()
    {
        await using var node = await VideoHarness.StartAsync();
        var live = node.Cameras.Provider;
        await node.TicketAsync();
        var first = node.Go2rtc.Streams.Single().Key;

        // go2rtc may still be trying the old address for somebody who has left; a stream it does not know has no such past.
        live.Source = live.Source with { Url = new Uri("rtsp://10.0.0.6/live") };
        var viewer = await node.WatchAsync();
        var (second, address) = node.Go2rtc.Streams.Single();
        second.ShouldNotBe(first);
        address.ShouldEndWith("@10.0.0.6/live#backchannel=0");
        viewer.Gateway.Stream.ShouldBe(second);

        // Who watches keeps the stream: when the old address ends, go2rtc goes on with the new one.
        live.Source = live.Source with { Url = new Uri("rtsp://10.0.0.7/live") };
        await node.TicketAsync();
        node.Go2rtc.Streams.Single().Key.ShouldBe(second);
        node.Go2rtc.Streams.Single().Value.ShouldEndWith("@10.0.0.7/live#backchannel=0");
        await viewer.CloseAsync();
        await viewer.Served;
    }

    [Fact]
    public async Task VID_U_008_Why_there_is_no_picture()
    {
        await using var node = await VideoHarness.StartAsync();
        async Task<string> RefusedAsync() => (await node.Service.RequestLiveAsync(VideoHarness.Camera, default, VideoHarness.Alice, Ct)).Error.Code.Value;

        node.Cameras.Missing = VideoProviderErrors.NoProviderError();
        (await RefusedAsync()).ShouldBe(VideoProviderErrors.NoProvider);
        (await node.Service.GetCapabilitiesAsync(VideoHarness.Camera, VideoHarness.Alice, Ct)).Error.Code.Value.ShouldBe(VideoProviderErrors.NoProvider);
        node.Cameras.Missing = null;
        node.Cameras.Provider.Refusal = VideoProviderErrors.OfflineError();
        (await RefusedAsync()).ShouldBe(VideoProviderErrors.Offline);
        node.Go2rtc.Version = null;
        node.Cameras.Provider.Refusal = null;
        (await RefusedAsync()).ShouldBe(VideoErrors.GatewayUnavailable);

        node.Go2rtc.Version = "1.11.0";
        (await node.Service.GetCapabilitiesAsync(VideoHarness.Camera, VideoHarness.Alice, Ct)).Value.SubStream.ShouldBeTrue();
        await node.TicketAsync();
    }

    [Fact]
    public async Task VID_U_012_The_password_of_a_camera_goes_to_the_gateway_only()
    {
        await using var node = await VideoHarness.StartAsync();

        var ticket = await node.TicketAsync();
        var viewer = await node.WatchAsync();
        await viewer.CloseAsync();
        await viewer.Served;
        node.Cameras.Provider.Source = node.Cameras.Provider.Source with { Url = new Uri("exec:/bin/true") };
        await node.Service.RequestLiveAsync(VideoHarness.Camera, StreamProfile.Main, VideoHarness.Alice, Ct);

        node.Go2rtc.Streams.Single().Value.ShouldContain(Uri.EscapeDataString(ScriptedVideoProvider.Password));
        string[] seen = [.. node.Logs.Entries.Select(e => e.ToString()), System.Text.Json.JsonSerializer.Serialize(ticket), .. node.Audit.Records.Select(r => r.ToString() + r.Details)];
        seen.ShouldAllBe(text => !text.Contains("S3cret", StringComparison.Ordinal) && !text.Contains("10.0.0.5", StringComparison.Ordinal));
        node.Logs.Entries.ShouldAllBe(e => !e.ToString().Contains(ticket.Ticket, StringComparison.Ordinal));
        ticket.ToString().ShouldNotContain(ticket.Ticket);
    }
}
