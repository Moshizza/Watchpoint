using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Kernel.Testing;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.Internal.Host;
using Watchpoint.Scripting.Tests.NodeSide;
using Xunit;

namespace Watchpoint.Scripting.Tests.Objects;

/// <summary>The published scripts run on the node that holds the lease, and only there (spec SCR §6, tests SCR-U-108, 109).</summary>
public sealed class ScriptRunnerTests
{
    private const string Code = """
        import { storage } from "watchpoint";
        let n = 0;
        export function next() { return ++n; }
        export async function ask() { return await storage.get("k"); }
        """;

    [Fact(DisplayName = "SCR_U_108: the node that holds the lease runs what is published, follows what is published later, and ends what is removed or switched off")]
    public async Task SCR_U_108_follows()
    {
        await using var site = new Running();
        var doors = Guid.NewGuid();
        var lights = Guid.NewGuid();
        site.Store.Put(doors, "doors", 1, Code);
        site.Store.Put(lights, "lights", 1, Code, enabled: false);
        await site.StartAsync();
        site.Node.Host.Launches.ShouldBe(0, "no lease");

        site.Gate.Gain(ScriptRunner.Lease);
        await site.RunsAsync(doors, 1);
        site.Node.Manager.GetState(lights).ShouldBeNull();

        // What did not change goes on with what it remembers.
        (await site.Node.InvokeAsync(doors, "export:next")).Result.ShouldBe("1");
        site.Store.Put(lights, "lights", 2, Code);
        site.Runner.Changed();
        await site.RunsAsync(lights, 2);
        (await site.Node.InvokeAsync(doors, "export:next")).Result.ShouldBe("2");

        site.Store.Put(doors, "doors", 2, Code, enabled: false);
        site.Store.Remove(lights);
        site.Runner.Changed();
        await NodeHarness.UntilAsync(() => site.Node.Manager.GetState(doors) is null && site.Node.Manager.GetState(lights) is null);

        // Another script with the id of one that was deleted, also when its version counts from 1 again.
        site.Store.Put(doors, "doors", 3, Code, publishedAt: DateTimeOffset.UnixEpoch);
        site.Runner.Changed();
        await site.RunsAsync(doors, 3);
        (await site.Node.InvokeAsync(doors, "export:next")).Result.ShouldBe("1");
        site.Store.Put(doors, "doors", 3, Code, publishedAt: DateTimeOffset.UnixEpoch.AddDays(1));
        site.Runner.Changed();
        string? next;
        do
        {
            next = (await site.Node.InvokeAsync(doors, "export:next")).Result;
            TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        }
        while (next != "1");
    }

    [Fact(DisplayName = "SCR_U_109: a node that loses the lease ends its script host at once, answers no call any more and begins anew when it has the lease again")]
    public async Task SCR_U_109_lease()
    {
        await using var site = new Running();
        var doors = Guid.NewGuid();
        site.Store.Put(doors, "doors", 1, Code);
        await site.StartAsync();
        site.Gate.Gain(ScriptRunner.Lease);
        await site.RunsAsync(doors, 1);
        await site.Node.InvokeAsync(doors, "export:next");

        // A call that is under way when the lease goes is cancelled.
        var asked = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        site.Node.ApiUntil = async (_, ct) =>
        {
            asked.TrySetResult(ct);
            await Task.Delay(Timeout.InfiniteTimeSpan, TimeProvider.System, ct);
            return "null";
        };
        var asking = site.Node.InvokeAsync(doors, "export:ask");
        var call = await asked.Task.WaitAsync(NodeHarness.Wait, TestContext.Current.CancellationToken);
        var waiting = site.Node.Host.Current;

        site.Gate.Lose(ScriptRunner.Lease);
        call.IsCancellationRequested.ShouldBeTrue("before the lease is gone, no call goes on");
        (await asking).IsSuccess.ShouldBeFalse();
        await waiting.Exited.WaitAsync(NodeHarness.Wait, TestContext.Current.CancellationToken);
        await NodeHarness.UntilAsync(() => site.Node.Manager.State == HostState.Stopped && site.Node.Manager.GetState(doors) is null);
        (await site.Node.InvokeAsync(doors, "export:next")).Outcome.ShouldBe(ScriptInvocationOutcome.Refused);

        site.Gate.Gain(ScriptRunner.Lease);
        await site.RunsAsync(doors, 1);
        site.Node.Host.Launches.ShouldBe(2);
        (await site.Node.InvokeAsync(doors, "export:next")).Result.ShouldBe("1");
    }

    [Fact(DisplayName = "SCR_U_108: a version that does not load is told once, leaves the one before it running and the other scripts alone")]
    public async Task SCR_U_108_not_loaded()
    {
        await using var site = new Running();
        var doors = Guid.NewGuid();
        var lights = Guid.NewGuid();
        site.Store.Put(doors, "doors", 1, Code);
        await site.StartAsync();
        site.Gate.Gain(ScriptRunner.Lease);
        await site.RunsAsync(doors, 1);

        site.Store.Put(doors, "doors", 2, "throw new Error('no');");
        site.Store.Put(lights, "lights", 1, Code);
        site.Runner.Changed();
        await site.RunsAsync(lights, 1);
        await NodeHarness.UntilAsync(() => !site.Node.Events.IsEmpty);
        site.Store.Put(lights, "lights", 2, Code);
        site.Runner.Changed();
        await site.RunsAsync(lights, 2);

        site.Node.Events.ShouldBe([$"not deployed {doors} 2 scr.script.error"]);
        site.Node.Manager.GetState(doors)!.Version.ShouldBe(1);
    }

    [Fact(DisplayName = "SCR_U_108: what the licence or the database does not let it do is tried again")]
    public async Task SCR_U_108_again()
    {
        await using var site = new Running(licensed: false);
        var doors = Guid.NewGuid();
        site.Store.Put(doors, "doors", 1, Code);
        site.Store.Fault = new TimeoutException("away");
        await site.StartAsync();
        site.Gate.Gain(ScriptRunner.Lease);
        await NodeHarness.UntilAsync(() => site.Store.Reads == 1);
        site.Store.Fault = null;
        await site.LaterAsync(() => !site.Node.Events.IsEmpty);
        site.Node.Licensed.IsScriptingLicensed = true;
        await site.LaterAsync(() => site.Node.Manager.GetState(doors) is { Deployed: true });
        site.Node.Events.ShouldHaveSingleItem().ShouldBe($"not deployed {doors} 1 scr.licence.missing");
    }

    [Fact(DisplayName = "SCR_U_108: switching a script off ends it, also when the licence has gone meanwhile")]
    public async Task SCR_U_108_off_without_licence()
    {
        await using var site = new Running();
        var doors = Guid.NewGuid();
        site.Store.Put(doors, "doors", 1, Code);
        await site.StartAsync();
        site.Gate.Gain(ScriptRunner.Lease);
        await site.RunsAsync(doors, 1);

        site.Node.Licensed.IsScriptingLicensed = false;
        site.Store.Put(doors, "doors", 2, Code, enabled: false);
        site.Runner.Changed();

        await NodeHarness.UntilAsync(() => site.Node.Manager.GetState(doors) is null);
        site.Node.Events.ShouldBeEmpty();
    }

    [Fact(DisplayName = "SCR_U_108: a reading that is cancelled by something else than the lease is tried again, and the scripts go on")]
    public async Task SCR_U_108_cancelled_reading()
    {
        await using var site = new Running();
        var doors = Guid.NewGuid();
        site.Store.Put(doors, "doors", 1, Code);
        await site.StartAsync();
        site.Gate.Gain(ScriptRunner.Lease);
        await site.RunsAsync(doors, 1);
        (await site.Node.InvokeAsync(doors, "export:next")).Result.ShouldBe("1");

        var reads = site.Store.Reads;
        site.Store.Fault = new OperationCanceledException("not ours");
        site.Runner.Changed();
        await NodeHarness.UntilAsync(() => site.Store.Reads > reads);
        site.Store.Fault = null;
        site.Store.Put(doors, "doors", 2, Code);
        await site.LaterAsync(() => site.Node.Manager.GetState(doors) is { Deployed: true, Version: 2 });

        site.Node.Host.Launches.ShouldBe(1, "the script host was never ended");
    }

    [Fact(DisplayName = "SCR_U_109: a node that stops ends its script host once, also when its services are released twice")]
    public async Task SCR_U_109_stop()
    {
        await using var site = new Running();
        var doors = Guid.NewGuid();
        site.Store.Put(doors, "doors", 1, Code);
        await site.StartAsync();
        site.Gate.Gain(ScriptRunner.Lease);
        await site.RunsAsync(doors, 1);

        await site.Runner.StopAsync(TestContext.Current.CancellationToken);
        await site.Node.Manager.DisposeAsync();
        await site.Node.Manager.DisposeAsync();

        site.Node.Host.Launches.ShouldBe(1);
        site.Node.Manager.State.ShouldBe(HostState.Stopped);
    }

    private sealed class Running : IAsyncDisposable
    {
        public Running(bool licensed = true)
        {
            Node = new NodeHarness();
            Node.Licensed.IsScriptingLicensed = licensed;
            Runner = new ScriptRunner(Store, Node.Manager, Gate, [Node], Node.Time, NullLoggerFactory.Instance);
        }

        public FakeScripts Store { get; } = new();

        public TestLeaseGate Gate { get; } = new();

        public NodeHarness Node { get; }

        public ScriptRunner Runner { get; }

        public async Task StartAsync()
        {
            await Runner.StartAsync(TestContext.Current.CancellationToken);
            Runner.Begin();
        }

        public Task RunsAsync(Guid script, long version) => NodeHarness.UntilAsync(() => Node.Manager.GetState(script) is { Deployed: true } state && state.Version == version);

        /// <summary>Lets the time go on until something holds.</summary>
        public Task LaterAsync(Func<bool> condition) => NodeHarness.UntilAsync(() =>
        {
            Node.Time.Advance(ScriptRunner.Retry);
            return condition();
        });

        public async ValueTask DisposeAsync()
        {
            await Runner.StopAsync(CancellationToken.None);
            Runner.Dispose();
            await Node.DisposeAsync();
        }
    }
}
