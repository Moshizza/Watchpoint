using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Shouldly;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Testing;
using Watchpoint.Integration.Testing.Fakes;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Values;
using Watchpoint.Testing.Net;

namespace Watchpoint.Integration.Ping.Tests;

/// <summary>
/// The ping connector's vendor: a loopback listener answering TCP connects and minimal HTTP/1.1 requests. It can be stopped
/// (connection refused), slowed or made to fail (HTTP 500). ICMP uses 127.0.0.1 (up) and 192.0.2.1 (TEST-NET-1, down).
/// </summary>
public sealed class PingTargetSimulator : IVendorSimulator
{
    private readonly Lock _lock = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _accepting;
    private long _requests;
    private long _connects;
    private long _http;

    public int Port { get; } = TestPorts.Free();

    public TimeSpan Delay { get; set; }

    public bool Failing { get; set; }

    public string Body { get; set; } = "status: healthy";

    public ValueTask StartAsync(CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (_listener is not null)
            {
                return ValueTask.CompletedTask;
            }

            _listener = new TcpListener(IPAddress.Loopback, Port);
            _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _listener.Start();
            _cts = new CancellationTokenSource();
            _accepting = AcceptAsync(_listener, _cts.Token);
        }

        return ValueTask.CompletedTask;
    }

    public async ValueTask StopAsync(CancellationToken ct = default)
    {
        Task? accepting;
        lock (_lock)
        {
            if (_listener is null)
            {
                return;
            }

            _cts!.Cancel();
            _listener.Stop();
            _listener = null;
            accepting = _accepting;
        }

        try
        {
            await accepting!;
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }

        _cts!.Dispose();
    }

    public ValueTask DropConnectionAsync(CancellationToken ct = default) => StopAsync(ct);

    public ValueTask RestoreConnectionAsync(CancellationToken ct = default) => StartAsync(ct);

    public ValueTask InjectStateChangeAsync(string nativeId, string propertyPath, object? value, CancellationToken ct = default)
    {
        Failing = Equals(value, "down");
        return ValueTask.CompletedTask;
    }

    public ValueTask InjectEventAsync(string nativeId, string eventPath, IReadOnlyDictionary<string, object?>? payload = null, CancellationToken ct = default) =>
        ValueTask.CompletedTask;

    public void FailNextCommand(string? failureCategory = null, string? messageKey = null, IReadOnlyDictionary<string, object?>? messageArgs = null) => Failing = true;

    public void DelayNextCommand(TimeSpan delay) => Delay = delay;

    public ValueTask RenameDeviceAsync(string nativeId, string newDisplayName, CancellationToken ct = default) => ValueTask.CompletedTask;

    /// <summary>The TCP checks: connected and closed without a word.</summary>
    public long Connects => Interlocked.Read(ref _connects);

    /// <summary>The HTTP checks.</summary>
    public long HttpRequests => Interlocked.Read(ref _http);

    public long GetRequestCount() => Interlocked.Read(ref _requests);

    public void ResetRequestCount() => Interlocked.Exchange(ref _requests, 0);

    public async ValueTask DisposeAsync() => await StopAsync();

    private async Task AcceptAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var client = await listener.AcceptTcpClientAsync(ct);
            Interlocked.Increment(ref _requests);
            _ = ServeAsync(client, ct);
        }
    }

    private async Task ServeAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                var buffer = new byte[4096];
                var request = new StringBuilder();
                while (!request.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                {
                    var read = await stream.ReadAsync(buffer, ct);
                    if (read == 0)
                    {
                        Interlocked.Increment(ref _connects);
                        return; // A TCP check: connected and closed.
                    }

                    request.Append(Encoding.ASCII.GetString(buffer, 0, read));
                }

                Interlocked.Increment(ref _http);
                if (Delay > TimeSpan.Zero)
                {
                    await Task.Delay(Delay, TimeProvider.System, ct);
                }

                var status = Failing ? "500 Internal Server Error" : "200 OK";
                var body = Encoding.UTF8.GetBytes(Body);
                var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: text/plain\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(head, ct);
                await stream.WriteAsync(body, ct);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }
    }
}

public sealed class PingConformanceTests : ConnectorConformanceTests<PingConnector>
{
    protected override IVendorSimulator CreateSimulator() => new PingTargetSimulator();

    /// <summary>Whether this host can send ICMP (unprivileged socket, raw socket or the ping utility); the ICMP target is left out where it cannot.</summary>
    private static readonly Lazy<bool> _icmp = new(() =>
    {
        try
        {
            using var ping = new System.Net.NetworkInformation.Ping();
            return ping.Send(IPAddress.Loopback, 1000).Status == System.Net.NetworkInformation.IPStatus.Success;
        }
        catch (Exception ex) when (ex is System.Net.NetworkInformation.PingException or PlatformNotSupportedException)
        {
            return false;
        }
    });

    protected override JsonElement CreateSettings(IVendorSimulator sim)
    {
        var port = ((PingTargetSimulator)sim).Port;
        var icmp = _icmp.Value;
        return JsonSerializer.SerializeToElement(new
        {
            defaults = new { interval = "PT5S", timeout = "PT1S", samples = 1, downAfter = 1, upAfter = 1 },
            targets = new object?[]
            {
                icmp ? new { id = "loopback", name = "Loopback", address = "127.0.0.1" } : null,
                new { id = "svc", name = "Service", kind = "tcp", address = "127.0.0.1", port, parent = icmp ? "loopback" : null },
                new { id = "web", name = "Web <&> \"quoted\" é ü 中", kind = "http", address = $"http://127.0.0.1:{port}/health", http = new { allowHttp = true, contentMatch = "healthy" } },
            }.Where(t => t is not null),
        });
    }

    protected override PolledDevices Polling(IVendorSimulator sim) => new(Target("svc", "net.tcp-service"), Target("web", "net.http-service"), TimeSpan.FromSeconds(5),
        d => d.Key.NativeId == "svc" ? ((PingTargetSimulator)sim).Connects : ((PingTargetSimulator)sim).HttpRequests);

    private static DeviceHandle Target(string id, string type) => new(new DeviceKey(PingConnector.ServerNativeId, id), type, "1.0.0", new Dictionary<string, WpValue>(), []);

    protected override JsonElement CreateInvalidSettings(IVendorSimulator sim) =>
        JsonSerializer.SerializeToElement(new { targets = new object[] { new { id = "a", address = "10.0.0.1" }, new { id = "a", address = "10.0.0.2" } } });

    protected override IReadOnlyDictionary<string, string> CreateSecrets(IVendorSimulator sim) =>
        new Dictionary<string, string> { [Checks.HttpCheck.SecretField] = "conformance-header-secret-0451" };

    protected override ConformanceOptions Options => new()
    {
        SupportsCredentials = false,
        SupportsTls = false,
        SupportsEventCatchUp = false,
        SupportsCommands = false,
        SupportsBatchCommands = false,
        SupportsPaging = false,
        DeclaredLatency = TimeSpan.FromSeconds(5),
        TestTimeout = TimeSpan.FromSeconds(10),
        StartTimeout = TimeSpan.FromSeconds(5),
        StopTimeout = TimeSpan.FromSeconds(5),
    };

    /// <summary>Spec C-PING §7: unreachable targets are warnings, not failures, so a wizard does not block on an offline device.</summary>
    public override async Task INT_C_003_TestAsync_unreachable_when_simulator_stopped()
    {
        await using var sim = CreateSimulator();
        await sim.StopAsync();
        await using var connector = CreateConnector();
        using var context = new TestConnectorContext(CreateSettings(sim), TestTime.CreateProvider(), CreateSecrets(sim));
        await connector.InitializeAsync(context, CancellationToken.None);

        var result = await connector.TestAsync(CancellationToken.None);

        result.Success.ShouldBeTrue();
        result.Identity!.Extra["target.svc"].ShouldBe("warning: unreachable (refused)");
        result.Identity.Extra["target.web"].ShouldBe("warning: unreachable (refused)");
    }

    public override Task INT_C_011_Renaming_device_keeps_native_id_unchanged()
    {
        Xunit.Assert.Skip("Targets are named in the connection settings; there is no vendor-side rename");
        return Task.CompletedTask;
    }
}
