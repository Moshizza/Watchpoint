using System.Threading.Channels;
using Grpc.Core;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Kernel.Ids;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.HostProtocol;
using Watchpoint.Scripting.Internal.Host;
using Watchpoint.Scripting.Tests.NodeSide;
using Xunit;

namespace Watchpoint.Scripting.Tests.Gateway;

/// <summary>What the node believes of a call before it answers (spec SCR §7, test SCR-U-040): which version made it, and in which invocation.</summary>
public sealed class HostLinkTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact(DisplayName = "SCR_U_040: calls of a version are answered from its loading until its last invocations had their time")]
    public async Task SCR_U_040_running()
    {
        var time = new FakeTimeProvider();
        var sent = new Sent();
        var link = new HostLink(1, sent, time);
        var sending = link.RunWriterAsync(Ct);
        var first = NodeHarness.Script(Guid.NewGuid(), 1, "") with { Identity = UserId.New() };
        var second = first with { Version = 2, Identity = UserId.New() };
        link.Running(first.ScriptId, 1).ShouldBeNull();

        await DeployAsync(first, ok: true);
        await DeployAsync(second, ok: false);
        link.Running(first.ScriptId, 1).ShouldBe(first);
        link.Running(first.ScriptId, 2).ShouldBeNull();

        await DeployAsync(second, ok: true);
        link.Running(first.ScriptId, 2).ShouldBe(second);
        link.Running(first.ScriptId, 1).ShouldBe(first);
        time.Advance(first.Limits.Drain);
        link.Running(first.ScriptId, 1).ShouldBeNull();
        link.Running(first.ScriptId, 2).ShouldBe(second);

        link.Forget(first.ScriptId);
        link.Running(first.ScriptId, 2).ShouldBeNull();
        link.End();
        await sending;

        async Task DeployAsync(ScriptDocument script, bool ok)
        {
            var deploying = link.DeployAsync(script, TimeSpan.FromSeconds(30), Ct);
            var request = await sent.NextAsync();

            // The code outside of functions makes calls before the version is ready.
            link.Running(script.ScriptId, script.Version).ShouldBe(script);
            link.TryComplete(new HostMessage { DeployResult = new DeployResult { RequestId = request.Deploy.RequestId, Ok = ok } });
            await deploying;
            if (ok)
            {
                link.MarkDeployed(script.ScriptId, script.Version);
            }
        }
    }

    [Theory(DisplayName = "SCR_U_040: a deployment that is cancelled or takes too long ends the calls of its version, and only those")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SCR_U_040_given_up(bool cancelled)
    {
        var time = new FakeTimeProvider();
        var sent = new Sent();
        var link = new HostLink(1, sent, time);
        var sending = link.RunWriterAsync(Ct);
        var first = NodeHarness.Script(Guid.NewGuid(), 1, "");
        var second = first with { Version = 2 };
        var deploying = link.DeployAsync(first, TimeSpan.FromSeconds(30), Ct);
        link.TryComplete(new HostMessage { DeployResult = new DeployResult { RequestId = (await sent.NextAsync()).Deploy.RequestId, Ok = true } });
        await deploying;
        link.MarkDeployed(first.ScriptId, 1);

        using var cancel = new CancellationTokenSource();
        deploying = link.DeployAsync(second, TimeSpan.FromSeconds(30), cancel.Token);
        await sent.NextAsync();
        link.Running(first.ScriptId, 2).ShouldBe(second);
        if (cancelled)
        {
            await cancel.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(deploying);
        }
        else
        {
            time.Advance(TimeSpan.FromSeconds(30));
            await Should.ThrowAsync<TimeoutException>(deploying);
        }

        link.Running(first.ScriptId, 2).ShouldBeNull();
        link.Running(first.ScriptId, 1).ShouldBe(first);
        link.End();
        await sending;
    }

    [Fact(DisplayName = "SCR_U_040: an invocation counts for the script it was made for, as long as it runs")]
    public async Task SCR_U_040_invocation()
    {
        var sent = new Sent();
        var link = new HostLink(1, sent, TimeProvider.System);
        var sending = link.RunWriterAsync(Ct);
        var script = Guid.NewGuid();
        var invoking = link.InvokeAsync(new ScriptInvocation(script, "export:a", "null", DateTimeOffset.UnixEpoch), Ct);
        var id = (await sent.NextAsync()).Invoke.InvocationId;

        link.Runs(script, id).ShouldBeTrue();
        link.Runs(Guid.NewGuid(), id).ShouldBeFalse();
        link.Runs(script, id + "0").ShouldBeFalse();

        link.TryComplete(new HostMessage { InvocationResult = new InvocationResult { InvocationId = id, Ok = true } });
        await invoking;
        link.Runs(script, id).ShouldBeFalse();
        link.End();
        await sending;
    }

    private sealed class Sent : IAsyncStreamWriter<NodeMessage>
    {
        private readonly Channel<NodeMessage> _messages = Channel.CreateUnbounded<NodeMessage>();

        public WriteOptions? WriteOptions { get; set; }

        public Task WriteAsync(NodeMessage message) => _messages.Writer.WriteAsync(message).AsTask();

        public Task WriteAsync(NodeMessage message, CancellationToken cancellationToken) => WriteAsync(message);

        public async Task<NodeMessage> NextAsync() => await _messages.Reader.ReadAsync(Ct);
    }
}
