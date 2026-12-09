using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Watchpoint.Integration.Abstractions.Model;
using Watchpoint.Integration.Testing.Fakes;
using Watchpoint.Kernel.Testing;

namespace Watchpoint.Integration.Snmp.Tests.Support;

/// <summary>
/// A connector on a clock that follows real time (request timeouts elapse), with a real UDP trap socket on the host whose datagrams
/// reach the connector's trap registration and whose replies (inform acknowledgements, v3 reports) go back to the sender.
/// </summary>
internal sealed class LiveSnmp : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly UdpClient _traps = new(new IPEndPoint(IPAddress.Any, 0));
    private readonly Task _clock;
    private readonly Task _receiving;

    private LiveSnmp(TestConnectorContext context, FakeTimeProvider time)
    {
        Context = context;
        _clock = Task.Run(() => FollowRealTimeAsync(time, _stop.Token));
        _receiving = Task.Run(() => ReceiveAsync(_stop.Token));
    }

    public SnmpConnector Connector { get; } = new();

    public TestConnectorContext Context { get; }

    /// <summary>Gets the host UDP port traps are sent to.</summary>
    public int TrapPort => ((IPEndPoint)_traps.Client.LocalEndPoint!).Port;

    public static async Task<LiveSnmp> StartAsync(object settings, IReadOnlyDictionary<string, string> secrets, int gate = 16)
    {
        var time = TestTime.CreateProvider(DateTimeOffset.UtcNow);
        var context = new TestConnectorContext(JsonSerializer.SerializeToElement(settings), time, secrets) { Gate = new TestRequestGate(gate) };
        var live = new LiveSnmp(context, time);
        var result = await live.Connector.InitializeAsync(context, CancellationToken.None);
        if (!result.IsSuccess)
        {
            await live.DisposeAsync();
            throw new InvalidOperationException(result.Error.ToString());
        }

        await live.Connector.StartAsync(CancellationToken.None);
        await SnmpHarness.Eventually(() => ((TestInboundEndpoints)context.Inbound).Udp.Count > 0 || !live.Connector.Settings.Traps.Enabled);
        return live;
    }

    public ValueTask RefreshAsync(CancellationToken ct) => Connector.RefreshAsync(RefreshScope.All, ct);

    public async ValueTask DisposeAsync()
    {
        await Connector.StopAsync(CancellationToken.None);
        await Connector.DisposeAsync();
        await _stop.CancelAsync();
        _traps.Dispose();
        await Task.WhenAll(_clock, _receiving).ContinueWith(_ => { }, TaskScheduler.Default);
        Context.Dispose();
        _stop.Dispose();
    }

    private static async Task FollowRealTimeAsync(FakeTimeProvider time, CancellationToken ct)
    {
        var last = TimeProvider.System.GetTimestamp();
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, ct);
            var now = TimeProvider.System.GetTimestamp();
            time.Advance(TimeProvider.System.GetElapsedTime(last, now));
            last = now;
        }
    }

    private async Task ReceiveAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var received = await _traps.ReceiveAsync(ct);
            var remote = received.RemoteEndPoint;
            await ((TestInboundEndpoints)Context.Inbound).DeliverUdpAsync(received.Buffer, remote,
                async (reply, token) => await _traps.SendAsync(reply, remote, token), ct);
        }
    }
}
