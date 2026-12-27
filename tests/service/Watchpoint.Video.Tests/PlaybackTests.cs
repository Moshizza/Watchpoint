using Shouldly;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Integrations.Testing;
using Watchpoint.Kernel.Results;
using Watchpoint.Rights.Contracts;
using Watchpoint.Testing.Async;
using Watchpoint.Video.Contracts;
using Watchpoint.Video.Internal.Proxy;
using Xunit;

namespace Watchpoint.Video.Tests;

/// <summary>Recordings (spec VID §6).</summary>
[Trait("layer", "U")]
[Trait("spec", "VID")]
public sealed class PlaybackTests
{
    private static readonly DateTimeOffset _now = ScriptedVideoProvider.T0;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task VID_U_007_Nobody_sees_further_back_than_they_may()
    {
        await using var node = await VideoHarness.StartAsync();
        node.Grants.Limits = new GrantConstraints(MaxLookback: TimeSpan.FromHours(2));

        (await PlayAsync(node, _now.AddHours(-2))).IsSuccess.ShouldBeTrue();
        var refused = (await PlayAsync(node, _now.AddHours(-2).AddSeconds(-1))).Error;
        refused.Code.Value.ShouldBe(VideoErrors.LookbackExceeded);
        refused.Args["earliest"].ShouldBe(_now.AddHours(-2).ToString("o"));

        var timeline = (await node.Service.GetTimelineAsync(VideoHarness.Camera, _now.AddHours(-9), _now, VideoHarness.Alice, Ct)).Value;
        timeline.Recordings.ShouldBe([new VideoRange(_now.AddHours(-2), _now)]);
        node.Cameras.Provider.Calls[^1].ShouldBe($"timeline {_now.AddHours(-2):O} {_now:O}", "the connector is not even asked for more");
        (await node.Service.GetTimelineAsync(VideoHarness.Camera, _now.AddHours(-9), _now.AddHours(-3), VideoHarness.Alice, Ct)).Error.Code.Value.ShouldBe(VideoErrors.LookbackExceeded);

        node.Grants.Denied["video.playback"] = "common.forbidden";
        (await PlayAsync(node, _now.AddMinutes(-1))).Error.Code.Value.ShouldBe("common.forbidden");
        (await node.Service.GetTimelineAsync(VideoHarness.Camera, _now.AddHours(-1), _now, VideoHarness.Alice, Ct)).Error.Code.Value.ShouldBe("common.forbidden");
        node.Grants.Denied["operate.devices.view"] = "common.forbidden";
        (await PlayAsync(node, _now.AddMinutes(-1))).Error.Code.Value.ShouldBe("registry.device.not_found");
    }

    [Fact]
    public async Task VID_U_008_A_speed_the_camera_does_not_have_and_the_future_are_refused()
    {
        await using var node = await VideoHarness.StartAsync();

        (await PlayAsync(node, _now.AddHours(-1), 4)).IsSuccess.ShouldBeTrue();
        (await PlayAsync(node, _now.AddHours(-1), 3)).Error.Code.Value.ShouldBe(VideoProviderErrors.Unsupported);
        (await PlayAsync(node, _now)).Error.Code.Value.ShouldBe(VideoProviderErrors.NoRecording);
        node.Cameras.Provider.Refusal = VideoProviderErrors.NoRecordingError();
        (await PlayAsync(node, _now.AddHours(-1))).Error.Code.Value.ShouldBe(VideoProviderErrors.NoRecording);
        node.Broker.Playbacks.ShouldBe(1, "what could not be played is not there");
    }

    [Fact]
    public async Task VID_U_005_Everybody_has_a_recording_for_themselves_and_it_goes_with_them()
    {
        await using var node = await VideoHarness.StartAsync();
        var (first, second) = ((await PlayAsync(node, _now.AddHours(-1))).Value, (await PlayAsync(node, _now.AddHours(-1))).Value);
        var viewer = await node.OpenAsync(first);
        var other = await node.OpenAsync(second);
        viewer.Gateway.Stream.ShouldNotBe(other.Gateway.Stream);

        await viewer.CloseAsync();
        await viewer.Served;
        node.Time.Advance(TimeSpan.FromSeconds(5));
        await node.Broker.TidyAsync(Ct);

        node.Go2rtc.Streams.Keys.ShouldBe([other.Gateway.Stream]);
        await other.CloseAsync();
        await other.Served;
    }

    [Fact]
    public async Task VID_U_099_A_recording_waits_for_its_viewer_as_long_as_the_ticket_is_good()
    {
        await using var node = await VideoHarness.StartAsync();
        var used = (await PlayAsync(node, _now.AddHours(-1))).Value;
        await PlayAsync(node, _now.AddHours(-1));
        for (var second = 0; second < 29; second++)
        {
            node.Time.Advance(TimeSpan.FromSeconds(1));
            await node.Broker.TidyAsync(Ct);
        }

        // Tidied in the moment between the ticket and the connection.
        var grant = node.Viewers.Admit(used.Ticket, VideoHarness.Alice.Address).Value;
        await node.Broker.TidyAsync(Ct);
        node.Go2rtc.Streams.Count.ShouldBe(2);
        var (near, far) = await SocketPair.CreateAsync();
        var served = node.Viewers.ServeAsync(grant, far, Ct);
        await Eventually.UntilAsync(() => node.Go2rtc.Signallings.Count == 1, ct: Ct);
        var viewer = new TestViewer(near, served, node.Go2rtc.Signallings.Single());

        node.Time.Advance(TimeSpan.FromSeconds(6));
        await node.Broker.TidyAsync(Ct);
        node.Go2rtc.Streams.Keys.ShouldBe([viewer.Gateway.Stream]);
        await viewer.CloseAsync();
        await served;
        node.Time.Advance(TimeSpan.FromSeconds(5));
        await node.Broker.TidyAsync(Ct);
        node.Go2rtc.Streams.ShouldBeEmpty();
    }

    [Fact]
    public async Task VID_U_099_Nobody_is_shown_a_recording_that_is_gone_and_none_is_audited()
    {
        await using var node = await VideoHarness.StartAsync();
        var grant = node.Viewers.Admit((await PlayAsync(node, _now.AddHours(-1))).Value.Ticket, VideoHarness.Alice.Address).Value;
        node.Time.Advance(TimeSpan.FromSeconds(35));
        await node.Broker.TidyAsync(Ct);
        node.Go2rtc.Streams.ShouldBeEmpty();
        var (near, far) = await SocketPair.CreateAsync();

        var served = node.Viewers.ServeAsync(grant, far, Ct);
        (await SocketPair.ReadAsync(near)).ShouldBeNull();
        await served;

        near.CloseStatusDescription.ShouldBe(EndReasons.GatewayLost);
        node.Audit.Records.ShouldBeEmpty();
        node.Go2rtc.Signallings.ShouldBeEmpty();
    }

    [Fact]
    public async Task VID_U_013_A_node_plays_so_many_recordings_at_a_time()
    {
        await using var node = await VideoHarness.StartAsync(new VideoSettings { MaxPlaybackSessions = 2 });
        (await PlayAsync(node, _now.AddHours(-1))).IsSuccess.ShouldBeTrue();
        (await PlayAsync(node, _now.AddHours(-1))).IsSuccess.ShouldBeTrue();

        (await PlayAsync(node, _now.AddHours(-1))).Error.Code.Value.ShouldBe(VideoErrors.PlaybackLimitReached);
        (await node.Service.RequestLiveAsync(VideoHarness.Camera, StreamProfile.Main, VideoHarness.Alice, Ct)).IsSuccess.ShouldBeTrue();

        // Tickets nobody used are given back.
        node.Time.Advance(TimeSpan.FromSeconds(35));
        await node.Broker.TidyAsync(Ct);
        (await PlayAsync(node, _now.AddHours(-1))).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task VID_U_014_The_part_somebody_saw_is_in_the_audit_trail()
    {
        await using var node = await VideoHarness.StartAsync();
        var viewer = await node.OpenAsync((await PlayAsync(node, _now.AddHours(-1), 4)).Value);
        await Eventually.UntilAsync(() => node.Audit.Records.Count == 1, ct: Ct);
        var opened = node.Audit.Records.Single();
        opened.Action.Value.ShouldBe("video.playbackStarted", "it is known from the first picture on, whatever happens to the node");
        opened.Details!.Value.GetProperty("from").GetString().ShouldBe(_now.AddHours(-1).ToString("o"));
        node.Time.Advance(TimeSpan.FromSeconds(30));
        await viewer.CloseAsync();
        await viewer.Served;

        node.Audit.Records.Count.ShouldBe(2);
        var record = node.Audit.Records.Last();
        record.Action.Value.ShouldBe("video.playbackViewed");
        record.Objects.Single().Id.ShouldBe(VideoHarness.Camera.Value);
        string? Detail(string name) => record.Details!.Value.GetProperty(name).GetString();
        (Detail("from"), Detail("to"), Detail("speed")).ShouldBe((_now.AddHours(-1).ToString("o"), _now.AddHours(-1).AddMinutes(2).ToString("o"), "4"));
    }

    [Fact]
    public async Task VID_U_094_Without_its_record_nobody_sees_a_recording_and_a_missing_end_is_an_error()
    {
        await using var node = await VideoHarness.StartAsync();
        node.Audit.Fails = true;
        var ticket = (await PlayAsync(node, _now.AddHours(-1))).Value;
        var grant = node.Viewers.Admit(ticket.Ticket, VideoHarness.Alice.Address).Value;
        var (_, far) = await SocketPair.CreateAsync();
        await Should.ThrowAsync<IOException>(() => node.Viewers.ServeAsync(grant, far, Ct));
        node.Go2rtc.Signallings.ShouldBeEmpty();
        node.Logs.WithEventId(3316).ShouldBeEmpty("nothing was seen");

        node.Audit.Fails = false;
        var viewer = await node.OpenAsync((await PlayAsync(node, _now.AddHours(-1))).Value);
        node.Audit.Fails = true;
        await viewer.CloseAsync();
        await viewer.Served;
        node.Logs.WithEventId(3316).Count().ShouldBe(1);
    }

    [Theory]
    [InlineData("right")]
    [InlineData("lookback")]
    [InlineData("slow")]
    public async Task VID_U_092_A_recording_ends_when_the_person_may_not_see_that_time_any_more(string how)
    {
        await using var node = await VideoHarness.StartAsync();
        node.Grants.Limits = new GrantConstraints(MaxLookback: TimeSpan.FromHours(2));
        var viewer = await node.OpenAsync((await PlayAsync(node, _now.AddHours(-2), how == "slow" ? 0.5 : 1)).Value);
        await viewer.ConnectAsync();
        var end = viewer.ReadAsync();
        for (var second = 0; second < 100; second++)
        {
            node.Time.Advance(TimeSpan.FromSeconds(1));
            await Task.Yield();
        }

        end.IsCompleted.ShouldBeFalse("it moves on with the time");
        switch (how)
        {
            case "right":
                node.Grants.Denied["video.playback"] = "common.forbidden";
                break;
            case "lookback":
                node.Grants.Limits = new GrantConstraints(MaxLookback: TimeSpan.FromHours(1));
                break;
        }

        if (how == "slow")
        {
            // Half as fast: a minute behind after two.
            node.Time.Advance(TimeSpan.FromSeconds(20));
            await Task.Yield();
            end.IsCompleted.ShouldBeFalse();
        }

        await node.AdvanceAsync(TimeSpan.FromSeconds(1), () => end.IsCompleted);
        viewer.Reason.ShouldBe(EndReasons.RightLost);
        await viewer.Served;
    }

    [Fact]
    public async Task VID_U_006_A_recording_goes_on_where_it_is_when_its_source_ends()
    {
        await using var node = await VideoHarness.StartAsync();
        var provider = node.Cameras.Provider;
        provider.PlaybackEnds = _now.AddSeconds(60);
        var viewer = await node.OpenAsync((await PlayAsync(node, _now.AddHours(-1), 4)).Value);
        provider.PlaybackEnds = null;

        node.Time.Advance(TimeSpan.FromSeconds(50));
        await node.Broker.TidyAsync(Ct);

        provider.Calls[^1].ShouldBe(FormattableString.Invariant($"playback {_now.AddHours(-1).AddMinutes(4):O} 4"), "four minutes of it are over when the first source ends");
        await viewer.CloseAsync();
        await viewer.Served;
    }

    [Fact]
    public async Task VID_U_015_A_timeline_has_only_what_was_asked_for()
    {
        await using var node = await VideoHarness.StartAsync();
        var (from, to) = (_now.AddHours(-1), _now);
        node.Cameras.Provider.Timeline = new RecordingTimeline(
            [new(from.AddHours(-5), from.AddMinutes(1)), new(from.AddMinutes(5), to.AddHours(1)), new(from.AddHours(-9), from)], [new(to, to.AddMinutes(1))],
            [new(from.AddTicks(-1), null, "before"), new(from, null, "in"), new(to, null, "after")]);

        var timeline = (await node.Service.GetTimelineAsync(VideoHarness.Camera, from, to, VideoHarness.Alice, Ct)).Value;

        timeline.Recordings.ShouldBe([new(from, from.AddMinutes(1)), new(from.AddMinutes(5), to)]);
        timeline.Motion.ShouldBeEmpty();
        timeline.Bookmarks.Select(b => b.Text).ShouldBe(["in"]);
        (await node.Service.GetTimelineAsync(VideoHarness.Camera, to, from, VideoHarness.Alice, Ct)).Error.Kind.ShouldBe(ErrorKind.Validation);
        (await node.Service.GetTimelineAsync(VideoHarness.Camera, to.AddDays(-32), to, VideoHarness.Alice, Ct)).Error.Kind.ShouldBe(ErrorKind.Validation);
    }

    private static Task<Result<StreamTicket>> PlayAsync(VideoHarness node, DateTimeOffset start, double speed = 1) =>
        node.Service.RequestPlaybackAsync(VideoHarness.Camera, start, speed, VideoHarness.Alice, Ct);
}
