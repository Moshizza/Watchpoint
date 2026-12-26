using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Shouldly;
using Watchpoint.IntegrationTests.Api;
using Watchpoint.IntegrationTests.Host;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Watchpoint.Testing.Http;
using Watchpoint.Testing.Net;
using Xunit;

namespace Watchpoint.IntegrationTests.Video;

/// <summary>A node with the real go2rtc and four simulated cameras; the system gives no picture of the fourth.</summary>
public sealed class VideoNodeFixture(PostgresContainerFixture postgres) : ApiNodeFixture(postgres)
{
    internal const string Password = "Qv7#mK2!pL9@wZ4r";

    internal int MediaPort { get; } = TestPorts.Free();

    internal Guid[] Cameras { get; private set; } = [];

    /// <summary>A ticket of the start, for the test that needs an old one.</summary>
    internal JsonNode OldTicket { get; private set; } = new JsonObject();

    protected override void Configure(Dictionary<string, JsonNode> sections)
    {
        var identity = (JsonObject)sections["Identity"];
        identity["SignInRatePerIp"] = 1000;
        identity["SignInRatePerLogin"] = 1000;
        // As much as a node can be told to write: what must not be in the log is not there at Debug either.
        sections["Logging"] = new JsonObject
        {
            ["MinimumLevel"] = "Debug",
            ["Overrides"] = new JsonObject { ["Microsoft.AspNetCore"] = "Debug", ["Microsoft.EntityFrameworkCore"] = "Warning" },
        };
        sections["Video"] = new JsonObject { ["WebRtcPort"] = MediaPort, ["MaxStreamsPerUser"] = 60 };
    }

    protected override async Task AfterReadyAsync(HttpClient admin, CancellationToken ct)
    {
        await Go2rtcBinary.InstallAsync(Path.Combine(DataDirectory, "bin"), ct);
        await InstallDecoderAsync(ct);
        await PatchSimulatorSettingsAsync(admin, new Dictionary<string, object> { ["cameras"] = 4 }, ct);
        await RestartHostAsync(ct);
        using var again = Client(AdminToken);
        await PollAsync(async () => (Cameras = await CamerasAsync(again, ct)).Length == 4, TestTimeouts.Container * 3, "the cameras are imported", ct);
        await PollAsync(async () => (await GatewayAsync(again, ct))?["up"]?.GetValue<bool>() == true, TestTimeouts.Container, "the gateway answers", ct);
        OldTicket = (await PostAsync(again, $"api/v1/video/cameras/{Cameras[0]}/live", ct)).Body;
    }

    internal static async Task<JsonNode?> GatewayAsync(HttpClient admin, CancellationToken ct) =>
        JsonNode.Parse(await admin.GetStringAsync("api/v1/video/gateways", ct))!["items"]!.AsArray().SingleOrDefault();

    internal static async Task<(HttpStatusCode Status, JsonNode Body)> PostAsync(HttpClient client, string path, CancellationToken ct)
    {
        using var response = await client.PostAsJsonAsync(path, new { profile = "sub" }, ct);
        return (response.StatusCode, JsonNode.Parse(await response.Content.ReadAsStringAsync(ct))!);
    }

    /// <summary>What the stand-in for FFmpeg was started with and how much it was given.</summary>
    internal string DecoderNote => Path.Combine(DataDirectory, "bin", "ffmpeg.note");

    /// <summary>What the stand-in gives: a grey picture of 16×16.</summary>
    internal static byte[] Picture { get; } = Convert.FromBase64String(
        "/9j/4AAQSkZJRgABAgAAAQABAAD/2wBDAAg+Pkk+SVVVVVVVVWRdZGhoaGRkZGRoaGhwcHCDg4NwcHBoaHBwfHyDg4+Tj4eHg4eTk5ubm7q6srLZ2eD/////xABKAAEAAAAAAAAAAAAAAAAAAAAAAQEAAAAAAAAAAAAAAAAAAAAAEAEAAAAAAAAAAAAAAAAAAAAAEQEAAAAAAAAAAAAAAAAAAAAA/8AAEQgAEAAQAwEiAAIRAAMRAP/aAAwDAQACEQMRAD8AAA//2Q==");

    /// <summary>A stand-in: the archive of FFmpeg has 120 MB, too much for every job of CI. go2rtc is the real one; what FFmpeg makes of a picture was measured (ADR-004).</summary>
    private async Task InstallDecoderAsync(CancellationToken ct)
    {
        var program = Path.Combine(DataDirectory, "bin", "ffmpeg");
        await File.WriteAllBytesAsync(program + ".jpg", Picture, ct);
        await File.WriteAllTextAsync(program, $"#!/bin/sh\necho \"$@\" > '{DecoderNote}'\nwc -c >> '{DecoderNote}'\ncat '{program}.jpg'\n", ct);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(program, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static async Task<Guid[]> CamerasAsync(HttpClient admin, CancellationToken ct) =>
        [.. JsonNode.Parse(await admin.GetStringAsync("api/v1/devices?limit=200", ct))!["items"]!.AsArray()
            .Where(d => d!.ToJsonString().Contains("video.camera", StringComparison.Ordinal)).OrderBy(d => d!["nativeId"]!.GetValue<string>(), StringComparer.Ordinal).Select(d => d!["id"]!.GetValue<Guid>())];
}

/// <summary>Live video through a real node and the real go2rtc (VID §4, §6). What a browser shows is in the scenario VID-I-001.</summary>
[Trait("layer", "I")]
[Trait("spec", "VID")]
[Collection(SerialHostProcesses.Name)]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores", Justification = "Test naming convention")]
public sealed class VideoGatewayTests(VideoNodeFixture node) : IClassFixture<VideoNodeFixture>
{
    private const string Codecs = "avc1.640029,avc1.64002A,avc1.640033,hvc1.1.6.L153.B0,mp4a.40.2";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task VID_I_003_A_ticket_opens_one_stream_once()
    {
        using var admin = node.Client(node.AdminToken);
        var ticket = await TicketAsync(admin);

        using (var viewer = await ConnectAsync(ticket))
        {
            (await PlayAsync(viewer)).ShouldBeGreaterThan(10_000);
        }

        (await RefusedAsync(ticket["ticket"]!.GetValue<string>())).ShouldBe("video.ticket.invalid");
        (await RefusedAsync(string.Empty)).ShouldBe("video.ticket.invalid");
        await ApiNodeFixture.PollAsync(() => Task.FromResult(DateTimeOffset.UtcNow > node.OldTicket["expiresAt"]!.GetValue<DateTimeOffset>()),
            TimeSpan.FromSeconds(35), "the ticket of the start is old", Ct);
        (await RefusedAsync(node.OldTicket["ticket"]!.GetValue<string>())).ShouldBe("video.ticket.expired");
    }

    [Fact]
    public async Task VID_I_004_After_a_crash_of_the_gateway_a_new_ticket_shows_the_camera_again()
    {
        using var admin = node.Client(node.AdminToken);
        using var viewer = await ConnectAsync(await TicketAsync(admin));
        await PlayAsync(viewer);
        var pid = await ProcessIdAsync();

        using (var gateway = Process.GetProcessById(pid!.Value))
        {
            gateway.Kill();
        }

        (await EndAsync(viewer)).ShouldBe("gatewayLost");

        // Another process first: until the node has noticed the end, it still calls the old one up.
        await ApiNodeFixture.PollAsync(async () => await ProcessIdAsync() is { } next && next != pid
            && (await VideoNodeFixture.GatewayAsync(admin, Ct))!["up"]!.GetValue<bool>(), TestTimeouts.Container, "the gateway is there again", Ct);
        using var second = await ConnectAsync(await TicketAsync(admin));
        (await PlayAsync(second)).ShouldBeGreaterThan(10_000);
    }

    [Fact]
    public async Task VID_I_006_Fifty_viewers_share_one_connection_to_the_camera()
    {
        using var admin = node.Client(node.AdminToken);
        var viewers = new List<ClientWebSocket>();
        try
        {
            for (var i = 0; i < 50; i++)
            {
                viewers.Add(await ConnectAsync(await TicketAsync(admin, camera: 1)));
            }

            (await Task.WhenAll(viewers.Select(PlayAsync))).ShouldAllBe(bytes => bytes > 10_000);
            var stream = (await StreamsAsync()).Single(s => s!["consumers"] is JsonArray { Count: > 1 })!;
            stream["consumers"]!.AsArray().Count.ShouldBe(50);
            stream["producers"]!.AsArray().Count.ShouldBe(1);
            (await VideoNodeFixture.GatewayAsync(admin, Ct))!["viewers"]!.GetValue<int>().ShouldBeGreaterThanOrEqualTo(50);
        }
        finally
        {
            viewers.ForEach(v => v.Dispose());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task VID_I_007_The_gateway_sends_nothing_more_after_the_session_or_the_right_is_gone(bool session)
    {
        using var admin = node.Client(node.AdminToken);
        var (id, person) = await UserAsync(admin, "video.live", "operate.devices.view");
        using var _ = person;
        var others = await ConsumersAsync();
        using var viewer = await ConnectAsync(await TicketAsync(person, camera: 2));
        await PlayAsync(viewer);
        var mine = (await ConsumersAsync()).Except(others).ShouldHaveSingleItem();

        if (session)
        {
            (await person.PostAsJsonAsync("api/v1/auth/sign-out", new { }, Ct)).IsSuccessStatusCode.ShouldBeTrue();
        }
        else
        {
            var version = JsonNode.Parse(await admin.GetStringAsync($"api/v1/users/{id}/grants", Ct))!["version"]!.GetValue<long>();
            using var put = await admin.PutVersionedAsync($"api/v1/users/{id}/grants", version, new { grants = new[] { Grant("operate.devices.view") } }, Ct);
            put.IsSuccessStatusCode.ShouldBeTrue(await put.Content.ReadAsStringAsync(Ct));
        }

        (await EndAsync(viewer)).ShouldBe(session ? "sessionRevoked" : "rightLost");
        await ApiNodeFixture.PollAsync(async () => !(await ConsumersAsync()).Contains(mine), TestTimeouts.Default, "go2rtc does not send to them", Ct);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task VID_I_011_A_stream_ends_when_its_camera_or_its_connection_is_disabled(bool camera)
    {
        using var admin = node.Client(node.AdminToken);
        using var viewer = await ConnectAsync(await TicketAsync(admin, camera: 2));
        await PlayAsync(viewer);
        var connection = JsonNode.Parse(await admin.GetStringAsync("api/v1/connections", Ct))!["items"]![0]!["id"]!.GetValue<string>();

        async Task SwitchAsync(bool on)
        {
            using var done = camera
                ? await admin.PostAsJsonAsync("api/v1/registry/batch", new { changes = new[] { new { op = "patchDevice", id = node.Cameras[2], patch = new { enabled = on } } } }, Ct)
                : await admin.PostAsJsonAsync($"api/v1/connections/{connection}/{(on ? "start" : "stop")}", new { }, Ct);
            done.IsSuccessStatusCode.ShouldBeTrue(await done.Content.ReadAsStringAsync(Ct));
        }

        await SwitchAsync(false);
        try
        {
            (await EndAsync(viewer)).ShouldBe("cameraGone");
        }
        finally
        {
            await SwitchAsync(true);
            await ApiNodeFixture.PollAsync(async () => (await VideoNodeFixture.PostAsync(admin, $"api/v1/video/cameras/{node.Cameras[2]}/live", Ct)).Status == HttpStatusCode.OK,
                TestTimeouts.Container, "the camera is there again", Ct);
        }
    }

    [Fact]
    public async Task VID_I_008_The_media_port_answers_only_the_client_of_a_running_stream()
    {
        using var admin = node.Client(node.AdminToken);
        var (_, person) = await UserAsync(admin, "video.live", "operate.devices.view");
        using var __ = person;
        using var viewer = await ConnectAsync(await TicketAsync(person));
        var peer = new IcePeer();
        await SendAsync(viewer, "webrtc/offer", peer.Offer);
        string answer;
        while (true)
        {
            var message = JsonNode.Parse(Encoding.UTF8.GetString((await ReadAsync(viewer)).Data))!;
            message["type"]!.GetValue<string>().ShouldNotBe("error", message.ToJsonString());
            if (message["type"]!.GetValue<string>() == "webrtc/answer")
            {
                answer = message["value"]!.GetValue<string>();
                break;
            }
        }

        var gateway = IcePeer.Credentials(answer);
        (await peer.IsAnsweredAsync(node.MediaPort, gateway, Ct)).ShouldBeTrue("the client itself");
        (await peer.IsAnsweredAsync(node.MediaPort, (gateway.User, "a" + gateway.Password[1..] + "b"), Ct)).ShouldBeFalse("without the password");
        (await peer.IsAnsweredAsync(node.MediaPort, ("somebody", gateway.Password), Ct)).ShouldBeFalse("without the name");
        (await TcpSaysAsync(node.MediaPort)).ShouldBe(0);

        (await person.PostAsJsonAsync("api/v1/auth/sign-out", new { }, Ct)).IsSuccessStatusCode.ShouldBeTrue();
        (await EndAsync(viewer)).ShouldBe("sessionRevoked");

        // The client is told while go2rtc is: the end of the stream there can come some milliseconds later. "Not answered" is five questions in two seconds.
        await ApiNodeFixture.PollAsync(async () => !await peer.IsAnsweredAsync(node.MediaPort, gateway, Ct), TestTimeouts.Default, "the stream has ended", Ct);
    }

    [Fact]
    public async Task VID_I_009_Rights_decide_what_a_person_gets()
    {
        using var admin = node.Client(node.AdminToken);
        var path = $"api/v1/video/cameras/{node.Cameras[0]}";
        var (_, blind) = await UserAsync(admin, "video.live");
        var (_, still) = await UserAsync(admin, "operate.devices.view");
        using var _ = blind;
        using var __ = still;
        using var anonymous = node.Client();

        (await VideoNodeFixture.PostAsync(blind, path + "/live", Ct)).Status.ShouldBe(HttpStatusCode.NotFound);
        (await VideoNodeFixture.PostAsync(still, path + "/live", Ct)).Status.ShouldBe(HttpStatusCode.Forbidden);
        (await still.GetAsync(path + "/capabilities", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await anonymous.GetAsync(path + "/capabilities", Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await blind.GetAsync("api/v1/video/gateways", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        var capabilities = JsonNode.Parse(await admin.GetStringAsync(path + "/capabilities", Ct))!;
        capabilities["live"]!.GetValue<bool>().ShouldBeTrue();
        capabilities["subStream"]!.GetValue<bool>().ShouldBeTrue();
    }

    [Fact]
    public async Task VID_I_012_One_person_has_a_camera_by_hand_and_by_command()
    {
        using var admin = node.Client(node.AdminToken);
        var camera = await CameraWithAsync(admin, "ptz");
        var path = $"api/v1/video/cameras/{camera}";
        string[] operate = ["operate.devices.view", "video.live", "video.ptz", "commands.ptz.home"];
        var (guardId, guard) = await UserAsync(admin, operate);
        var (otherId, other) = await UserAsync(admin, operate);
        var (_, watcher) = await UserAsync(admin, "operate.devices.view", "video.live");
        using var first = guard;
        using var second = other;
        using var third = watcher;

        (await watcher.PostAsJsonAsync(path + "/ptz", new { action = "home" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await watcher.PostAsync(new Uri(path + "/ptz/ticket", UriKind.Relative), null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await guard.PostAsJsonAsync(path + "/ptz", new { action = "move", pan = 3 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        JsonNode.Parse(await guard.GetStringAsync(path + "/presets", Ct))!["items"]!.AsArray().Count.ShouldBeGreaterThan(0);

        // By hand, over a connection of its own.
        using var ticketed = await guard.PostAsync(new Uri(path + "/ptz/ticket", UriKind.Relative), null, Ct);
        var ticket = JsonNode.Parse(await ticketed.Content.ReadAsStringAsync(Ct))!;
        using var moving = await ConnectAsync(ticket);
        (await MessageAsync(moving))["by"].ShouldBeNull();
        await moving.SendAsync(Encoding.UTF8.GetBytes("""{"action":"move","pan":0.3}"""), WebSocketMessageType.Text, true, Ct);
        var state = await MessageAsync(moving);
        (state["type"]!.GetValue<string>(), state["mine"]!.GetValue<bool>()).ShouldBe(("state", true));

        // Somebody else: refused by hand and by command, with who has it.
        using (var refused = await other.PostAsJsonAsync(path + "/ptz", new { action = "home" }, Ct))
        {
            refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            var problem = JsonNode.Parse(await refused.Content.ReadAsStringAsync(Ct))!;
            problem["code"]!.GetValue<string>().ShouldBe("video.ptz.locked");
            problem.ToJsonString().ShouldContain(state["by"]!.GetValue<string>());
        }

        var failed = await CommandAsync(other, camera, "failed");
        failed.ToJsonString().ShouldContain("errors.video.ptz.locked");
        await CommandAsync(guard, camera, "succeeded");

        // They let go; the next one has it.
        await moving.SendAsync(Encoding.UTF8.GetBytes("""{"action":"release"}"""), WebSocketMessageType.Text, true, Ct);
        while ((state = await MessageAsync(moving))["by"] is not null)
        {
        }

        (await other.PostAsJsonAsync(path + "/ptz", new { action = "home" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await MessageAsync(moving))["mine"]!.GetValue<bool>().ShouldBeFalse("the first one is told without doing anything");

        // The right is taken away: the connection ends, and the audit trail has who had the camera, once each.
        var version = JsonNode.Parse(await admin.GetStringAsync($"api/v1/users/{guardId}/grants", Ct))!["version"]!.GetValue<long>();
        using (var put = await admin.PutVersionedAsync($"api/v1/users/{guardId}/grants", version, new { grants = new[] { Grant("operate.devices.view") } }, Ct))
        {
            put.IsSuccessStatusCode.ShouldBeTrue(await put.Content.ReadAsStringAsync(Ct));
        }

        (await EndAsync(moving)).ShouldBe("rightLost");
        var now = DateTimeOffset.UtcNow;
        async Task<List<Guid>> WhoAsync(string action) =>
            [.. JsonNode.Parse(await admin.GetStringAsync($"api/v1/audit?action={action}&from={now.AddHours(-1):yyyy-MM-ddTHH:mm:ssZ}&to={now.AddHours(1):yyyy-MM-ddTHH:mm:ssZ}", Ct))!["items"]!.AsArray()
                .Where(r => r!.ToJsonString().Contains(camera.ToString(), StringComparison.Ordinal)).Select(r => r!["actor"]!["id"]!.GetValue<Guid>())];
        await ApiNodeFixture.PollAsync(async () => (await WhoAsync("video.ptzTaken")).Count == 2, TestTimeouts.Default, "the audit has both", Ct);
        (await WhoAsync("video.ptzTaken")).ShouldBe([guardId, otherId], ignoreOrder: true);
        (await WhoAsync("video.ptzRefused")).ShouldBe([otherId], "one record, not one a try");
    }

    [Fact]
    public async Task VID_I_013_A_recording_plays_and_only_as_far_back_as_the_person_may_look()
    {
        using var admin = node.Client(node.AdminToken);
        var (_, person) = await UserAsync(admin, Grant("operate.devices.view"), new { permission = "video.playback", scope = new { everything = true }, constraints = new { maxLookbackSeconds = 10800 } });
        using var _ = person;
        var camera = await CameraWithAsync(admin, "playback");
        var path = $"api/v1/video/cameras/{camera}";
        var now = DateTimeOffset.UtcNow;

        var timeline = JsonNode.Parse(await person.GetStringAsync($"{path}/timeline?from={now.AddHours(-9):yyyy-MM-ddTHH:mm:ssZ}&to={now:yyyy-MM-ddTHH:mm:ssZ}", Ct))!;
        var recordings = timeline["recordings"]!.AsArray().Select(r => r!["from"]!.GetValue<DateTimeOffset>()).ToList();
        recordings.ShouldNotBeEmpty();
        recordings.ShouldAllBe(from => from >= now.AddHours(-3).AddMinutes(-1));
        var start = recordings[^1];

        using (var refused = await person.PostAsJsonAsync(path + "/playback", new { start = now.AddHours(-4) }, Ct))
        {
            refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            JsonNode.Parse(await refused.Content.ReadAsStringAsync(Ct))!["code"]!.GetValue<string>().ShouldBe("video.playback.lookback_exceeded");
        }

        using var given = await person.PostAsJsonAsync(path + "/playback", new { start }, Ct);
        given.StatusCode.ShouldBe(HttpStatusCode.OK, await given.Content.ReadAsStringAsync(Ct));
        using (var viewer = await ConnectAsync(JsonNode.Parse(await given.Content.ReadAsStringAsync(Ct))!))
        {
            (await PlayAsync(viewer)).ShouldBeGreaterThan(0);
            await viewer.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, Ct);
            await EndAsync(viewer);
        }

        JsonNode? details = null;
        await ApiNodeFixture.PollAsync(async () => (details = JsonNode.Parse(await admin.GetStringAsync(
            $"api/v1/audit?action=video.playbackViewed&from={now.AddHours(-1):yyyy-MM-ddTHH:mm:ssZ}&to={now.AddHours(1):yyyy-MM-ddTHH:mm:ssZ}", Ct))!["items"]!.AsArray().SingleOrDefault()) is not null,
            TestTimeouts.Default, "the audit has the range", Ct);
        details!.ToJsonString().ShouldContain(camera.ToString());
    }

    [Fact]
    public async Task VID_I_014_A_picture_is_stored_and_opened_by_who_may_see_the_camera()
    {
        using var admin = node.Client(node.AdminToken);
        var (_, watcher) = await UserAsync(admin, "operate.devices.view", "video.live");
        var (_, player) = await UserAsync(admin, "operate.devices.view", "video.playback");
        var (_, other) = await UserAsync(admin, "operate.devices.view");
        using var first = watcher;
        using var second = player;
        using var third = other;
        var path = $"api/v1/video/cameras/{await CameraWithAsync(admin, "playback")}";
        async Task<string> TakenAsync(HttpClient who, string what, object? body)
        {
            using var response = await who.PostAsJsonAsync(path + what, body ?? new { }, Ct);
            var text = await response.Content.ReadAsStringAsync(Ct);
            response.StatusCode.ShouldBe(HttpStatusCode.OK, text);
            return JsonNode.Parse(text)!["id"]!.GetValue<string>();
        }

        async Task<HttpStatusCode> OpenAsync(HttpClient who, string file)
        {
            using var response = await who.GetAsync(new Uri($"api/v1/files/{file}/content", UriKind.Relative), Ct);
            return response.StatusCode;
        }

        var now = DateTimeOffset.UtcNow;
        var live = await TakenAsync(watcher, "/snapshot", null);
        var timeline = JsonNode.Parse(await player.GetStringAsync($"{path}/timeline?from={now.AddMinutes(-50):yyyy-MM-ddTHH:mm:ssZ}&to={now:yyyy-MM-ddTHH:mm:ssZ}", Ct))!;
        var at = timeline["recordings"]!.AsArray()[0]!["from"]!.GetValue<DateTimeOffset>().AddMinutes(1);
        var recorded = await TakenAsync(player, "/playback/snapshot", new { at });

        (await OpenAsync(watcher, live), await OpenAsync(player, live), await OpenAsync(other, live)).ShouldBe((HttpStatusCode.OK, HttpStatusCode.NotFound, HttpStatusCode.NotFound));
        (await OpenAsync(watcher, recorded), await OpenAsync(player, recorded), await OpenAsync(other, recorded)).ShouldBe((HttpStatusCode.NotFound, HttpStatusCode.OK, HttpStatusCode.NotFound));
        (await other.PostAsJsonAsync(path + "/snapshot", new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await watcher.PostAsJsonAsync(path + "/bookmarks", new { at, text = "x" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        (await player.PostAsJsonAsync(path + "/bookmarks", new { at, text = "Porte forcée" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        timeline = JsonNode.Parse(await player.GetStringAsync($"{path}/timeline?from={now.AddHours(-2):yyyy-MM-ddTHH:mm:ssZ}&to={now:yyyy-MM-ddTHH:mm:ssZ}", Ct))!;
        timeline["bookmarks"]!.AsArray().Select(b => b!["text"]!.GetValue<string>()).ShouldContain("Porte forcée");
    }

    [Fact]
    public async Task VID_I_015_An_export_becomes_a_file_with_its_hash_for_who_may_have_it()
    {
        using var admin = node.Client(node.AdminToken);
        object[] rights = [Grant("operate.devices.view"), Grant("video.playback"), Grant("video.live")];
        var (_, person) = await UserAsync(admin, [.. rights, new { permission = "video.export", scope = new { everything = true }, constraints = new { requireReason = true } }]);
        var (_, player) = await UserAsync(admin, rights);
        using var first = person;
        using var second = player;
        var camera = await CameraWithAsync(admin, "playback");
        var now = DateTimeOffset.UtcNow;
        var timeline = JsonNode.Parse(await person.GetStringAsync($"api/v1/video/cameras/{camera}/timeline?from={now.AddMinutes(-50):yyyy-MM-ddTHH:mm:ssZ}&to={now:yyyy-MM-ddTHH:mm:ssZ}", Ct))!;
        var from = timeline["recordings"]!.AsArray()[0]!["from"]!.GetValue<DateTimeOffset>().AddMinutes(1);
        async Task<(HttpStatusCode Status, JsonNode Body)> AskAsync(HttpClient who, string? reason, string? password = null)
        {
            using var response = await who.PostAsJsonAsync("api/v1/video/exports", new { cameras = new[] { camera }, from, to = from.AddSeconds(20), format = "application/zip", reason, password }, Ct);
            return (response.StatusCode, JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!);
        }

        (await AskAsync(player, "x")).Status.ShouldBe(HttpStatusCode.Forbidden);
        (await AskAsync(person, null)).Status.ShouldBe(HttpStatusCode.BadRequest);
        var password = "film-" + Guid.NewGuid().ToString("N");
        (await AskAsync(person, "x", password)).Body["code"]!.GetValue<string>().ShouldBe("video.capability.unsupported", "the simulator sets none");
        var (status, asked) = await AskAsync(person, "Porte forcée");
        status.ShouldBe(HttpStatusCode.Accepted, asked.ToJsonString());

        var path = $"api/v1/video/exports/{asked["id"]!.GetValue<Guid>()}";
        JsonNode export = asked;
        await ApiNodeFixture.PollAsync(async () => (export = JsonNode.Parse(await person.GetStringAsync(path, Ct))!)["state"]!.GetValue<string>() is not ("waiting" or "starting" or "running"), TestTimeouts.Default, "the export ends", Ct);
        export["state"]!.GetValue<string>().ShouldBe("ready", export.ToJsonString());
        var content = new Uri($"api/v1/files/{export["fileId"]!.GetValue<Guid>()}/content", UriKind.Relative);
        var file = await person.GetByteArrayAsync(content, Ct);
        (file.LongLength, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(file))).ShouldBe((export["size"]!.GetValue<long>(), export["sha256"]!.GetValue<string>()));
        using (var refused = await player.GetAsync(content, Ct))
        {
            refused.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }

        JsonNode.Parse(await person.GetStringAsync("api/v1/video/exports", Ct))!["items"]!.AsArray().Count.ShouldBe(1);
        JsonNode.Parse(await admin.GetStringAsync("api/v1/video/exports", Ct))!["items"]!.AsArray().ShouldBeEmpty("those of others are not listed");
        (await admin.GetAsync(new Uri(path, UriKind.Relative), Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        var trail = string.Empty;
        await ApiNodeFixture.PollAsync(async () => (trail = await admin.GetStringAsync(
            $"api/v1/audit?action=video.exportReady&from={now.AddHours(-1):yyyy-MM-ddTHH:mm:ssZ}&to={now.AddHours(1):yyyy-MM-ddTHH:mm:ssZ}", Ct)).Contains(export["sha256"]!.GetValue<string>(), StringComparison.Ordinal),
            TestTimeouts.Default, "the audit has the hash", Ct);
        (await LogAsync()).ShouldNotContain(password);
    }

    [Fact]
    public async Task VID_I_017_An_export_that_wants_a_second_person_waits_for_one()
    {
        using var admin = node.Client(node.AdminToken);
        object[] rights = [Grant("operate.devices.view"), Grant("video.playback")];
        var (personId, person) = await UserAsync(admin, [.. rights, new { permission = "video.export", scope = new { everything = true }, constraints = new { requireFourEyes = true } }]);
        var (secondId, second) = await UserAsync(admin, [.. rights, Grant("video.export"), Grant("commands.approve")]);
        var (_, third) = await UserAsync(admin, [.. rights, Grant("video.export")]);
        using var first = person;
        using var approver = second;
        using var other = third;
        var camera = await CameraWithAsync(admin, "playback");
        var from = DateTimeOffset.UtcNow.AddMinutes(-30);
        async Task<Guid> AskAsync()
        {
            using var response = await person.PostAsJsonAsync("api/v1/video/exports", new { cameras = new[] { camera }, from, to = from.AddSeconds(20), format = "application/zip" }, Ct);
            var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!;
            body["state"]!.GetValue<string>().ShouldBe("awaitingApproval", body.ToJsonString());
            return body["id"]!.GetValue<Guid>();
        }

        async Task<HttpStatusCode> DecideAsync(HttpClient who, Guid export, string how, object? body = null)
        {
            using var response = await who.PostAsJsonAsync($"api/v1/video/exports/{export}/{how}", body ?? new { }, Ct);
            return response.StatusCode;
        }

        var export = await AskAsync();
        JsonNode.Parse(await second.GetStringAsync("api/v1/video/exports/approvals", Ct))!["items"]!.AsArray().Select(e => (e!["id"]!.GetValue<Guid>(), e["requestedBy"]!["id"]!.GetValue<Guid>())).ShouldBe([(export, personId)]);
        JsonNode.Parse(await third.GetStringAsync("api/v1/video/exports/approvals", Ct))!["items"]!.AsArray().ShouldBeEmpty();
        (await DecideAsync(person, export, "approve"), await DecideAsync(third, export, "approve"), await DecideAsync(second, export, "approve")).ShouldBe((HttpStatusCode.Forbidden, HttpStatusCode.NotFound, HttpStatusCode.NoContent));
        JsonNode state = new JsonObject();
        await ApiNodeFixture.PollAsync(async () => (state = JsonNode.Parse(await person.GetStringAsync($"api/v1/video/exports/{export}", Ct))!)["state"]!.GetValue<string>() is "ready" or "failed", TestTimeouts.Default, "the export ends", Ct);
        (state["state"]!.GetValue<string>(), state["decidedBy"]!["id"]!.GetValue<Guid>()).ShouldBe(("ready", secondId), state.ToJsonString());

        var refused = await AskAsync();
        (await DecideAsync(second, refused, "reject")).ShouldBe(HttpStatusCode.BadRequest);
        (await DecideAsync(second, refused, "reject", new { reason = "Pas cette caméra" })).ShouldBe(HttpStatusCode.NoContent);
        state = JsonNode.Parse(await person.GetStringAsync($"api/v1/video/exports/{refused}", Ct))!;
        (state["error"]!.GetValue<string>(), state["decisionReason"]!.GetValue<string>()).ShouldBe(("video.export.rejected", "Pas cette caméra"));
    }

    [Fact]
    public async Task VID_I_018_A_camera_whose_system_gives_no_picture_has_one_of_its_live_stream()
    {
        using var admin = node.Client(node.AdminToken);
        var path = $"api/v1/video/cameras/{node.Cameras[3]}";
        JsonNode.Parse(await admin.GetStringAsync(path + "/capabilities", Ct))!["snapshot"]!.GetValue<bool>().ShouldBeTrue();
        using var taken = await admin.PostAsJsonAsync(path + "/snapshot", new { }, Ct);
        var picture = JsonNode.Parse(await taken.Content.ReadAsStringAsync(Ct))!;
        taken.StatusCode.ShouldBe(HttpStatusCode.OK, picture.ToJsonString());
        var content = await admin.GetByteArrayAsync($"api/v1/files/{picture["id"]!.GetValue<Guid>()}/content", Ct);
        content.ShouldBe(VideoNodeFixture.Picture);

        var note = await File.ReadAllLinesAsync(node.DecoderNote, Ct);
        note[0].ShouldNotContain("://");
        note[0].ShouldNotContain("127.0.0.1");
        int.Parse(note[1], CultureInfo.InvariantCulture).ShouldBeGreaterThan(100, "a whole picture of the stream");
        (await admin.PostAsJsonAsync(path + "/playback/snapshot", new { at = DateTimeOffset.UtcNow.AddMinutes(-30) }, Ct)).StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task VID_I_010_The_password_of_a_camera_and_a_ticket_are_in_no_log()
    {
        using var admin = node.Client(node.AdminToken);
        var unknown = Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)) + "-unknown-ok";
        await RefusedAsync(unknown);
        var ended = Ends(await LogAsync());
        var ticket = await TicketAsync(admin);
        using (var viewer = await ConnectAsync(ticket))
        {
            await PlayAsync(viewer);
        }

        await RefusedAsync(ticket["ticket"]!.GetValue<string>());
        await ApiNodeFixture.PollAsync(async () => Ends(await LogAsync()) > ended, TestTimeouts.Default, "the end of the stream is in the log", Ct);

        // go2rtc itself has the address; the configuration file does not.
        var configuration = await File.ReadAllTextAsync(ConfigurationFile, Ct);
        configuration.ShouldNotContain("rtsp://");
        configuration.ShouldNotContain("http://");
        var log = await LogAsync();
        log.ShouldContain("\"Level\":\"Debug\"");
        log.ShouldContain("/video/v1/ws");
        var gatewayPassword = JsonNode.Parse(configuration)!["api"]!["password"]!.GetValue<string>();
        foreach (var secret in new[] { gatewayPassword, ticket["ticket"]!.GetValue<string>(), unknown, node.OldTicket["ticket"]!.GetValue<string>(), "@127.0.0.1:" })
        {
            log.Contains(secret, StringComparison.Ordinal).ShouldBeFalse(secret);
        }

        static int Ends(string text) => System.Text.RegularExpressions.Regex.Count(text, "Stream of camera [^\"]* ended", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(10));
    }

    /// <summary>Everything the node wrote, not only what the test keeps of its output.</summary>
    private async Task<string> LogAsync()
    {
        var text = new StringBuilder();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(node.DataDirectory, "logs")))
        {
            await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            text.Append(await reader.ReadToEndAsync(Ct));
        }

        return text.ToString();
    }

    private string ConfigurationFile =>
        Directory.EnumerateFiles(Path.Combine(node.DataDirectory, "video"), "go2rtc.json").Single();

    /// <summary>The process of the gateway; <see langword="null"/> while there is none.</summary>
    private async Task<int?> ProcessIdAsync()
    {
        var file = Path.Combine(node.DataDirectory, "run", "go2rtc.pid");
        return File.Exists(file) && int.TryParse((await File.ReadAllLinesAsync(file, Ct)).FirstOrDefault(), CultureInfo.InvariantCulture, out var id) ? id : null;
    }

    private static async Task<JsonNode> MessageAsync(ClientWebSocket socket) => JsonNode.Parse((await ReadAsync(socket)).Data)!;

    private async Task<Guid> CameraWithAsync(HttpClient admin, string capability)
    {
        foreach (var camera in node.Cameras)
        {
            var capabilities = JsonNode.Parse(await admin.GetStringAsync($"api/v1/video/cameras/{camera}/capabilities", Ct))!;
            if (capabilities[capability] is JsonArray { Count: > 0 } || capabilities[capability] is JsonValue flag && flag.GetValue<bool>())
            {
                return camera;
            }
        }

        throw new InvalidOperationException("No camera has " + capability);
    }

    /// <summary>Sends <c>ptz.home</c> and waits for its end.</summary>
    private static async Task<JsonNode> CommandAsync(HttpClient client, Guid camera, string state)
    {
        using var sent = await client.PostAsJsonAsync("api/v1/commands", new { target = new { deviceId = camera }, command = "ptz.home", arguments = new { }, clientCommandId = Guid.NewGuid().ToString("N") }, Ct);
        var accepted = JsonNode.Parse(await sent.Content.ReadAsStringAsync(Ct))!;
        sent.StatusCode.ShouldBe(HttpStatusCode.Accepted, accepted.ToJsonString());
        JsonNode? command = null;
        await ApiNodeFixture.PollAsync(async () =>
        {
            command = JsonNode.Parse(await client.GetStringAsync($"api/v1/commands/{accepted["id"]!.GetValue<Guid>()}", Ct));
            return command!["state"]!.GetValue<string>() is not ("requested" or "queued" or "dispatched");
        }, TestTimeouts.Default, "the command ends", Ct);
        command!["state"]!.GetValue<string>().ShouldBe(state, command.ToJsonString());
        return command;
    }

    private static object Grant(string permission) => new { permission, scope = new { everything = true } };

    private Task<(Guid Id, HttpClient Client)> UserAsync(HttpClient admin, params string[] permissions) => UserAsync(admin, [.. permissions.Select(Grant)]);

    private async Task<(Guid Id, HttpClient Client)> UserAsync(HttpClient admin, params object[] grants)
    {
        var login = "video-" + Guid.NewGuid().ToString("N")[..12];
        using var created = await admin.PostAsJsonAsync("api/v1/users", new { login, displayName = login, password = VideoNodeFixture.Password }, Ct);
        var id = JsonNode.Parse(await created.Content.ReadAsStringAsync(Ct))!["id"]!.GetValue<Guid>();
        using var put = await admin.PutVersionedAsync($"api/v1/users/{id}/grants", 0, new { grants }, Ct);
        put.IsSuccessStatusCode.ShouldBeTrue(await put.Content.ReadAsStringAsync(Ct));
        using var anonymous = node.Client();
        using var signed = await anonymous.PostAsJsonAsync("api/v1/auth/sign-in",
            new { login, password = VideoNodeFixture.Password, clientKind = "web", clientInstanceId = login }, Ct);
        return (id, node.Client(JsonNode.Parse(await signed.Content.ReadAsStringAsync(Ct))!["accessToken"]!.GetValue<string>()));
    }

    private async Task<JsonNode> TicketAsync(HttpClient client, int camera = 0)
    {
        var (status, body) = await VideoNodeFixture.PostAsync(client, $"api/v1/video/cameras/{node.Cameras[camera]}/live", Ct);
        status.ShouldBe(HttpStatusCode.OK, body.ToJsonString());
        return body;
    }

    private async Task<ClientWebSocket> ConnectAsync(JsonNode ticket)
    {
        var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{node.BaseAddress.Port}{ticket["wsUrl"]!.GetValue<string>()}"), Ct);
        return socket;
    }

    /// <summary>The error of a connection that the node refuses.</summary>
    private async Task<string> RefusedAsync(string ticket)
    {
        using var client = node.Client();
        using var request = new HttpRequestMessage(HttpMethod.Get, "video/v1/ws?ticket=" + ticket);
        request.Headers.Connection.Add("Upgrade");
        request.Headers.Upgrade.Add(new ProductHeaderValue("websocket"));
        request.Headers.Add("Sec-WebSocket-Version", "13");
        request.Headers.Add("Sec-WebSocket-Key", Convert.ToBase64String(new byte[16]));
        using var response = await client.SendAsync(request, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!["code"]!.GetValue<string>();
    }

    private static Task SendAsync(ClientWebSocket viewer, string type, string value) =>
        viewer.SendAsync(Encoding.UTF8.GetBytes(new JsonObject { ["type"] = type, ["value"] = value }.ToJsonString()), WebSocketMessageType.Text, true, Ct);

    /// <summary>Asks for the media through the connection and reads the start of the film and some pictures.</summary>
    private static async Task<int> PlayAsync(ClientWebSocket viewer)
    {
        await SendAsync(viewer, "mse", Codecs);
        var bytes = 0;
        for (var parts = 0; parts < 5;)
        {
            var (type, data) = await ReadAsync(viewer);
            if (type == WebSocketMessageType.Text)
            {
                JsonNode.Parse(data)!["type"]!.GetValue<string>().ShouldBe("mse", Encoding.UTF8.GetString(data));
                continue;
            }

            if (parts++ == 0)
            {
                Encoding.ASCII.GetString(data, 4, 4).ShouldBe("ftyp");
            }

            bytes += data.Length;
        }

        return bytes;
    }

    private static async Task<(WebSocketMessageType Type, byte[] Data)> ReadAsync(ClientWebSocket viewer)
    {
        using var late = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        late.CancelAfter(TestTimeouts.Default);
        using var message = new MemoryStream();
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var part = await viewer.ReceiveAsync(buffer, late.Token);
            message.Write(buffer, 0, part.Count);
            if (part.EndOfMessage)
            {
                return (part.MessageType, message.ToArray());
            }
        }
    }

    /// <summary>Reads until the node ends the stream; why it did.</summary>
    private static async Task<string?> EndAsync(ClientWebSocket viewer)
    {
        while ((await ReadAsync(viewer)).Type != WebSocketMessageType.Close)
        {
        }

        return viewer.CloseStatusDescription;
    }

    /// <summary>What go2rtc says about its streams, over its own socket and with its own password.</summary>
    private async Task<JsonNode?[]> StreamsAsync()
    {
        var api = JsonNode.Parse(await File.ReadAllTextAsync(ConfigurationFile, Ct))!["api"]!;
        using var handler = new SocketsHttpHandler
        {
            ConnectCallback = async (_, ct) =>
            {
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(api["unix_listen"]!.GetValue<string>()), ct);
                return new NetworkStream(socket, ownsSocket: true);
            },
        };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://gateway/") };
        (await http.GetAsync("api/streams", Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes("watchpoint:" + api["password"]!.GetValue<string>())));
        return [.. JsonNode.Parse(await http.GetStringAsync("api/streams", Ct))!.AsObject().Select(s => s.Value)];
    }

    /// <summary>The numbers of everybody go2rtc sends to.</summary>
    private async Task<List<long>> ConsumersAsync() =>
        [.. (await StreamsAsync()).SelectMany(s => s!["consumers"] as JsonArray ?? []).Select(c => c!["id"]!.GetValue<long>())];

    /// <summary>How much the media port says over TCP to somebody who only talks to it.</summary>
    private static async Task<int> TcpSaysAsync(int port)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IcePeer.Address, port, Ct);
        var stream = client.GetStream();
        await stream.WriteAsync("GET /api/streams HTTP/1.1\r\nHost: x\r\n\r\n"u8.ToArray(), Ct);
        using var late = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        late.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            return await stream.ReadAsync(new byte[1024], late.Token);
        }
        catch (Exception ex) when (ex is IOException || (ex is OperationCanceledException && !Ct.IsCancellationRequested))
        {
            return 0;
        }
    }
}
