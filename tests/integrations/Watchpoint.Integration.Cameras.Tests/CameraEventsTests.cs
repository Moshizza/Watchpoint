using System.Text;
using Shouldly;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Cameras.Onvif;
using Watchpoint.Integration.Cameras.Tests.Support;
using Watchpoint.Kernel.Values;
using Xunit;
using static Watchpoint.Integration.Cameras.Tests.Support.EventTestService;

namespace Watchpoint.Integration.Cameras.Tests;

/// <summary>What a camera tells by itself (spec C-RTSP §5.2, events).</summary>
[Trait("layer", "U")]
[Trait("spec", "RTSP")]
public sealed class CameraEventsTests
{
    private const string Motion = "RuleEngine/CellMotionDetector/Motion";
    private const string Input = "Device/Trigger/DigitalInput";
    private const string Scene = "VideoSource/GlobalSceneChange/ImagingService";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A camera whose events are wanted, imported and supervised.</summary>
    private static async Task<CameraHarness> FollowAsync(Action<OnvifTestDevice>? camera = null)
    {
        var h = await CameraHarness.CreateAsync(x => [new { id = CameraHarness.GateId, name = "Gate", deviceServiceUrl = x.Device.Address, events = true }], timeout: "PT30S");
        h.Device.KnowsEvents = true;
        camera?.Invoke(h.Device);
        h.Context.Devices.Add(new DeviceHandle(new DeviceKey(CamerasConnector.ServerNativeId, CameraHarness.GateId), "video.camera", "1.0.0", new Dictionary<string, WpValue>(), []));
        await h.Connector.StartAsync(Ct);
        await CameraHarness.UntilAsync(() => h.Gate.State is not null, "the first round is done");
        return h;
    }

    private static List<string> Events(CameraHarness h) =>
        [.. h.Context.Sink.Events.Select(e => e.EventPath + string.Concat((e.Payload ?? new Dictionary<string, WpValue>()).Select(p => $" {p.Key}={p.Value.AsString()}")))];

    /// <summary>Lets time pass in steps until something holds: each step waits for nothing, as the clock is the one of the test.</summary>
    private static Task UntilAsync(CameraHarness h, Func<bool> condition, string because, double step = 1) => CameraHarness.UntilAsync(() =>
    {
        if (condition())
        {
            return true;
        }

        h.Context.FakeTime.Advance(TimeSpan.FromSeconds(step));
        return false;
    }, because);

    [Fact]
    public async Task RTSP_U_008_A_camera_is_followed_and_left_without_a_subscription()
    {
        await using var h = await FollowAsync();
        await UntilAsync(h, () => h.Device.Count("PullMessages") == 1, "it is asked for messages");
        h.Device.Events.Open.ShouldBe(1);
        h.Device.Requests.Single(r => r.Action == "PullMessages").Path.ShouldBe("/onvif/sub", "on the configured host, whatever the camera reports");

        h.Device.Events.Say(Motion, State(true, "IsMotion"), "area");
        await CameraHarness.UntilAsync(() => Events(h).Count == 1, "the motion is reported at once, no time has passed");
        Events(h).ShouldBe(["video.motion source=area"]);

        await h.Connector.StopAsync(Ct);
        h.Device.Events.Open.ShouldBe(0);
        h.Device.Count("CreatePullPointSubscription").ShouldBe(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RTSP_U_008_A_subscription_goes_on_after_its_term(bool knowsRenew)
    {
        await using var h = await FollowAsync(d => d.Events.KnowsRenew = knowsRenew);
        await UntilAsync(h, () => h.Device.Count("PullMessages") > 0, "it is asked for messages");

        // A camera that cannot renew gets a new one each time, and keeps no old one.
        var (created, ended) = knowsRenew ? (1, 0) : (3, 2);
        await UntilAsync(h, () => h.Device.Count("Renew") == 2 && h.Device.Count("Unsubscribe") == ended && h.Device.Events.Open == 1, "twice it was nearly over", 5);

        h.Device.Count("CreatePullPointSubscription").ShouldBe(created);
        h.Device.Events.Say(Motion, State(true, "IsMotion"));
        await UntilAsync(h, () => Events(h).Contains("video.motion source=–"), "it is still followed");
        h.Gate.Problem.ShouldBeNull();
    }

    [Fact]
    public async Task RTSP_U_008_A_camera_that_forgot_the_subscription_gets_a_new_one()
    {
        await using var h = await FollowAsync();
        await UntilAsync(h, () => h.Device.Count("PullMessages") > 0, "it is asked for messages");

        h.Device.Events.Initial.Enqueue(Message(Motion, State(true, "IsMotion"), h.Context.FakeTime.GetUtcNow(), operation: "Initialized"));
        h.Device.Events.Forget();

        await UntilAsync(h, () => Events(h).Contains("video.motion source=–"), "a motion that began meanwhile is told");
        h.Device.Events.Open.ShouldBe(1);
        h.Gate.Problem.ShouldBeNull("one failure is the restart of a camera");
    }

    [Fact]
    public async Task RTSP_U_008_A_camera_without_events_is_degraded_and_asked_more_and_more_rarely()
    {
        await using var h = await FollowAsync(d => d.Instead["CreatePullPointSubscription"] = c => OnvifTestDevice.FaultAsync(c, "MaxPullPoints"));

        await UntilAsync(h, () => h.Health()?.Reason == CameraProblems.EventsFailed, "it says so");
        h.Health()!.Connectivity.ShouldBe(Connectivity.Degraded);
        h.Logs.Entries.Count(e => e.EventId == 5508).ShouldBe(1);
        var (from, start) = (h.Device.Count("CreatePullPointSubscription"), h.Context.FakeTime.GetUtcNow());
        await UntilAsync(h, () => h.Context.FakeTime.GetUtcNow() - start > TimeSpan.FromMinutes(30), "half an hour", 20);
        (h.Device.Count("CreatePullPointSubscription") - from).ShouldBeLessThan(15);

        h.Device.Instead.Clear();
        await UntilAsync(h, () => h.Health()!.Connectivity == Connectivity.Online, "it works again", 20);
        h.Logs.Entries.Count(e => e.EventId == 5508).ShouldBe(1);
    }

    [Fact]
    public async Task RTSP_U_008_A_camera_that_does_not_wait_is_not_asked_without_a_pause()
    {
        await using var h = await FollowAsync(d => d.Events.Hasty = true);
        await UntilAsync(h, () => h.Device.Count("PullMessages") > 0, "it is asked for messages");
        var (from, start) = (h.Device.Count("PullMessages"), h.Context.FakeTime.GetUtcNow());

        await UntilAsync(h, () => h.Context.FakeTime.GetUtcNow() - start >= TimeSpan.FromSeconds(60), "a minute");

        (h.Device.Count("PullMessages") - from).ShouldBeInRange(1, 13);
    }

    [Fact]
    public async Task RTSP_U_008_Only_an_imported_camera_that_answers_is_followed()
    {
        await using var h = await FollowAsync();
        await UntilAsync(h, () => h.Device.Events.Open == 1, "it is followed");

        h.Context.Devices.Remove(h.Gate.Key);

        await UntilAsync(h, () => h.Device.Events.Open == 0, "it is left", 5);
        var before = h.Device.Count("CreatePullPointSubscription");
        var start = h.Context.FakeTime.GetUtcNow();
        await UntilAsync(h, () => h.Context.FakeTime.GetUtcNow() - start >= TimeSpan.FromMinutes(2), "two minutes", 5);
        h.Device.Count("CreatePullPointSubscription").ShouldBe(before);
    }

    [Fact]
    public async Task RTSP_U_009_What_is_said_again_is_one_event()
    {
        await using var h = await CameraHarness.CreateAsync(x => [new { id = CameraHarness.GateId, deviceServiceUrl = x.Device.Address, events = true }]);
        var events = h.Gate.Events!;
        void Say(string topic, bool? value, string? source = null) => events.Take(new CameraMessage(topic, source, source ?? "", value, null));

        Say("VideoSource/MotionAlarm", false);
        Say("VideoSource/MotionAlarm", true);
        Say("VideoSource/MotionAlarm", true);
        Say("VideoSource/MotionAlarm", false);
        Say(Input, true, "1");
        Say(Input, true, "2");
        Say(Input, false, "1");
        Say(Input, null, "2");
        Events(h).ShouldBe(["video.motion source=–", "video.motionEnded source=–", "video.inputActivated input=1", "video.inputActivated input=2", "video.inputRestored input=1"]);

        // A camera that never says that a motion has ended.
        Say("VideoSource/MotionAlarm", true);
        h.Context.FakeTime.Advance(TimeSpan.FromMinutes(1));
        Say("VideoSource/MotionAlarm", true);
        Events(h).Count(e => e == "video.motion source=–").ShouldBe(3);
    }

    [Fact]
    public async Task RTSP_U_009_Areas_with_one_name_on_two_pictures_are_two()
    {
        await using var h = await CameraHarness.CreateAsync(x => [new { id = CameraHarness.GateId, deviceServiceUrl = x.Device.Address, events = true }]);
        foreach (var origin in new[] { "picture 1", "picture 2" })
        {
            h.Gate.Events!.Take(new CameraMessage(Motion, "Gate left", origin, true, null));
        }

        Events(h).ShouldBe(["video.motion source=Gate left", "video.motion source=Gate left"]);
    }

    [Fact]
    public async Task RTSP_U_009_A_camera_that_says_it_is_tampered_with_has_that_state_from_then_on()
    {
        await using var h = await CameraHarness.CreateAsync(x => [new { id = CameraHarness.GateId, deviceServiceUrl = x.Device.Address, events = true }]);
        (await h.Connector.DescribeAsync(Ct)).Devices.Single().UnsupportedOptionalCapabilities.ShouldContain("tamper");

        h.Gate.Events!.Take(new CameraMessage(Scene, "a", "a", false, null));
        h.Gate.Events.Take(new CameraMessage(Scene, "b", "b", true, null));
        h.Gate.Events.Take(new CameraMessage(Scene, "a", "a", false, null));

        (await h.Connector.DescribeAsync(Ct)).Devices.Single().UnsupportedOptionalCapabilities.ShouldNotContain("tamper");
        h.Context.Sink.Properties.Where(p => p.PropertyPath == "tamper.tampered").Select(p => p.Value.AsBool()).ShouldBe([false, true, true], "one of two is enough");
        Events(h).ShouldBe(["tamper.tamper"]);
        await h.RoundAsync();
        h.Context.Sink.Properties[^1].PropertyPath.ShouldBe("tamper.tampered", "each round says it again");
    }

    [Fact]
    public async Task RTSP_U_009_Unknown_topics_are_counted_and_nothing_grows_without_end()
    {
        await using var h = await CameraHarness.CreateAsync(x => [new { id = CameraHarness.GateId, deviceServiceUrl = x.Device.Address, events = true }]);
        var events = h.Gate.Events!;
        events.Take(new CameraMessage("Monitoring/ProcessorUsage", null, "", null, null));
        events.Take(new CameraMessage("Monitoring/ProcessorUsage", null, "", null, null));
        for (var i = 0; i < 500; i++)
        {
            events.Take(new CameraMessage("Vendor/" + i, null, "", true, null));
            events.Take(new CameraMessage(Input, "input " + i, "input " + i, true, null));
        }

        events.Topics[^1].Topic.ShouldStartWith("Vendor/");
        events.Topics.Single(t => t.Topic == "Monitoring/ProcessorUsage").ShouldBe(("Monitoring/ProcessorUsage", 2L, null));
        events.Topics.Count.ShouldBe(CameraEvents.MaxKept);
        Events(h).Count.ShouldBe(CameraEvents.MaxKept);
    }

    [Fact]
    public async Task RTSP_U_009_The_time_of_an_event_is_the_one_of_the_camera_by_our_clock()
    {
        await using var h = await CameraHarness.CreateAsync(x => [new { id = CameraHarness.GateId, deviceServiceUrl = x.Device.Address, events = true }]);
        h.Device.ClockOffset = TimeSpan.FromHours(2);
        await h.RoundAsync();
        var now = h.Context.FakeTime.GetUtcNow();

        h.Gate.Events!.Take(new CameraMessage(Motion, null, "", true, now.AddHours(2).AddSeconds(-3)));
        h.Gate.Events.Take(new CameraMessage(Motion, null, "", false, now.AddYears(-20)));

        (h.Context.Sink.Events[0].SourceTime!.Value - now.AddSeconds(-3)).Duration().ShouldBeLessThan(TimeSpan.FromSeconds(1.1));
        h.Context.Sink.Events[1].SourceTime.ShouldBeNull("it does not know the day");
    }

    [Theory]
    [InlineData("<a/>", null)]
    [InlineData("<a><Topic>x</Topic></a>", null)]
    [InlineData("<a><Topic>p:VideoSource/q:MotionAlarm</Topic><Message><Message UtcTime='yesterday'><Data><SimpleItem Name='n' Value='many'/><SimpleItem Name='State' Value='1'/></Data></Message></Message></a>",
        "VideoSource/MotionAlarm||True|")]
    [InlineData("<a><Topic>x</Topic><Message><Message UtcTime='2026-01-15T09:00:00Z'><Source><SimpleItem Value='&#10;in 1'/></Source></Message></Message></a>", "x|in 1||2026-01-15 09:00:00Z")]
    [InlineData("<a><Topic>x</Topic><Message><Message><Source><SimpleItem Name='VideoSource' Value='1'/><SimpleItem Name='Rule' Value='Gate left'/></Source></Message></Message></a>", "x|Gate left||")]
    public void RTSP_U_009_A_notification_is_read(string xml, string? expected)
    {
        var message = EventsService.Read(SafeXml.Parse(Encoding.UTF8.GetBytes(xml)));

        (message is null ? null : $"{message.Topic}|{message.Source}|{message.Value}|{message.At:u}").ShouldBe(expected);
    }
}
