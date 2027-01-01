using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Shouldly;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Cameras.Tests.Support;
using Watchpoint.Integration.Sdk.Net;
using Watchpoint.Integration.Testing;
using Watchpoint.Integration.Testing.Fakes;
using Watchpoint.Kernel.Security;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Values;
using Xunit;

namespace Watchpoint.Integration.Cameras.Tests;

/// <summary>The vendor: two cameras, <c>gate</c> and <c>yard</c>, and the RTSP server of their streams.</summary>
internal sealed class CameraSimulator : IVendorSimulator
{
    private int _before;

    public CameraSimulator()
    {
        (Gate, Yard) = (Camera(), Camera());

        OnvifTestDevice Camera()
        {
            // Digest, since the clock of the suite jumps: a token is good for some seconds only.
            var camera = OnvifTestDevice.Start(TimeProvider.System);
            (camera.Auth, camera.StreamUri) = (DeviceAuth.Digest, $"rtsp://192.168.77.10:{Rtsp.Port}/{{0}}");
            return camera;
        }
    }

    public RtspTestServer Rtsp { get; } = new();

    public OnvifTestDevice Gate { get; }

    public OnvifTestDevice Yard { get; }

    public ValueTask StartAsync(CancellationToken ct = default) => Down(false);

    public ValueTask StopAsync(CancellationToken ct = default) => Down(true);

    public ValueTask DropConnectionAsync(CancellationToken ct = default) => Down(true);

    public ValueTask RestoreConnectionAsync(CancellationToken ct = default) => Down(false);

    public ValueTask InjectStateChangeAsync(string nativeId, string propertyPath, object? value, CancellationToken ct = default)
    {
        if (propertyPath == "video.streaming")
        {
            Rtsp.Instead = Equals(value, "failed") ? "RTSP/1.0 404 Not Found\r\nCSeq: 1\r\n\r\n"u8.ToArray() : null;
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask InjectEventAsync(string nativeId, string eventPath, IReadOnlyDictionary<string, object?>? payload = null, CancellationToken ct = default) =>
        ValueTask.CompletedTask;

    public void FailNextCommand(string? failureCategory = null, string? messageKey = null, IReadOnlyDictionary<string, object?>? messageArgs = null)
    {
    }

    public void DelayNextCommand(TimeSpan delay)
    {
    }

    public ValueTask RenameDeviceAsync(string nativeId, string newDisplayName, CancellationToken ct = default) => ValueTask.CompletedTask;

    public long GetRequestCount() => Requests - _before;

    public void ResetRequestCount() => _before = Requests;

    public async ValueTask DisposeAsync()
    {
        await Gate.DisposeAsync();
        await Yard.DisposeAsync();
        await Rtsp.DisposeAsync();
    }

    private int Requests => Gate.Requests.Count + Yard.Requests.Count;

    private ValueTask Down(bool down)
    {
        (Gate.Down, Yard.Down) = (down, down);
        return ValueTask.CompletedTask;
    }
}

public sealed class CamerasConformanceTests : ConnectorConformanceTests<CamerasConnector>
{
    protected override (string Device, string Property, object NewValue)? RefreshedChange => ("gate", "video.streaming", "failed");

    /// <summary>The first round has asked what the camera can do before the suite wants to know it.</summary>
    protected override (DeviceHandle Camera, Func<object> Look)? MovingCamera(CamerasConnector connector, IVendorSimulator sim)
    {
        var (gate, ptz) = (connector.Cameras["gate"], ((CameraSimulator)sim).Gate.Ptz);
        SpinWait.SpinUntil(() => gate.State is not null, TimeSpan.FromSeconds(5)).ShouldBeTrue();
        ptz.Clock = connector.Time;
        return (new DeviceHandle(gate.Key, "video.camera", "1.0.0", new Dictionary<string, WpValue>(), []), () => ptz.Pan);
    }

    protected override IVendorSimulator CreateSimulator() => new CameraSimulator();

    protected override JsonElement CreateSettings(IVendorSimulator sim) => Settings(("gate", ((CameraSimulator)sim).Gate));

    protected override PolledDevices Polling(IVendorSimulator sim)
    {
        var (gate, yard) = (((CameraSimulator)sim).Gate, ((CameraSimulator)sim).Yard);
        return new PolledDevices(Device("yard"), Device("gate"), TimeSpan.FromSeconds(10),
            d => d.Key.NativeId == "yard" ? yard.Requests.Count : gate.Count("GetSystemDateAndTime"), Settings(("yard", yard), ("gate", gate)));

        static DeviceHandle Device(string id) => new(new DeviceKey(CamerasConnector.ServerNativeId, id), "video.camera", "1.0.0", new Dictionary<string, WpValue>(), []);
    }

    /// <summary>The clock of the suite jumps by whole intervals: a request has time for three of them.</summary>
    private static JsonElement Settings(params (string Id, OnvifTestDevice Device)[] cameras) => JsonSerializer.SerializeToElement(new
    {
        allowInsecureHttp = true,
        healthInterval = "PT10S",
        requestTimeout = "PT30S",
        cameras = cameras.Select(c => CameraHarness.Onvif(c.Id, c.Device)),
    });

    protected override JsonElement CreateInvalidSettings(IVendorSimulator sim) =>
        JsonSerializer.SerializeToElement(new { cameras = new[] { new { id = "gate", address = "camera", https = false } } });

    protected override IReadOnlyDictionary<string, string> CreateSecrets(IVendorSimulator sim) =>
        new Dictionary<string, string> { ["user:default"] = OnvifTestDevice.User, ["password:default"] = OnvifTestDevice.Password };

    protected override IReadOnlyDictionary<string, string> CreateWrongSecrets(IVendorSimulator sim) =>
        new Dictionary<string, string> { ["user:default"] = OnvifTestDevice.User, ["password:default"] = "wrong-9999" };

    protected override ConformanceOptions Options => new()
    {
        SupportsCredentials = true,
        SupportsTls = true,
        SupportsEventCatchUp = false,
        SupportsCommands = false,
        SupportsBatchCommands = false,
        SupportsPaging = false,
        DeclaredLatency = TimeSpan.FromSeconds(10),
        TestTimeout = TimeSpan.FromSeconds(10),
        StartTimeout = TimeSpan.FromSeconds(5),
        StopTimeout = TimeSpan.FromSeconds(5),
    };

    public override async Task INT_C_029_Untrusted_tls_certificate_fails_with_tls_error()
    {
        var result = await TestWithTlsAsync(pin: null);

        (result.Success, result.Failure, result.Message!.Key).ShouldBe((false, FailureCategory.TlsError, "messages.problem.certificateNotTrusted"));
    }

    public override async Task INT_C_030_Correct_tls_pin_connects() =>
        (await TestWithTlsAsync(pin: c => Convert.ToHexString(ServerCertificate.PublicKeySha256(c)))).Success.ShouldBeTrue();

    private async Task<ConnectionTestResult> TestWithTlsAsync(Func<X509Certificate2, string>? pin)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var sim = new CameraSimulator();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var own = new CertificateRequest("CN=camera", key, HashAlgorithmName.SHA256).CreateSelfSigned(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddYears(200));
        using var certificate = X509CertificateLoader.LoadPkcs12(own.Export(X509ContentType.Pkcs12), null);
        await using var camera = await OnvifTestDevice.StartAsync(TimeProvider.System, certificate: certificate);
        camera.StreamUri = sim.Gate.StreamUri;
        var settings = JsonSerializer.SerializeToElement(new { cameras = new[] { new { id = "gate", deviceServiceUrl = camera.Address, pinSha256 = pin?.Invoke(certificate) } } });
        using var context = new TestConnectorContext(settings, TestTime.CreateProvider(), CreateSecrets(sim)) { Http = SecureHttp.Instance };
        await using var connector = CreateConnector();
        (await connector.InitializeAsync(context, ct)).IsSuccess.ShouldBeTrue();
        return await connector.TestAsync(ct);
    }
}
