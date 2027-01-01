using System.Text.Json;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Sdk.Net;
using Watchpoint.Integration.Testing.Fakes;
using Watchpoint.Integration.Testing.Logging;
using Watchpoint.Kernel.Testing;
using Watchpoint.Testing.Async;
using Xunit;

namespace Watchpoint.Integration.Cameras.Tests.Support;

/// <summary>A connector with one ONVIF camera <c>gate</c>, its stream on an RTSP server, and the clock of the test.</summary>
internal sealed class CameraHarness : IAsyncDisposable
{
    public const string GateId = "gate";

    private CameraHarness(TestConnectorContext context, TestLogCollector logs, OnvifTestDevice device, RtspTestServer rtsp) =>
        (Context, Logs, Device, Rtsp, Connector) = (context, logs, device, rtsp, null!);

    public CamerasConnector Connector { get; private set; }

    public TestConnectorContext Context { get; }

    public TestLogCollector Logs { get; }

    public OnvifTestDevice Device { get; }

    public RtspTestServer Rtsp { get; }

    public CameraSession Gate => Connector.Cameras[GateId];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <param name="cameras">More cameras, or others instead of <c>gate</c> when one has its id.</param>
    /// <param name="user">The user in the secrets.</param>
    /// <param name="password">The password in the secrets.</param>
    /// <param name="requests">The places of the gate.</param>
    /// <param name="timeout">The time limit of a request: a long one where the test lets time pass while requests run.</param>
    public static async Task<CameraHarness> CreateAsync(Func<CameraHarness, object[]>? cameras = null, string user = OnvifTestDevice.User, string password = OnvifTestDevice.Password,
        int requests = 4, string timeout = "PT5S")
    {
        var (time, logs, rtsp) = (TestTime.CreateProvider(), new TestLogCollector(), new RtspTestServer());
        var device = await OnvifTestDevice.StartAsync(time);
        device.StreamUri = $"rtsp://192.168.77.10:{rtsp.Port}/{{0}}";
        var context = new TestConnectorContext(default, time, new Dictionary<string, string> { ["user:default"] = user, ["password:default"] = password }, new TestLoggerFactory(logs))
        {
            Http = SecureHttp.Instance,
            Gate = new TestRequestGate(requests),
        };
        var harness = new CameraHarness(context, logs, device, rtsp);
        context.Settings = JsonSerializer.SerializeToElement(new { allowInsecureHttp = true, requestTimeout = timeout, cameras = cameras?.Invoke(harness) ?? [Onvif(GateId, device)] });
        await harness.RestartAsync();
        return harness;
    }

    public static object Onvif(string id, OnvifTestDevice device) => new { id, name = "Camera " + id, deviceServiceUrl = device.Address };

    /// <summary>Another connector with the same store, as after a restart of the node.</summary>
    public async Task RestartAsync()
    {
        if (Connector is not null)
        {
            await Connector.DisposeAsync();
        }

        Connector = new CamerasConnector();
        var result = await Connector.InitializeAsync(Context, Ct);
        if (!result.IsSuccess)
        {
            throw new InvalidOperationException(result.Error.ToString());
        }
    }

    /// <summary>One round of the supervision, without the connection running.</summary>
    public async Task<CameraState?> RoundAsync(string id = GateId, TimeSpan after = default)
    {
        Context.FakeTime.Advance(after);
        await Connector.Cameras[id].RoundAsync(CommandPriority.Background, lookAtStream: false, report: true, Ct);
        return Connector.Cameras[id].State;
    }

    public RecordedDeviceHealth? Health(string id = GateId) => Context.Sink.DeviceHealths.LastOrDefault(h => h.Device.NativeId == id);

    public static Task UntilAsync(Func<bool> condition, string because) => Eventually.UntilAsync(condition, because: because, ct: Ct);

    public async ValueTask DisposeAsync()
    {
        await Connector.DisposeAsync();
        await Device.DisposeAsync();
        await Rtsp.DisposeAsync();
        Context.Dispose();
    }
}
