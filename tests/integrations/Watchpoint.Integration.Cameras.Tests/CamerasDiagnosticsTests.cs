using System.Net;
using System.Text;
using System.Text.Json;
using Shouldly;
using Watchpoint.Integration.Abstractions.Features;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Cameras.Discovery;
using Watchpoint.Integration.Cameras.Tests.Support;
using Watchpoint.Kernel.Results;
using Xunit;
using static Watchpoint.Integration.Cameras.Tests.Support.DiscoveryTestResponder;

namespace Watchpoint.Integration.Cameras.Tests;

/// <summary>The search for cameras and the diagnostics (spec C-RTSP §5.5, §7).</summary>
[Trait("layer", "U")]
[Trait("spec", "RTSP")]
public sealed class CamerasDiagnosticsTests
{
    private const string Q = "urn:uuid:question";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonElement Args(object args) => JsonSerializer.SerializeToElement(args);

    private static async Task<Result<ConnectorMessage>> RunAsync(CameraHarness h, string action, object? args = null) =>
        await h.Connector.RunActionAsync(action, Args(args ?? new { cameraId = CameraHarness.GateId }), Ct);

    private static string Code(Result<ConnectorMessage> result) => result.Error.FieldErrors.Single().Code.Value;

    private static List<string> Read(byte[] datagram, string question = Q) =>
        [.. WsDiscoveryProbe.Read(datagram, IPAddress.Parse("10.0.0.7"), question).Select(f => $"{f.Address}|{f.Name}|{f.Hardware}|{f.Location}")];

    [Theory]
    [InlineData("http://10.0.0.7/onvif/device_service", "http://10.0.0.7/onvif/device_service")]
    [InlineData("http://192.168.0.90/d http://10.0.0.7:8080/d https://10.0.0.7/d http://[fe80::1]/d", "https://10.0.0.7/d")]
    [InlineData("http://admin:x@192.168.0.90:81/d?password=x#y", "http://10.0.0.7:81/d")]
    public void RTSP_U_017_The_address_is_the_one_that_the_answer_came_from(string reported, string expected) =>
        Read(Match(Q, reported.Replace("&", "&amp;", StringComparison.Ordinal))).ShouldBe([expected + "|||"]);

    [Fact]
    public void RTSP_U_017_Name_model_and_place_are_read_from_the_scopes() =>
        Read(Match(Q, "http://10.0.0.7/", "onvif://www.onvif.org/type/video_encoder onvif://www.onvif.org/name/Gate%20%C3%A9%0A1 ONVIF://www.onvif.org/hardware/P32-45&#10;onvif://www.onvif.org/location/ onvif://www.onvif.org/location/country/france http://other/name/x"))
            .ShouldBe(["http://10.0.0.7/|Gate é1|P32-45|country/france"]);

    [Fact]
    public void RTSP_U_017_What_answers_another_question_or_none_is_left_out()
    {
        Read(Match("urn:uuid:other", "http://10.0.0.7/")).ShouldBeEmpty();
        Read(Match(Q, "")).ShouldBeEmpty();
        Read(Match(Q, "ftp://10.0.0.7/ file:///etc/passwd nonsense")).ShouldBeEmpty();
        Read([1, 2, 3]).ShouldBeEmpty();
        Read([]).ShouldBeEmpty();
        Read(Encoding.UTF8.GetBytes("<!DOCTYPE x [<!ENTITY a \"b\">]>" + Encoding.UTF8.GetString(Match(Q, "http://10.0.0.7/"))[21..])).ShouldBeEmpty();
    }

    [Fact]
    public async Task RTSP_U_017_A_search_asks_twice_for_three_seconds_and_names_the_cameras_that_are_new()
    {
        await using var h = await CameraHarness.CreateAsync(x =>
            [CameraHarness.Onvif("gate", x.Device), new { id = "yard", deviceServiceUrl = "http://127.0.0.9/onvif/device_service" }]);
        await using var responder = new DiscoveryTestResponder(
            id => [Match(id, "http://127.0.0.1/", "onvif://www.onvif.org/name/Gate"), [0xff], Match("urn:uuid:0", "http://127.0.0.1:99/")]);
        await using var other = new DiscoveryTestResponder(id => [Match(id, "http://127.0.0.1/")]);
        h.Connector.Search = (() => [IPAddress.Loopback], responder.EndPoint);

        var search = RunAsync(h, CamerasConnector.DiscoverAction, new { @interface = "127.0.0.1" });
        await CameraHarness.UntilAsync(() => responder.Answered == 1, "it is asked at once");
        h.Context.FakeTime.Advance(WsDiscoveryProbe.SecondAfter);
        await CameraHarness.UntilAsync(() => responder.Answered == 2, "and again");
        h.Context.FakeTime.Advance(WsDiscoveryProbe.Listen - WsDiscoveryProbe.SecondAfter - TimeSpan.FromMilliseconds(1));
        search.IsCompleted.ShouldBeFalse("others may be slower");
        h.Context.FakeTime.Advance(TimeSpan.FromMilliseconds(1));

        // The camera "gate" of the test is at 127.0.0.1 too, so the found one is known.
        var result = (await search).Value;
        (result.Args["count"], result.Args["known"], result.Args["cameras"], result.Args["interfaces"]).ShouldBe((1, 1, "–", "127.0.0.1"));
        responder.Questions[0].ShouldContain("dn:NetworkVideoTransmitter");
        responder.Questions[1].ShouldBe(responder.Questions[0], "the same question, so that a camera answers once");
        h.Logs.Entries.ShouldContain(e => e.EventId == 5520);

        h.Connector.Search = (() => [IPAddress.Parse("192.0.2.1")], responder.EndPoint);
        (await RunAsync(h, CamerasConnector.DiscoverAction, new { })).Value.Args["count"].ShouldBe(0, "a network that is not there finds nothing");
        Code(await RunAsync(h, CamerasConnector.DiscoverAction, new { @interface = "127.0.0.1" })).ShouldBe(CamerasConnector.UnknownInterfaceCode);
    }

    [Fact]
    public async Task RTSP_U_017_A_camera_that_is_not_in_the_connection_is_listed()
    {
        await using var h = await CameraHarness.CreateAsync(_ => [new { id = "yard", deviceServiceUrl = "http://127.0.0.9/onvif/device_service" }]);
        await using var responder = new DiscoveryTestResponder(id => [Match(id, "http://127.0.0.1:81/d", "onvif://www.onvif.org/name/Gate onvif://www.onvif.org/hardware/P1")]);
        h.Connector.Search = (() => [IPAddress.Loopback], responder.EndPoint);

        var search = RunAsync(h, CamerasConnector.DiscoverAction, new { });
        await CameraHarness.UntilAsync(() => responder.Answered == 1, "it is asked");
        h.Context.FakeTime.Advance(WsDiscoveryProbe.Listen);

        (await search).Value.Args["cameras"].ShouldBe("http://127.0.0.1:81/d · Gate · P1");
    }

    [Fact]
    public async Task RTSP_U_019_Probe_says_what_the_camera_has()
    {
        await using var h = await CameraHarness.CreateAsync();

        var result = (await RunAsync(h, CamerasConnector.ProbeAction)).Value;

        result.Key.ShouldBe("messages.diagnostics.probe");
        result.Args["services"].ShouldBe("Media, Media2, PTZ");
        result.Args["ptz"]!.ToString()!.ShouldContain("ContinuousMove");
        var profiles = result.Args["profiles"]!.ToString()!.Split('\n');
        profiles.Length.ShouldBeGreaterThan(1);
        profiles.ShouldContain(p => p.StartsWith(result.Args["main"] + " · ", StringComparison.Ordinal) && p.Contains('×'));
    }

    [Fact]
    public async Task RTSP_U_019_Topics_says_what_it_can_send_and_has_sent()
    {
        await using var h = await CameraHarness.CreateAsync(x => [new { id = CameraHarness.GateId, deviceServiceUrl = x.Device.Address, events = true }]);
        h.Device.KnowsEvents = true;
        h.Device.Instead["GetEventProperties"] = c => OnvifTestDevice.WriteAsync(c,
            "<v:GetEventPropertiesResponse xmlns:v=\"http://www.onvif.org/ver10/events/wsdl\" xmlns:t=\"http://docs.oasis-open.org/wsn/t-1\"><t:TopicSet xmlns:tns1=\"u\"><tns1:VideoSource><MotionAlarm t:topic=\"true\"><tt:MessageDescription/></MotionAlarm></tns1:VideoSource><tns1:Device><Trigger><Relay t:topic=\"true\"/></Trigger></tns1:Device></t:TopicSet></v:GetEventPropertiesResponse>");
        h.Gate.Events!.Take(new Onvif.CameraMessage("Device/Trigger/DigitalInput", "1", "1", true, null));

        var result = (await RunAsync(h, CamerasConnector.TopicsAction)).Value;

        result.Args["offered"].ShouldBe("VideoSource/MotionAlarm → motion\nDevice/Trigger/Relay");
        result.Args["seen"].ShouldBe("Device/Trigger/DigitalInput: 1 → input");

        h.Device.KnowsEvents = false;
        (await RunAsync(h, CamerasConnector.TopicsAction)).Value.Args["offered"].ShouldBe("–");
    }

    [Fact]
    public async Task RTSP_U_019_Rtsp_looks_at_both_streams_and_shows_no_query()
    {
        await using var h = await CameraHarness.CreateAsync(x =>
        [
            CameraHarness.Onvif("gate", x.Device),
            new { id = "yard", mode = "rtsp", mainUrl = $"rtsp://127.0.0.1:{x.Rtsp.Port}/live?user=a&password=hunter", subUrl = "rtsp://127.0.0.1:1/sub" },
        ]);

        var gate = (await RunAsync(h, CamerasConnector.RtspAction)).Value.Args["streams"]!.ToString()!;
        gate.Split('\n').Select(l => l.Split(" · ")[0]).ShouldBe(["main", "sub"]);
        gate.ShouldContain("h264");

        var yard = (await RunAsync(h, CamerasConnector.RtspAction, new { cameraId = "yard" })).Value.Args["streams"]!.ToString()!;
        yard.ShouldContain($"main · rtsp://127.0.0.1:{h.Rtsp.Port}/live · h264");
        yard.ShouldContain("sub · rtsp://127.0.0.1:1/sub · Unreachable");
        yard.ShouldNotContain("hunter");
        Code(await RunAsync(h, CamerasConnector.ProbeAction, new { cameraId = "yard" })).ShouldBe(CamerasConnector.WithoutOnvifCode);
    }

    [Fact]
    public async Task RTSP_U_019_A_refused_password_is_not_sent_again_by_a_person()
    {
        await using var h = await CameraHarness.CreateAsync(password: "wrong");

        var first = (await RunAsync(h, CamerasConnector.ProbeAction)).Value;
        (first.Key, first.Args["camera"]).ShouldBe(("messages.problem.passwordRefused", "Camera gate"), "it says what to do");
        var asked = h.Device.Requests.Count;
        foreach (var action in new[] { CamerasConnector.ProbeAction, CamerasConnector.TopicsAction, CamerasConnector.ProbeAction })
        {
            var result = (await RunAsync(h, action)).Value;
            (result.Key, result.Args["camera"], result.Args["minutes"]).ShouldBe((CamerasMessages.PasswordNotSent, "Camera gate", 2), "and when it is tried again");
        }

        h.Device.Requests.Count.ShouldBe(asked);
    }

    [Fact]
    public async Task RTSP_U_019_A_camera_that_does_not_answer_is_called_that()
    {
        await using var h = await CameraHarness.CreateAsync();
        h.Device.Down = true;
        (await RunAsync(h, CamerasConnector.ProbeAction)).Value.Key.ShouldBe("messages.problem.unreachable");
    }

    [Fact]
    public async Task RTSP_U_019_The_counts_follow_the_cameras_and_one_switched_off_is_not_asked()
    {
        await using var h = await CameraHarness.CreateAsync(x => [CameraHarness.Onvif("gate", x.Device), new { id = "yard", mode = "rtsp", mainUrl = "rtsp://127.0.0.1:1/x" }]);
        await h.RoundAsync();

        var items = await h.Connector.GetDiagnosticsAsync(Ct);
        items.Select(i => (i.Id, i.Value!.AsInt(), i.Level)).ShouldBe(
            [("camerasOnline", 1, DiagnosticLevel.Info), ("camerasDegraded", 0, DiagnosticLevel.Info), ("camerasOffline", 0, DiagnosticLevel.Info), ("camerasUnknown", 1, DiagnosticLevel.Info)]);

        for (var i = 0; i < CameraSession.OfflineAfter; i++)
        {
            await h.RoundAsync("yard");
        }

        (await h.Connector.GetDiagnosticsAsync(Ct)).Single(i => i.Id == "camerasOffline").Level.ShouldBe(DiagnosticLevel.Error);

        h.Context.Devices.Disable(h.Gate.Key);
        var asked = h.Device.Requests.Count;
        Code(await RunAsync(h, CamerasConnector.ProbeAction)).ShouldBe(CamerasConnector.SwitchedOffCode);
        h.Device.Requests.Count.ShouldBe(asked);
    }

    [Fact]
    public async Task RTSP_U_019_The_manifest_declares_the_actions()
    {
        await using var h = await CameraHarness.CreateAsync();
        h.Connector.Search = (() => [], WsDiscoveryProbe.Group);
        using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(CamerasPackageTests.PackageDir, "manifest.json"), Ct));
        var actions = manifest.RootElement.GetProperty("connectors")[0].GetProperty("diagnosticActions").EnumerateArray().ToList();

        actions.Select(a => a.GetProperty("id").GetString()).ShouldBe([CamerasConnector.DiscoverAction, CamerasConnector.ProbeAction, CamerasConnector.TopicsAction, CamerasConnector.RtspAction]);
        foreach (var action in actions)
        {
            action.TryGetProperty("writesToDevice", out _).ShouldBeFalse();
            var result = await RunAsync(h, action.GetProperty("id").GetString()!, new { });
            if (action.GetProperty("parameters").TryGetProperty("required", out var required))
            {
                result.Error.FieldErrors.Single().Path.ShouldBe("/" + required[0].GetString());
            }
            else
            {
                h.Context.FakeTime.Advance(WsDiscoveryProbe.Listen);
                result.IsSuccess.ShouldBeTrue();
            }
        }

        Code(await RunAsync(h, "format")).ShouldBe(CamerasConnector.UnknownActionCode);
        Code(await RunAsync(h, CamerasConnector.ProbeAction, new { cameraId = "nobody" })).ShouldBe(CamerasConnector.UnknownCameraCode);
    }
}
