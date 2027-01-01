using System.Net;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Integration.Cameras.Tests.Support;
using Watchpoint.IntegrationTests.Alarms;
using Watchpoint.IntegrationTests.Api;
using Watchpoint.IntegrationTests.Host;
using Watchpoint.Testing.Async;
using Xunit;
using static Watchpoint.IntegrationTests.Video.MediaClient;

namespace Watchpoint.IntegrationTests.Video;

/// <summary>A camera with ONVIF behind a real node (C-RTSP; VID-I-005): the package is loaded, the camera imported, shown through the real go2rtc and moved.</summary>
[Trait("layer", "I")]
[Trait("spec", "RTSP")]
[Collection(SerialHostProcesses.Name)]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
public sealed class CameraIntegrationTests(CameraNodeFixture node) : IClassFixture<CameraNodeFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Path => $"api/v1/video/cameras/{node.Camera}";

    [Theory]
    [InlineData("main")]
    [InlineData("sub")]
    public async Task RTSP_I_001_A_camera_is_imported_and_its_live_video_reaches_a_viewer(string profile)
    {
        using var admin = node.Client(node.AdminToken);
        using var given = await admin.PostAsJsonAsync(Path + "/live", new { profile }, Ct);
        var ticket = await given.Content.ReadAsStringAsync(Ct);
        given.StatusCode.ShouldBe(HttpStatusCode.OK, ticket);
        using var viewer = new ClientWebSocket();
        await viewer.ConnectAsync(new Uri($"ws://127.0.0.1:{node.BaseAddress.Port}{JsonNode.Parse(ticket)!["wsUrl"]!.GetValue<string>()}"), Ct);

        (await PlayAsync(viewer)).ShouldBeGreaterThan(1_000);
    }

    [Fact]
    public async Task RTSP_I_001_The_password_is_in_no_answer_and_no_log()
    {
        using var admin = node.Client(node.AdminToken);
        var said = string.Concat(await admin.GetStringAsync($"api/v1/connections/{node.Connection}", Ct), await admin.GetStringAsync($"api/v1/devices/{node.Camera}", Ct),
            await admin.GetStringAsync(Path + "/capabilities", Ct), node.Host.StoppedDescription());
        foreach (var file in Directory.EnumerateFiles(node.DataDirectory, "*.log*", SearchOption.AllDirectories))
        {
            using var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            said += await reader.ReadToEndAsync(Ct);
        }

        said.ShouldContain("gate");
        said.ShouldNotContain(CameraNodeFixture.Password);
        said.ShouldNotContain(Uri.EscapeDataString(CameraNodeFixture.Password));
    }

    [Fact]
    public async Task RTSP_I_003_Motion_raises_an_alarm_that_ends_with_it()
    {
        using var admin = node.Client(node.AdminToken);
        var key = "motion-" + Guid.NewGuid().ToString("N")[..8];
        var rule = await AlarmNodeFixture.CreateRuleAsync(admin, AlarmNodeFixture.Rule(key, new RuleTrigger.OnEvent(["video.motion"], null, new EndMode.OnEvent(["video.motionEnded"])), "video.camera"), Ct);
        await FollowedAsync();

        // Said again until the rule is at work; each one is a motion of its own.
        JsonNode? alarm = null;
        await ApiNodeFixture.PollAsync(async () =>
        {
            node.Device.Events.Say("RuleEngine/CellMotionDetector/Motion", EventTestService.State(false, "IsMotion"), "area");
            node.Device.Events.Say("RuleEngine/CellMotionDetector/Motion", EventTestService.State(true, "IsMotion"), "area");
            return (alarm = await AlarmAsync(admin, rule)) is not null;
        }, TestTimeouts.Container, "the motion raises an alarm", Ct);
        alarm!["conditionActive"]!.GetValue<bool>().ShouldBeTrue(alarm.ToJsonString());

        node.Device.Events.Say("RuleEngine/CellMotionDetector/Motion", EventTestService.State(false, "IsMotion"), "area");
        await ApiNodeFixture.PollAsync(async () => (await AlarmAsync(admin, rule))?["conditionActive"]?.GetValue<bool>() != true, TestTimeouts.Container, "the alarm sees the end of the motion", Ct);
    }

    [Fact]
    public async Task RTSP_I_004_A_camera_that_started_anew_is_followed_again()
    {
        await FollowedAsync();
        var (device, before) = (node.Device, node.Device.Count("CreatePullPointSubscription"));

        device.Events.Forget();

        await ApiNodeFixture.PollAsync(() => Task.FromResult(device.Count("CreatePullPointSubscription") > before && device.Events.Open == 1), TestTimeouts.Container * 5,
            "a new subscription is made", Ct);
    }

    [Fact]
    public async Task RTSP_I_005_A_camera_of_the_network_is_found()
    {
        var here = NetworkInterface.GetAllNetworkInterfaces()
            .Where(i => i.OperationalStatus == OperationalStatus.Up && i.NetworkInterfaceType != NetworkInterfaceType.Loopback && i.SupportsMulticast)
            .SelectMany(i => i.GetIPProperties().UnicastAddresses).Select(a => a.Address).First(a => a.AddressFamily == AddressFamily.InterNetwork);
        await using var camera = new DiscoveryTestResponder(
            id => [DiscoveryTestResponder.Match(id, $"http://{here}:8899/onvif/device_service", "onvif://www.onvif.org/name/Lobby")], new IPEndPoint(IPAddress.Parse("239.255.255.250"), 3702), here);
        using var admin = node.Client(node.AdminToken);

        using var answer = await admin.PostAsJsonAsync($"api/v1/connections/{node.Connection}/diagnostics/discover", new { @interface = here.ToString() }, Ct);

        (await answer.Content.ReadAsStringAsync(Ct)).ShouldContain($"http://{here}:8899/onvif/device_service");
        camera.Questions.Count.ShouldBeGreaterThan(0);
    }

    private Task FollowedAsync() => ApiNodeFixture.PollAsync(() => Task.FromResult(node.Device.Events.Open == 1), TestTimeouts.Container * 3, "the events of the camera are followed", Ct);

    private static async Task<JsonNode?> AlarmAsync(HttpClient admin, AlarmRule rule) =>
        JsonNode.Parse(await admin.GetStringAsync("api/v1/alarms", Ct))!.AsArray().FirstOrDefault(a => a!.ToJsonString().Contains(rule.Id.ToString(), StringComparison.Ordinal));

    [Fact]
    public async Task RTSP_I_002_A_camera_is_moved_stops_by_itself_and_goes_to_its_positions()
    {
        using var admin = node.Client(node.AdminToken);
        var ptz = node.Device.Ptz;
        JsonNode.Parse(await admin.GetStringAsync(Path + "/presets", Ct))!["items"]!.AsArray().Select(p => $"{p!["id"]} {p["name"]}").ShouldBe(["1 Door", "2 2"]);

        async Task AskAsync(object operation, HttpStatusCode expected = HttpStatusCode.NoContent)
        {
            using var answer = await admin.PostAsJsonAsync(Path + "/ptz", operation, Ct);
            answer.StatusCode.ShouldBe(expected, await answer.Content.ReadAsStringAsync(Ct));
        }

        await AskAsync(new { action = "move", pan = 0.5 });
        ptz.Done[^1].ShouldBe("ContinuousMove p-main PanTilt(0.5 0) Zoom(0) PT1S", "the camera is given the limit");
        await ApiNodeFixture.PollAsync(() => Task.FromResult(ptz.Done[^1].StartsWith("Stop p-main", StringComparison.Ordinal)), TestTimeouts.Default, "the node says stop as well", Ct);
        ptz.Pan.ShouldBeInRange(0.01, 0.5);
        await AskAsync(new { action = "move", pan = -0.5 });
        await AskAsync(new { action = "stop" });
        ptz.Done[^1].ShouldStartWith("Stop p-main");

        await AskAsync(new { action = "preset", preset = "2" });
        await AskAsync(new { action = "centre", x = 1, y = 0 });
        ptz.Done.TakeLast(2).ShouldBe(["GotoPreset p-main 2", "RelativeMove p-main PanTilt(1 1 TranslationSpaceFov)"]);
        await AskAsync(new { action = "preset", preset = "9" }, HttpStatusCode.NotFound);

        // The command of an automation goes the same way.
        using var command = await admin.PostAsJsonAsync("api/v1/commands", new { target = new { deviceId = node.Camera }, command = "ptz.home", arguments = new { }, clientCommandId = Guid.NewGuid().ToString("N") }, Ct);
        command.StatusCode.ShouldBe(HttpStatusCode.Accepted, await command.Content.ReadAsStringAsync(Ct));
        await ApiNodeFixture.PollAsync(() => Task.FromResult(ptz.Done[^1] == "GotoHomePosition p-main"), TestTimeouts.Default, "the command moves it", Ct);
    }
}
