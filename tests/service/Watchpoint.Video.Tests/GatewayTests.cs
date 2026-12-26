using System.Text.Json;
using Shouldly;
using Watchpoint.Testing.Async;
using Watchpoint.Video.Contracts;
using Watchpoint.Video.Internal.Gateway;
using Xunit;

namespace Watchpoint.Video.Tests;

/// <summary>The gateway beside the node: its configuration, and the watch over it (VID §4).</summary>
public sealed class GatewayTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("wpv").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void VID_U_001_The_gateway_has_no_port_but_that_of_the_media()
    {
        var files = Files(new VideoSettings { WebRtcPort = 9000, WebRtcCandidates = ["video.example.com", "203.0.113.5:8600"] });

        var spec = files.Prepare();

        var text = File.ReadAllText(spec.Arguments[1]);
        var config = JsonDocument.Parse(text).RootElement;
        config.GetProperty("api").GetProperty("listen").GetString().ShouldBeEmpty();
        config.GetProperty("api").GetProperty("unix_listen").GetString().ShouldBe(files.Socket);
        config.GetProperty("api").GetProperty("password").GetString().ShouldBe(files.Password);
        config.GetProperty("api").GetProperty("local_auth").GetBoolean().ShouldBeTrue();
        config.GetProperty("rtsp").GetProperty("listen").GetString().ShouldBeEmpty();
        config.GetProperty("webrtc").GetProperty("listen").GetString().ShouldBe(":9000");
        config.GetProperty("webrtc").GetProperty("ice_servers").GetArrayLength().ShouldBe(0, "no server on the internet is asked");
        Texts(config.GetProperty("webrtc").GetProperty("candidates")).ShouldBe(["video.example.com:9000", "203.0.113.5:8600"]);
        config.GetProperty("ffmpeg").GetProperty("bin").GetString().ShouldBe(Path.Combine(_folder, "bin", OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg"));
        Texts(config.GetProperty("app").GetProperty("modules")).ShouldNotContain(m => m == "exec" || m == "echo" || m == "expr" || m == "file");
        config.TryGetProperty("streams", out _).ShouldBeFalse();
    }

    [Fact]
    public void VID_U_001_Nobody_else_reads_the_folder_of_the_gateway()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("The folder inherits the rights of the data folder there.");
            return;
        }

        var files = Files();
        Directory.CreateDirectory(Path.GetDirectoryName(files.Socket)!, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

        files.Prepare();

        File.GetUnixFileMode(Path.GetDirectoryName(files.Socket)!).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Files().Password.ShouldNotBe(files.Password, "new at every start of the node");
    }

    [Fact]
    public void VID_U_001_A_long_data_folder_leaves_room_for_the_socket()
    {
        var deep = Path.Combine(_folder, new string('d', 90));

        var files = new GatewayFiles(Paths(deep), new VideoSettings());

        System.Text.Encoding.UTF8.GetByteCount(files.Socket).ShouldBeLessThan(108);
        new GatewayFiles(Paths(deep + "2"), new VideoSettings()).Socket.ShouldNotBe(files.Socket);
    }

    [Theory]
    [InlineData("WRN rtsp://viewer:c@m3ra@10.0.0.5:554/live?token=abc error=timeout", "WRN rtsp://… error=timeout")]
    [InlineData("[http] get https://10.0.0.5/key/abc?x=1: EOF", "[http] get https://… EOF")]
    [InlineData("""url="rtsps://a:b@cam/1" x""", """url="rtsps://…" x""")]
    [InlineData("rtsp://viewer:c@m3", "rtsp://…")]
    [InlineData("webrtc listen addr=:8555", "webrtc listen addr=:8555")]
    public void VID_U_012_The_log_has_no_password_and_no_token_of_a_stream(string line, string logged) => GatewayFiles.HideAddresses(line).ShouldBe(logged);

    [Theory]
    [InlineData(0, 60, 32, null, "WebRtcPort")]
    [InlineData(8555, 0, 32, null, "StreamIdleTimeout")]
    [InlineData(8555, 60, 0, null, "MaxStreamsPerUser")]
    [InlineData(8555, 60, 32, "a b", "WebRtcCandidates")]
    [InlineData(8555, 60, 32, "user@host", "WebRtcCandidates")]
    [InlineData(8555, 60, 32, "host/path", "WebRtcCandidates")]
    [InlineData(8555, 60, 32, "[2001:db8::1]:8555", null)]
    [InlineData(8555, 60, 32, null, "PtzHoldTime", 0)]
    [InlineData(8555, 60, 32, null, "PtzHoldTime", 601)]
    public void VID_U_001_Settings_are_checked(int port, int idle, int streams, string? candidate, string? wrong, int hold = 30)
    {
        var problem = new VideoSettings { PtzHoldTime = TimeSpan.FromSeconds(hold), WebRtcPort = port, StreamIdleTimeout = TimeSpan.FromSeconds(idle), MaxStreamsPerUser = streams, WebRtcCandidates = candidate is null ? [] : [candidate] }.Problem();

        if (wrong is null)
        {
            problem.ShouldBeNull();
        }
        else
        {
            problem.ShouldNotBeNull().ShouldStartWith(wrong);
        }
    }

    [Fact]
    public async Task VID_U_002_A_gateway_that_stops_answering_is_started_again()
    {
        await using var node = await VideoHarness.StartAsync();
        node.Monitor.IsUp.ShouldBeTrue();
        node.Monitor.Version.ShouldBe("1.11.0");

        node.Go2rtc.Version = null;
        await node.Monitor.CheckAsync(Ct);
        await node.Monitor.CheckAsync(Ct);
        node.Go2rtc.Restarts.ShouldBe(0, "one missed answer is not the end");
        await node.Monitor.CheckAsync(Ct);

        node.Go2rtc.Restarts.ShouldBe(1);
        node.Monitor.IsUp.ShouldBeFalse();
        node.Logs.WithEventId(3301).ShouldNotBeEmpty();
        (await node.Service.RequestLiveAsync(VideoHarness.Camera, default, VideoHarness.Alice, Ct)).Error.Code.Value.ShouldBe(VideoErrors.GatewayUnavailable);

        node.Go2rtc.Version = "1.11.0";
        await node.Monitor.CheckAsync(Ct);
        node.Monitor.IsUp.ShouldBeTrue();
    }

    [Fact]
    public async Task VID_U_002_The_watch_notices_a_program_that_ended()
    {
        await using var node = new VideoHarness();
        node.Monitor.Start();
        await node.AdvanceUntilAsync(() => node.Monitor.IsUp);
        node.Go2rtc.Starts.ShouldBe(1);

        node.Go2rtc.Version = null;
        node.Go2rtc.Crash();
        node.Monitor.IsUp.ShouldBeFalse();

        node.Go2rtc.Version = "1.11.0";
        await node.AdvanceUntilAsync(() => node.Monitor.IsUp);
        await Eventually.UntilAsync(() => node.Logs.WithEventId(3300).Count() > 1, because: "logged just after it is up", ct: Ct);
        node.Logs.WithEventId(3300).Count().ShouldBe(2);
    }

    [Fact]
    public async Task VID_U_029_A_gateway_that_was_just_started_is_not_called_down()
    {
        await using var node = new VideoHarness();
        node.Go2rtc.Version = null;
        GatewayStatus Status() => node.Service.List().Single();

        await node.Monitor.CheckAsync(Ct);
        (Status().Up, Status().Starting).ShouldBe((false, true));
        for (var i = 0; i < 40; i++)
        {
            await node.Monitor.CheckAsync(Ct);
        }

        Status().Starting.ShouldBeFalse("ten seconds are enough");

        node.Go2rtc.Version = "1.11.0";
        await node.Monitor.CheckAsync(Ct);
        (Status().Up, Status().Starting).ShouldBe((true, false));
        node.Go2rtc.Version = null;
        for (var i = 0; i < 3; i++)
        {
            await node.Monitor.CheckAsync(Ct);
        }

        (Status().Up, Status().Starting).ShouldBe((false, false), "it was there");
    }

    [Fact]
    public async Task VID_U_029_A_gateway_that_ends_as_soon_as_it_starts_is_down()
    {
        await using var node = new VideoHarness();
        node.Go2rtc.Version = null;
        node.Monitor.Start();
        await Watchpoint.Testing.Async.Eventually.UntilAsync(() => node.Go2rtc.Starts == 1, ct: Ct);

        node.Go2rtc.Crash();

        node.Service.List().Single().Starting.ShouldBeFalse();
    }

    [Fact]
    public async Task VID_U_075_The_watch_goes_on_after_an_error()
    {
        await using var node = new VideoHarness();
        var failures = 0;
        node.Monitor.Up += _ => failures++ == 0 ? throw new InvalidOperationException("once") : Task.CompletedTask;
        node.Monitor.Start();

        await node.AdvanceUntilAsync(() => failures > 1);

        await node.AdvanceUntilAsync(() => node.Monitor.IsUp);
        node.Logs.WithEventId(3315).ShouldHaveSingleItem().Properties["Error"].ShouldBe("InvalidOperationException");

        // And it still ends who should have ended.
        node.Go2rtc.Consumers.Add(GatewayMonitor.ViewerAgent + "stray");
        await node.AdvanceUntilAsync(() => node.Go2rtc.Restarts == 1);
    }

    [Fact]
    public async Task VID_U_075_A_program_that_cannot_be_started_is_tried_again()
    {
        await using var node = new VideoHarness();
        node.Go2rtc.FailedStarts = 2;
        node.Monitor.Start();

        await node.AdvanceUntilAsync(() => node.Monitor.IsUp);

        node.Go2rtc.Starts.ShouldBe(1);
        node.Logs.WithEventId(3315).Count().ShouldBe(2);
    }

    [Fact]
    public async Task VID_U_002_Without_go2rtc_the_node_has_no_video()
    {
        await using var node = new VideoHarness();
        node.Go2rtc.Installed = false;

        node.Monitor.Start();

        node.Logs.WithEventId(3302).Count().ShouldBe(1);
        node.Go2rtc.Starts.ShouldBe(0);
        node.Service.List().ShouldBeEmpty();
        (await node.Service.RequestLiveAsync(VideoHarness.Camera, default, VideoHarness.Alice, Ct)).Error.Code.Value.ShouldBe(VideoErrors.GatewayUnavailable);
    }

    [Fact]
    public async Task VID_U_035_A_gateway_that_starts_again_gets_its_streams_back()
    {
        // Greeted before the watch begins: a ticket given while the streams are registered at a start is registered a second time.
        await using var node = await VideoHarness.StartAsync();
        node.Monitor.Start();
        await Eventually.UntilAsync(() => node.Go2rtc.Starts == 1, ct: Ct);
        await node.TicketAsync();
        var streams = node.Go2rtc.Streams.ToDictionary();

        // The watch is told and does not wait for its time.
        node.Go2rtc.Crash();
        await node.AdvanceUntilAsync(() => node.Go2rtc.Calls.Count > 1);

        node.Go2rtc.Streams.ShouldBe(streams);
        node.Go2rtc.Calls.ShouldBe(["put", "put"]);
    }

    [Fact]
    public async Task VID_U_065_A_viewer_that_the_gateway_does_not_end_costs_a_restart_that_is_counted()
    {
        await using var node = await VideoHarness.StartAsync();
        var viewer = await node.WatchAsync();
        node.Go2rtc.Consumers.UnionWith([viewer.Gateway.Agent, "go2rtc/1.11.0"]);
        node.Time.Advance(TimeSpan.FromMinutes(5));
        await node.Monitor.CheckAsync(Ct);
        await viewer.CloseAsync();
        await viewer.Served;

        await node.Monitor.CheckAsync(Ct);
        node.Time.Advance(GatewayMonitor.EndedGrace - TimeSpan.FromSeconds(1));
        await node.Monitor.CheckAsync(Ct);
        node.Go2rtc.Restarts.ShouldBe(0, "go2rtc notices late by itself");
        node.Time.Advance(TimeSpan.FromSeconds(1));
        await node.Monitor.CheckAsync(Ct);

        node.Go2rtc.Restarts.ShouldBe(1);
        node.Logs.WithEventId(3303).Count().ShouldBe(1);
        node.Service.List().Single().ForcedRestarts.ShouldBe(1);

        await node.Monitor.CheckAsync(Ct);
        node.Time.Advance(GatewayMonitor.EndedGrace);
        await node.Monitor.CheckAsync(Ct);
        node.Go2rtc.Restarts.ShouldBe(1);
    }

    private static IEnumerable<string?> Texts(JsonElement list) => list.EnumerateArray().Select(e => e.GetString());

    private GatewayFiles Files(VideoSettings? settings = null) => new(Paths(Path.Combine(_folder, "data")), settings ?? new VideoSettings());

    private VideoFolders Paths(string data) => new(data, Path.Combine(_folder, "bin"));
}
