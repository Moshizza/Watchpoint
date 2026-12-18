extern alias scripthost;

using System.Threading.Channels;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Scripting.Contracts;
using Xunit;
using H = scripthost::Watchpoint.Scripting.HostProtocol;
using SH = scripthost::Watchpoint.ScriptHost;
using N = Watchpoint.Scripting.HostProtocol;

namespace Watchpoint.Scripting.Tests.NodeSide;

/// <summary>SCR-U-003…SCR-U-005: protocol handshake, message size cap, host session lifecycle (SCR §4).</summary>
public sealed class ProtocolTests
{
    [Fact]
    public async Task SCR_U_003_Handshake_opens_the_session_and_the_host_is_started_on_first_use()
    {
        await using var node = new NodeHarness();
        node.Host.Launches.ShouldBe(0);
        node.Manager.State.ShouldBe(HostState.Stopped);

        var deployment = await node.DeployAsync(NodeHarness.Script(Guid.NewGuid(), 1, "export function f() { return 1; }"));

        deployment.Version.ShouldBe(1);
        node.Host.Launches.ShouldBe(1);
        node.Manager.State.ShouldBe(HostState.Ready);
    }

    [Fact]
    public async Task SCR_U_003_A_session_with_a_wrong_token_or_protocol_is_refused()
    {
        await using var node = new NodeHarness();
        node.Host.TokenOverride = "forged";
        node.Manager.Supervisor.Start();

        await NodeHarness.UntilAsync(() => node.Host.Launches == 1 && node.Host.Current.Exited.IsCompleted);
        (await node.Host.Current.Exited).ShouldBe(3);
        node.Manager.State.ShouldNotBe(HostState.Ready);

        // Protocol range the node does not speak: refused, and the process is failed (restarted later).
        await using var other = new NodeHarness();
        var token = await StartedTokenAsync(other);
        var (reader, writer, sent) = Streams(new N.HostMessage { Hello = new N.Hello { MinProtocol = 2, MaxProtocol = 3, SessionToken = token } });
        await other.Manager.AcceptAsync(reader, writer, TestContext.Current.CancellationToken);
        sent.ShouldBeEmpty();
        other.Host.Current.Exited.IsCompleted.ShouldBeTrue();
        other.Manager.State.ShouldBe(HostState.Backoff);
    }

    [Fact]
    public async Task SCR_U_003_Welcome_gives_protocol_payload_cap_and_status_interval()
    {
        await using var node = new NodeHarness(new ScriptingOptions { StatusInterval = TimeSpan.FromSeconds(7), ShutdownGrace = TimeSpan.Zero });
        var token = await StartedTokenAsync(node);
        var (reader, writer, sent) = Streams(new N.HostMessage { Hello = new N.Hello { MinProtocol = 1, MaxProtocol = 1, SessionToken = token, V8Version = "13" } });

        await node.Manager.AcceptAsync(reader, writer, TestContext.Current.CancellationToken);

        // The session ended with the stream: the supervisor restarts the host.
        node.Manager.State.ShouldBe(HostState.Backoff);
        var welcome = sent.ShouldHaveSingleItem().Welcome;
        welcome.Protocol.ShouldBe(1u);
        welcome.MaxPayloadBytes.ShouldBe(1024u * 1024u);
        welcome.StatusIntervalMs.ShouldBe(7000u);
    }

    [Fact]
    public async Task SCR_U_004_Payloads_over_1_MiB_are_refused_on_both_sides()
    {
        await using var node = new NodeHarness();
        var id = Guid.NewGuid();
        await node.DeployAsync(NodeHarness.Script(id, 1, """
            import { storage } from "watchpoint";
            export function big() { return "x".repeat(1024 * 1024 + 1); }
            export async function bigArgs() { try { await storage.set("k", "x".repeat(1024 * 1024 + 1)); } catch (e) { return e.code; } }
            export async function bigResult() { try { await storage.get("k"); } catch (e) { return e.code; } }
            """));
        var large = "\"" + new string('x', 1024 * 1024) + "\"";

        (await node.InvokeAsync(id, "export:big", large)).Error!.Code.Value.ShouldBe(ScriptErrors.PayloadTooLarge);
        (await node.InvokeAsync(id, "export:big")).Error!.Code.Value.ShouldBe(ScriptErrors.PayloadTooLarge);
        (await node.InvokeAsync(id, "export:bigArgs")).Result.ShouldBe("\"scr.payload.too_large\"");
        node.Calls.ShouldBeEmpty();
        node.Api = _ => Task.FromResult<Kernel.Results.Result<string>>(large);
        (await node.InvokeAsync(id, "export:bigResult")).Result.ShouldBe("\"scr.payload.too_large\"");

        // The host checks invocations it receives as well.
        var (_, sent) = await RunClientAsync(
            new H.NodeMessage { Welcome = new H.Welcome { Protocol = 1 } },
            new H.NodeMessage { Invoke = new H.Invoke { InvocationId = "i1", ScriptId = "s", HandlerId = "h", Payload = large } });
        sent.ShouldContain(m => m.BodyCase == H.HostMessage.BodyOneofCase.InvocationResult && m.InvocationResult.Error.Code == "scr.payload.too_large");
    }

    [Fact]
    public async Task SCR_U_005_Host_session_ends_on_shutdown_and_on_link_loss()
    {
        // Shutdown → exit 0.
        var (code, sent) = await RunClientAsync(
            new H.NodeMessage { Welcome = new H.Welcome { Protocol = 1, StatusIntervalMs = 60_000 } },
            new H.NodeMessage { Shutdown = new H.Shutdown { Reason = "stop" } });
        code.ShouldBe(0);
        var hello = sent[0].Hello;
        hello.SessionToken.ShouldBe("t0ken");
        hello.MinProtocol.ShouldBe(1u);
        hello.ProcessId.ShouldBe(Environment.ProcessId);
        hello.V8Version.ShouldNotBeNullOrEmpty();
        sent.ShouldContain(m => m.BodyCase == H.HostMessage.BodyOneofCase.Status);

        // The node ends the stream → link lost (4); no Welcome → refused (3).
        (await RunClientAsync(new H.NodeMessage { Welcome = new H.Welcome { Protocol = 1 } })).Code.ShouldBe(4);
        (await RunClientAsync()).Code.ShouldBe(3);

        // Compile is not served by this host version yet (T8.05): it answers instead of hanging.
        var (_, compiled) = await RunClientAsync(
            new H.NodeMessage { Welcome = new H.Welcome { Protocol = 1 } },
            new H.NodeMessage { Compile = new H.Compile { RequestId = "c1" } });
        compiled.ShouldContain(m => m.BodyCase == H.HostMessage.BodyOneofCase.CompileResult && !m.CompileResult.Ok);
    }

    private static async Task<(int Code, List<H.HostMessage> Sent)> RunClientAsync(params H.NodeMessage[] fromNode)
    {
        var toHost = Channel.CreateUnbounded<byte[]>();
        var toNode = Channel.CreateUnbounded<byte[]>();
        foreach (var message in fromNode)
        {
            toHost.Writer.TryWrite(Google.Protobuf.MessageExtensions.ToByteArray(message));
        }

        toHost.Writer.TryComplete();
        var client = new SH.HostLinkClient(new SH.HostOptions { Endpoint = "memory", SessionToken = "t0ken" }, TimeProvider.System, NullLogger.Instance);
        var code = await client.RunAsync(
            _ => new SH.LinkCall(new WireReader<H.NodeMessage>(toHost, H.NodeMessage.Parser), new WireWriter<H.HostMessage>(toNode), new Nothing()),
            TestContext.Current.CancellationToken).WaitAsync(NodeHarness.Wait, TestContext.Current.CancellationToken);
        client.Dispose();
        var sent = new List<H.HostMessage>();
        while (toNode.Reader.TryRead(out var bytes))
        {
            sent.Add(H.HostMessage.Parser.ParseFrom(bytes));
        }

        return (code, sent);
    }

    private static async Task<string> StartedTokenAsync(NodeHarness node)
    {
        // The launched "process" does nothing: the test opens the session with the token it was given.
        node.Host.Passive = true;
        node.Manager.Supervisor.Start();
        await NodeHarness.UntilAsync(() => node.Host.Launches == 1);
        return node.Host.LastToken!;
    }

    private static (WireReader<N.HostMessage> Reader, CapturingWriter Writer, List<N.NodeMessage> Sent) Streams(params N.HostMessage[] fromHost)
    {
        var toNode = Channel.CreateUnbounded<byte[]>();
        var toHost = Channel.CreateUnbounded<byte[]>();
        foreach (var message in fromHost)
        {
            toNode.Writer.TryWrite(Google.Protobuf.MessageExtensions.ToByteArray(message));
        }

        toNode.Writer.TryComplete();
        var writer = new CapturingWriter();
        return (new WireReader<N.HostMessage>(toNode, N.HostMessage.Parser), writer, writer.Sent);
    }

    private sealed class CapturingWriter : Grpc.Core.IServerStreamWriter<N.NodeMessage>
    {
        public List<N.NodeMessage> Sent { get; } = [];

        public Grpc.Core.WriteOptions? WriteOptions { get; set; }

        public Task WriteAsync(N.NodeMessage message)
        {
            lock (Sent)
            {
                Sent.Add(message);
            }

            return Task.CompletedTask;
        }

        public Task WriteAsync(N.NodeMessage message, CancellationToken cancellationToken) => WriteAsync(message);
    }

    private sealed class Nothing : IDisposable
    {
        public void Dispose()
        {
            // Nothing to release.
        }
    }
}
