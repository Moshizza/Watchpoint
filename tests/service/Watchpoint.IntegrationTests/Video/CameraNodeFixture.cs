using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Shouldly;
using Watchpoint.Integration.Abstractions.Features.Video;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Cameras.Tests.Support;
using Watchpoint.Integration.Simulator;
using Watchpoint.Integration.Testing.Fakes;
using Watchpoint.IntegrationTests.Api;
using Watchpoint.IntegrationTests.Host;
using Watchpoint.Integrations.Testing;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Values;
using Watchpoint.Testing.Async;
using Watchpoint.Testing.Containers;
using Watchpoint.Testing.Net;

namespace Watchpoint.IntegrationTests.Video;

/// <summary>
/// A node with the real go2rtc and one camera with ONVIF (RTSP-I-001, RTSP-I-002). The camera is the one of the connector's tests; its streams come from
/// MediaMTX, which asks for the password of the camera. MediaMTX only passes on: the pictures are made by a simulator and turned into RTSP by another go2rtc.
/// </summary>
public sealed class CameraNodeFixture(PostgresContainerFixture postgres) : ApiNodeFixture(postgres)
{
    /// <summary>Signs of an address among them: the password is never written into one without being escaped.</summary>
    internal const string Password = "p@ss#w0rd&1+(x)";

    private const int RtspPort = 8554;
    private readonly SimulatorConnector _simulator = new();
    private readonly string _folder = Directory.CreateTempSubdirectory("watchpoint-camera-").FullName;
    private TestConnectorContext? _context;
    private Timer? _clock;
    private Process? _encoder;
    private IContainer? _rtsp;

    internal OnvifTestDevice Device { get; private set; } = null!;

    /// <summary>The camera in the node.</summary>
    internal Guid Camera { get; private set; }

    /// <summary>The connection of the camera.</summary>
    internal Guid Connection { get; private set; }

    protected override void Configure(Dictionary<string, JsonNode> sections)
    {
        using var key = new TestKey("dev-cameras");
        key.WriteDevelopmentKey(Path.Combine(DataDirectory, "integrations", "dev-keys"));
        CamerasPackage.Stage(RepositoryRoot(), Path.Combine(DataDirectory, "builtin", "cameras"), key);
        sections["Video"] = new JsonObject { ["WebRtcPort"] = TestPorts.Free() };
        ((JsonObject)sections["Identity"])["SignInRatePerLogin"] = 1000;
    }

    private protected override async Task<HostProcess> StartHostAsync(Dictionary<string, JsonNode> sections, string data, CancellationToken ct)
    {
        await Task.WhenAll(Go2rtcBinary.InstallAsync(Path.Combine(data, "bin"), ct), StartCameraAsync(ct));
        return await base.StartHostAsync(sections, data, ct);
    }

    protected override async Task AfterReadyAsync(HttpClient admin, CancellationToken ct)
    {
        var location = JsonNode.Parse(await admin.GetStringAsync("api/v1/connections", ct))!["items"]![0]!["locationId"]!.GetValue<Guid>();
        using var created = await admin.PostAsJsonAsync("api/v1/connections", new
        {
            name = "Cameras",
            packageId = CamerasPackage.Id,
            serverType = "cameras.server",
            settings = new { allowInsecureHttp = true, healthInterval = "PT10S", cameras = new[] { new { id = "gate", name = "Gate", deviceServiceUrl = Device.Address, events = true } } },
            secrets = new Dictionary<string, string> { ["user:default"] = OnvifTestDevice.User, ["password:default"] = Password },
            locationId = location,
            autoImport = true,
            startNow = true,
        }, ct);
        var answer = await created.Content.ReadAsStringAsync(ct);
        created.IsSuccessStatusCode.ShouldBeTrue(answer);
        Connection = JsonNode.Parse(answer)!["id"]!.GetValue<Guid>();
        JsonNode? camera = null;
        try
        {
            await PollAsync(async () => (camera = JsonNode.Parse(await admin.GetStringAsync("api/v1/devices?types=video.camera&limit=200", ct))!["items"]!.AsArray()
                .SingleOrDefault(d => d!["nativeId"]!.GetValue<string>() == "gate")) is not null, TestTimeouts.Container * 3, "the camera is imported", ct);
        }
        catch (Watchpoint.Testing.TestAssertionException ex)
        {
            throw new Watchpoint.Testing.TestAssertionException($"{ex.Message} {await admin.GetStringAsync($"api/v1/connections/{Connection}", ct)} {Host.StoppedDescription()}", ex);
        }

        Camera = camera!["id"]!.GetValue<Guid>();
        await PollAsync(async () => (await VideoNodeFixture.GatewayAsync(admin, ct))?["up"]?.GetValue<bool>() == true, TestTimeouts.Container, "the gateway answers", ct);
        await PollAsync(async () => JsonNode.Parse(await admin.GetStringAsync($"api/v1/video/cameras/{Camera}/capabilities", ct))!["subStream"]!.GetValue<bool>(),
            TestTimeouts.Container, "the camera has said what it can do", ct);
        await PollAsync(async () => (await admin.GetStringAsync($"api/v1/devices/{Camera}", ct)).Contains("SN-1", StringComparison.Ordinal),
            TestTimeouts.Container, "what the camera says of itself is with the device (§5.1)", ct);
    }

    private async Task StartCameraAsync(CancellationToken ct)
    {
        // The simulator makes the pictures: H.264 over HTTP.
        _context = new TestConnectorContext(JsonSerializer.SerializeToElement(new { profile = "office", cameras = 1 }), TestTime.CreateProvider());
        var time = _context.FakeTime;
        _clock = new Timer(_ => time.Advance(TimeSpan.FromMilliseconds(40)), null, TimeSpan.Zero, TimeSpan.FromMilliseconds(40));
        (await _simulator.InitializeAsync(_context, ct)).IsSuccess.ShouldBeTrue();
        await _simulator.StartAsync(ct);
        var camera = (await _simulator.DescribeAsync(ct)).Devices.First(d => d.TypeId == "video.camera");
        var handle = new DeviceHandle(new DeviceKey(camera.ServerNativeId, camera.NativeId), camera.TypeId, camera.TypeVersion, new Dictionary<string, WpValue>(), []);
        async Task<string> SourceAsync(StreamProfile profile)
        {
            var source = (await _simulator.GetLiveSourceAsync(handle, profile, ct)).Value;
            return new UriBuilder(source.Url) { UserName = source.Credentials!.User, Password = source.Credentials.Password }.Uri.AbsoluteUri;
        }

        // go2rtc makes RTSP of them. It is not on this machine only, since the container asks it; it wants a password of its own.
        var (port, inner) = (TestPorts.Free(), Guid.NewGuid().ToString("N"));
        await Go2rtcBinary.InstallAsync(_folder, ct);
        await File.WriteAllTextAsync(Path.Combine(_folder, "go2rtc.yaml"), new JsonObject
        {
            ["api"] = new JsonObject { ["listen"] = "" },
            ["webrtc"] = new JsonObject { ["listen"] = "" },
            ["rtsp"] = new JsonObject { ["listen"] = $":{port}", ["username"] = "relay", ["password"] = inner },
            ["streams"] = new JsonObject { ["main"] = await SourceAsync(StreamProfile.Main), ["sub"] = await SourceAsync(StreamProfile.Sub) },
        }.ToJsonString(), ct);
        _encoder = Process.Start(new ProcessStartInfo(Path.Combine(_folder, "go2rtc"), ["-config", Path.Combine(_folder, "go2rtc.yaml")]) { RedirectStandardOutput = true });
        _encoder!.OutputDataReceived += (_, _) => { };
        _encoder.BeginOutputReadLine();

        JsonObject Path_(string name) => new()
        {
            ["source"] = $"rtsp://relay:{inner}@host.docker.internal:{port}/{name}", ["rtspTransport"] = "tcp", ["sourceOnDemand"] = true,
        };
        var config = Path.Combine(_folder, "mediamtx.yml");
        await File.WriteAllTextAsync(config, new JsonObject
        {
            ["rtspTransports"] = new JsonArray("tcp"),
            ["rtspAuthMethods"] = new JsonArray("digest"),
            ["rtmp"] = false, ["hls"] = false, ["webrtc"] = false, ["srt"] = false, ["moq"] = false,
            ["authInternalUsers"] = new JsonArray(new JsonObject
            {
                ["user"] = OnvifTestDevice.User, ["pass"] = Password, ["permissions"] = new JsonArray(new JsonObject { ["action"] = "read" }),
            }),
            ["paths"] = new JsonObject { ["p-main"] = Path_("main"), ["p-sub"] = Path_("sub") },
        }.ToJsonString(), ct);
        _rtsp = new ContainerBuilder(ContainerImages.MediaMtx)
            .WithPortBinding(RtspPort, true)
            .WithExtraHost("host.docker.internal", "host-gateway")
            .WithBindMount(config, "/mediamtx.yml", AccessMode.ReadOnly)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("RTSP. started"))
            .Build();
        await _rtsp.StartAsync(ct);

        Device = await OnvifTestDevice.StartAsync(TimeProvider.System);
        Device.KnowsEvents = true;
        (Device.Secret, Device.StreamUri) = (Password, $"rtsp://192.168.77.10:{_rtsp.GetMappedPublicPort(RtspPort)}/{{0}}");
    }

    protected override async ValueTask DisposeExtrasAsync()
    {
        if (Device is not null)
        {
            await Device.DisposeAsync();
        }

        if (_rtsp is not null)
        {
            await _rtsp.DisposeAsync();
        }

        if (_encoder is not null)
        {
            _encoder.Kill();
            await _encoder.WaitForExitAsync();
            _encoder.Dispose();
        }

        if (_clock is not null)
        {
            await _clock.DisposeAsync();
        }

        await _simulator.DisposeAsync();
        _context?.Dispose();
        Directory.Delete(_folder, recursive: true);
    }
}
