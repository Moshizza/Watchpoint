using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Shouldly;
using Watchpoint.Integration.Abstractions.Context;
using Watchpoint.Integration.Testing.Fakes;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Integrations.Hosting.Tests.Harness;
using Xunit;

namespace Watchpoint.Integrations.Hosting.Tests;

/// <summary>Inbound endpoints of connectors running in an isolated host (IHO §5.3).</summary>
public sealed class InboundForwardingTests
{
    private static readonly InboundAuth _anySource = new InboundAuth.SourceAddress(["0.0.0.0/0"]);

    [Fact]
    public async Task IHO_U_012_Inbound_HTTP_is_forwarded_to_the_host_and_replied_and_a_late_reply_is_a_504()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeConnector();
        var options = new HostingOptions { ReadyTimeout = TimeSpan.FromSeconds(10), ShutdownGrace = TimeSpan.FromSeconds(2), InboundTimeout = TimeSpan.FromMilliseconds(500) };
        await using var harness = await HostHarness.StartAsync(_ => probe, options);
        await using var connector = harness.Connector();
        using var node = HostHarness.Context();
        (await connector.InitializeAsync(node, ct)).IsSuccess.ShouldBeTrue();
        var endpoints = (TestInboundEndpoints)node.Inbound;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        InboundRequest? seen = null;

        // The host registers through the node, which serves the route.
        var hook = await probe.Context!.Inbound.RegisterHttpAsync("/hooks/alarm/", _anySource, (request, _) =>
        {
            seen = request;
            return ValueTask.FromResult(new InboundResponse(201, Encoding.UTF8.GetBytes("got " + Encoding.UTF8.GetString(request.Body.Span)), "text/plain"));
        }, ct);
        hook.Address.ShouldBe("http://localhost/inbound/hooks/alarm");
        endpoints.Http.Keys.ShouldBe(["hooks/alarm"]);
        await Should.ThrowAsync<InvalidOperationException>(async () => await probe.Context.Inbound.RegisterHttpAsync("hooks/alarm", _anySource, (_, _) => ValueTask.FromResult(InboundResponse.Ok), ct));
        await using var slow = await probe.Context.Inbound.RegisterHttpAsync("slow", _anySource, async (_, token) =>
        {
            await release.Task.WaitAsync(token);
            return InboundResponse.Ok;
        }, ct);
        await using var failing = await probe.Context.Inbound.RegisterHttpAsync("failing", _anySource, (_, _) => throw new InvalidOperationException("boom"), ct);

        // A call the node accepted reaches the host's handler with its request, and the handler's answer comes back.
        var headers = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase) { ["X-Event"] = ["raised", "again"] };
        var response = await endpoints.DeliverHttpAsync(new InboundRequest("POST", "hooks/alarm", "?site=7", headers, "fire"u8.ToArray(), IPAddress.Parse("10.1.2.3")), ct);
        response.StatusCode.ShouldBe(201);
        Encoding.UTF8.GetString(response.Body.Span).ShouldBe("got fire");
        response.ContentType.ShouldBe("text/plain");
        seen.ShouldNotBeNull();
        seen.Method.ShouldBe("POST");
        seen.Query.ShouldBe("?site=7");
        seen.Headers["x-event"].ShouldBe(["raised", "again"]);
        seen.RemoteAddress.ShouldBe(IPAddress.Parse("10.1.2.3"));

        // A handler that fails is a 500; one that does not answer in time is a 504 (30 s in production).
        (await endpoints.DeliverHttpAsync(Request("failing"), ct)).StatusCode.ShouldBe(500);
        (await endpoints.DeliverHttpAsync(Request("slow"), ct)).StatusCode.ShouldBe(504);
        release.SetResult();

        // Unregistering in the host releases the node's route.
        await hook.DisposeAsync();
        endpoints.Http.Keys.ShouldNotContain("hooks/alarm");

        // The routes go with the instance.
        await connector.DisposeAsync();
        endpoints.Http.ShouldBeEmpty();
    }

    [Fact]
    public async Task IHO_U_012_Inbound_TCP_and_UDP_listen_in_the_host_with_the_manifest_permissions()
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new ProbeConnector();
        var other = new ProbeConnector();
        var probes = new Queue<ProbeConnector>([probe, other]);
        await using var harness = await HostHarness.StartAsync(_ => probes.Dequeue());
        var settings = JsonSerializer.SerializeToElement(new { inboundTcp = true });
        await using var connector = harness.Connector(HostHarness.Spec(settings: settings) with { Permissions = new HashSet<string>(["inboundTcp", "inboundUdp"], StringComparer.Ordinal) });
        await using var plain = harness.Connector();
        using var node = HostHarness.Context(settings);
        using var plainNode = HostHarness.Context();
        (await connector.InitializeAsync(node, ct)).IsSuccess.ShouldBeTrue();
        (await plain.InitializeAsync(plainNode, ct)).IsSuccess.ShouldBeTrue();

        // UDP: a real socket in the host process, with replies.
        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (var udp = await probe.Context!.Inbound.RegisterUdpAsync(0, IPAddress.Loopback, "traps", async (datagram, token) =>
        {
            received.TrySetResult(Encoding.UTF8.GetString(datagram.Data.Span));
            await datagram.Reply!("ack"u8.ToArray(), token);
        }, ct))
        {
            using var client = new UdpClient(AddressFamily.InterNetwork);
            await client.SendAsync("trap"u8.ToArray(), IPEndPoint.Parse(udp.Address), ct);
            (await received.Task.WaitAsync(TimeSpan.FromSeconds(10), ct)).ShouldBe("trap");
            Encoding.UTF8.GetString((await client.ReceiveAsync(ct)).Buffer).ShouldBe("ack");
        }

        // TCP: a listener in the host process.
        await using (var tcp = await probe.Context.Inbound.RegisterTcpAsync(0, IPAddress.Loopback, async (stream, token) =>
        {
            await stream.WriteAsync("hello"u8.ToArray(), token);
        }, ct))
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPEndPoint.Parse(tcp.Address), ct);
            var buffer = new byte[5];
            await client.GetStream().ReadExactlyAsync(buffer, ct);
            Encoding.UTF8.GetString(buffer).ShouldBe("hello");
        }

        // Without the manifest permissions (or with inbound TCP off), registrations are refused.
        await Should.ThrowAsync<UnauthorizedAccessException>(async () => await other.Context!.Inbound.RegisterUdpAsync(0, IPAddress.Loopback, null, (_, _) => ValueTask.CompletedTask, ct));
        await Should.ThrowAsync<UnauthorizedAccessException>(async () => await other.Context!.Inbound.RegisterTcpAsync(0, IPAddress.Loopback, (_, _) => ValueTask.CompletedTask, ct));
    }

    private static InboundRequest Request(string path) =>
        new("POST", path, string.Empty, new Dictionary<string, IReadOnlyList<string>>(), ReadOnlyMemory<byte>.Empty, IPAddress.Loopback);
}
