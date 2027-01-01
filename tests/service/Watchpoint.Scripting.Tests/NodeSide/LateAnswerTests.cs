using System.Threading.Channels;
using Shouldly;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.HostProtocol;
using Watchpoint.Scripting.Internal.Host;
using Xunit;

namespace Watchpoint.Scripting.Tests.NodeSide;

/// <summary>A version that the node gave up does not go on running in the script host (spec SCR §6, test SCR-U-030).</summary>
public sealed class LateAnswerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SCR_U_147_Nobody_hears_that_a_version_runs_before_the_node_has_noted_it()
    {
        var clock = new AskedTime();
        var link = new HostLink(1, new WireWriter<NodeMessage>(Channel.CreateUnbounded<byte[]>()), clock);
        var script = NodeHarness.Script(Guid.NewGuid(), 1, "");
        var deploy = link.DeployAsync(script, TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        // The clock is asked while the node takes the answer in: whoever waits must still wait then, or a call of it would find no version and be kept for nobody.
        bool? heard = null;
        clock.Asked = () => heard ??= Task.WaitAny(new Task[] { deploy }, TimeSpan.FromMilliseconds(200)) == 0;
        link.TryComplete(new HostMessage { DeployResult = new DeployResult { RequestId = "1", Ok = true } }).ShouldBeTrue();

        heard.ShouldBe(false);
        (await deploy).Ok.ShouldBeTrue();
        link.DeployedVersion(script.ScriptId).ShouldBe(1);
    }

    [Fact(DisplayName = "SCR_U_030: when a version that was given up loads after all, the published one is deployed again")]
    public async Task SCR_U_030_published_again()
    {
        await using var node = new NodeHarness();
        await using var host = new ScriptedHost(node);
        var first = NodeHarness.Script(Guid.NewGuid(), 1, "");
        var deploying = node.Manager.DeployAsync(first, Ct);
        host.Answer(await host.DeployAsync(1), ok: true);
        (await deploying).IsSuccess.ShouldBeTrue();

        deploying = node.Manager.DeployAsync(first with { Version = 2 }, Ct);
        var late = await host.DeployAsync(2);
        node.Time.Advance(new ScriptingOptions().DeployTimeout);
        (await deploying).Error.Code.Value.ShouldBe(ScriptErrors.HostUnavailable);

        host.Answer(late, ok: true);
        var again = await host.DeployAsync(1);

        // What comes meanwhile waits for the published version.
        var waiting = node.InvokeAsync(first.ScriptId, "export:a");
        host.Answer(again, ok: true);
        var invoke = (await host.NextAsync()).Invoke;
        host.Send(new HostMessage { InvocationResult = new InvocationResult { InvocationId = invoke.InvocationId, Ok = true, Result = "1", Version = 1 } });
        (await waiting).Version.ShouldBe(1);
        node.Manager.GetState(first.ScriptId).ShouldBe(new ScriptRuntimeState(first.ScriptId, 1, Deployed: true, Suspended: false, RecentFailures: 0, Buffered: 0));
    }

    [Fact(DisplayName = "SCR_U_030: when nothing is published, or what is published does not load again, a version that was given up is removed")]
    public async Task SCR_U_030_removed()
    {
        await using var node = new NodeHarness();
        await using var host = new ScriptedHost(node);
        var script = NodeHarness.Script(Guid.NewGuid(), 1, "");
        using var cancel = new CancellationTokenSource();
        var deploying = node.Manager.DeployAsync(script, cancel.Token);
        var late = await host.DeployAsync(1);
        await cancel.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(deploying);

        host.Answer(late, ok: true);
        await host.UndeployAsync(script.ScriptId);

        deploying = node.Manager.DeployAsync(script with { Version = 2 }, Ct);
        host.Answer(await host.DeployAsync(2), ok: true);
        (await deploying).IsSuccess.ShouldBeTrue();
        deploying = node.Manager.DeployAsync(script with { Version = 3 }, Ct);
        late = await host.DeployAsync(3);
        node.Time.Advance(new ScriptingOptions().DeployTimeout);
        await deploying;
        host.Answer(late, ok: true);
        host.Answer(await host.DeployAsync(2), ok: false);
        await host.UndeployAsync(script.ScriptId);
    }

    [Fact(DisplayName = "SCR_U_030: a late answer changes nothing once a newer version is in its place")]
    public async Task SCR_U_030_newer()
    {
        await using var node = new NodeHarness();
        await using var host = new ScriptedHost(node);
        var script = NodeHarness.Script(Guid.NewGuid(), 1, "");
        var deploying = node.Manager.DeployAsync(script, Ct);
        var late = await host.DeployAsync(1);
        node.Time.Advance(new ScriptingOptions().DeployTimeout);
        await deploying;

        deploying = node.Manager.DeployAsync(script with { Version = 2 }, Ct);
        var second = await host.DeployAsync(2);
        host.Answer(late, ok: true);
        host.Answer(second, ok: true);
        (await deploying).IsSuccess.ShouldBeTrue();

        // The next message is the one of the next deployment: nothing was sent in between.
        deploying = node.Manager.DeployAsync(script with { Version = 3 }, Ct);
        host.Answer(await host.DeployAsync(3), ok: true);
        (await deploying).IsSuccess.ShouldBeTrue();
    }

    /// <summary>A script host that says what the test says.</summary>
    private sealed class ScriptedHost : IAsyncDisposable
    {
        private readonly Channel<byte[]> _toNode = Channel.CreateUnbounded<byte[]>();
        private readonly Channel<byte[]> _toHost = Channel.CreateUnbounded<byte[]>();
        private readonly Task _session;
        private readonly WireReader<NodeMessage> _reader;

        public ScriptedHost(NodeHarness node)
        {
            node.Host.Passive = true;
            node.Manager.Supervisor.Start();
            Send(new HostMessage { Hello = new Hello { MinProtocol = 1, MaxProtocol = 1, SessionToken = node.Host.LastToken, V8Version = "13" } });
            _reader = new WireReader<NodeMessage>(_toHost, NodeMessage.Parser);
            _session = node.Manager.AcceptAsync(new WireReader<HostMessage>(_toNode, HostMessage.Parser), new WireWriter<NodeMessage>(_toHost), Ct);
            node.Manager.State.ShouldBe(HostState.Ready);
        }

        public void Send(HostMessage message) => _toNode.Writer.TryWrite(Google.Protobuf.MessageExtensions.ToByteArray(message));

        public void Answer(Deploy deploy, bool ok) => Send(new HostMessage
        {
            DeployResult = new DeployResult { RequestId = deploy.RequestId, Ok = ok, Error = ok ? null : new ScriptError { Code = ScriptErrors.ScriptError, Message = "no" } },
        });

        public async Task<NodeMessage> NextAsync()
        {
            NodeMessage message;
            do
            {
                (await _reader.MoveNext(Ct).WaitAsync(NodeHarness.Wait, Ct)).ShouldBeTrue();
                message = _reader.Current;
            }
            while (message.BodyCase == NodeMessage.BodyOneofCase.Welcome);
            return message;
        }

        public async Task<Deploy> DeployAsync(long version)
        {
            var message = await NextAsync();
            message.BodyCase.ShouldBe(NodeMessage.BodyOneofCase.Deploy);
            message.Deploy.Version.ShouldBe(version);
            return message.Deploy;
        }

        public async Task UndeployAsync(Guid script)
        {
            var message = await NextAsync();
            message.BodyCase.ShouldBe(NodeMessage.BodyOneofCase.Undeploy);
            message.Undeploy.ScriptId.ShouldBe(script.ToString("D"));
            Send(new HostMessage { UndeployResult = new UndeployResult { RequestId = message.Undeploy.RequestId } });
        }

        public async ValueTask DisposeAsync()
        {
            _toNode.Writer.TryComplete();
            await _session;
        }
    }

    private sealed class AskedTime : TimeProvider
    {
        public Action? Asked { get; set; }

        public override DateTimeOffset GetUtcNow()
        {
            Asked?.Invoke();
            return base.GetUtcNow();
        }
    }
}
