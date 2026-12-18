using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.Internal.Host;
using Xunit;

namespace Watchpoint.Scripting.Tests.NodeSide;

/// <summary>SCR-U-018…SCR-U-024: failure policy (suspension, cooldown) and host crash recovery (SCR §5).</summary>
public sealed class PolicyAndRecoveryTests
{
    private const string Counter = """
        import { log } from "watchpoint";
        let n = 0;
        export function next(x) { n++; return [n, x]; }
        export function boom() { throw new Error("boom"); }
        """;

    [Fact]
    public async Task SCR_U_018_Ten_failures_within_five_minutes_suspend_the_script()
    {
        await using var node = new NodeHarness();
        var id = Guid.NewGuid();
        await node.DeployAsync(NodeHarness.Script(id, 1, Counter));

        for (var i = 0; i < 9; i++)
        {
            (await node.InvokeAsync(id, "export:boom")).Outcome.ShouldBe(ScriptInvocationOutcome.Failed);
            node.Time.Advance(TimeSpan.FromSeconds(20));
        }

        node.Manager.GetState(id)!.Suspended.ShouldBeFalse();
        node.Manager.GetState(id)!.RecentFailures.ShouldBe(9);
        (await node.InvokeAsync(id, "export:boom")).Error!.Code.Value.ShouldBe(ScriptErrors.ScriptError);

        node.Manager.GetState(id)!.Suspended.ShouldBeTrue();
        node.Events.ShouldContain($"suspended {id} 10");
        var refused = await node.InvokeAsync(id, "export:next");
        refused.Outcome.ShouldBe(ScriptInvocationOutcome.Refused);
        refused.Error!.Code.Value.ShouldBe(ScriptErrors.Suspended);
    }

    [Fact]
    public void SCR_U_019_Failures_spread_beyond_the_window_do_not_suspend()
    {
        var time = new FakeTimeProvider();
        var policy = new FailurePolicy(10, TimeSpan.FromMinutes(5), time);
        var id = Guid.NewGuid();

        for (var i = 0; i < 30; i++)
        {
            policy.Record(id).ShouldBe(0);
            time.Advance(TimeSpan.FromSeconds(35));
        }

        policy.IsSuspended(id).ShouldBeFalse();
        policy.Recent(id).ShouldBe(8);
        policy.Record(id).ShouldBe(0);
        policy.Record(id).ShouldBe(10);
        policy.IsSuspended(id).ShouldBeTrue();

        // Limit breaches count; host unavailability, replaced versions and full queues do not.
        ScriptResults.Counts(ScriptErrors.LimitCpu).ShouldBeTrue();
        ScriptResults.Counts(ScriptErrors.LimitHeap).ShouldBeTrue();
        ScriptResults.Counts(ScriptErrors.HostUnavailable).ShouldBeFalse();
        ScriptResults.Counts(ScriptErrors.Terminated).ShouldBeFalse();
        ScriptResults.Counts(ScriptErrors.LimitQueue).ShouldBeFalse();
    }

    [Fact]
    public async Task SCR_U_020_A_suspended_script_resumes_by_hand_or_after_the_cooldown()
    {
        await using var node = new NodeHarness(new ScriptingOptions { SuspendAfterFailures = 2, SuspendCooldown = TimeSpan.FromMinutes(30), ShutdownGrace = TimeSpan.Zero });
        var id = Guid.NewGuid();
        await node.DeployAsync(NodeHarness.Script(id, 1, Counter));
        await node.InvokeAsync(id, "export:boom");
        await node.InvokeAsync(id, "export:boom");
        node.Manager.GetState(id)!.Suspended.ShouldBeTrue();
        await NodeHarness.UntilAsync(() => node.Manager.GetState(id)!.Deployed == false);

        (await node.Manager.ResumeAsync(id, CancellationToken.None)).IsSuccess.ShouldBeTrue();
        node.Events.ShouldContain($"resumed {id}");
        (await node.InvokeAsync(id, "export:next", "1")).Result.ShouldBe("[1,1]");

        // Suspended again; the cooldown resumes it.
        await node.InvokeAsync(id, "export:boom");
        await node.InvokeAsync(id, "export:boom");
        node.Manager.GetState(id)!.Suspended.ShouldBeTrue();
        node.Time.Advance(TimeSpan.FromMinutes(30));
        await NodeHarness.UntilAsync(() => node.Manager.GetState(id) is { Suspended: false, Deployed: true });
        (await node.InvokeAsync(id, "export:next", "2")).IsSuccess.ShouldBeTrue();
        (await node.Manager.ResumeAsync(Guid.NewGuid(), CancellationToken.None)).Error.Code.Value.ShouldBe("common.not_found");
    }

    [Fact]
    public async Task SCR_U_021_Host_crash_restarts_the_host_and_redeploys_published_scripts()
    {
        await using var node = new NodeHarness();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await node.DeployAsync(NodeHarness.Script(a, 3, Counter));
        await node.DeployAsync(NodeHarness.Script(b, 1, Counter));
        (await node.InvokeAsync(a, "export:next", "0")).Result.ShouldBe("[1,0]");

        node.Host.Current.Kill();
        await NodeHarness.UntilAsync(() => node.Manager.State == HostState.Backoff);
        node.Time.Advance(TimeSpan.FromSeconds(1));
        await NodeHarness.UntilAsync(() => node.Host.Launches == 2 && node.Manager.GetState(a)!.Deployed && node.Manager.GetState(b)!.Deployed);

        node.Manager.State.ShouldBe(HostState.Ready);
        var after = await node.InvokeAsync(a, "export:next", "1");
        after.Result.ShouldBe("[1,1]");
        after.Version.ShouldBe(3);
    }

    [Fact]
    public async Task SCR_U_021_An_isolate_fault_counts_and_the_script_is_deployed_again()
    {
        await using var node = new NodeHarness();
        var id = Guid.NewGuid();
        await node.DeployAsync(NodeHarness.Script(id, 1, Counter + "export function bomb() { const a = []; while (true) a.push(new Array(100000).fill(1)); }", new ScriptLimits { HeapBytes = 16 * 1024 * 1024 }));

        var bomb = await node.InvokeAsync(id, "export:bomb");

        bomb.Error!.Code.Value.ShouldBe(ScriptErrors.LimitHeap);
        await NodeHarness.UntilAsync(() => node.Manager.GetState(id) is { Deployed: true, RecentFailures: >= 2 });
        (await node.InvokeAsync(id, "export:next", "1")).Result.ShouldBe("[1,1]");
        node.Host.Launches.ShouldBe(1);
    }

    [Fact]
    public async Task SCR_U_022_Events_arriving_while_the_host_is_down_are_delivered_in_order()
    {
        await using var node = new NodeHarness();
        var id = Guid.NewGuid();
        await node.DeployAsync(NodeHarness.Script(id, 1, Counter));
        node.Host.Current.Kill();
        await NodeHarness.UntilAsync(() => node.Manager.State == HostState.Backoff);

        var buffered = Enumerable.Range(1, 5).Select(i => node.InvokeAsync(id, "export:next", i.ToString(System.Globalization.CultureInfo.InvariantCulture))).ToList();
        await NodeHarness.UntilAsync(() => node.Manager.GetState(id)!.Buffered == 5);
        node.Time.Advance(TimeSpan.FromSeconds(1));

        var results = await Task.WhenAll(buffered);
        results.Select(r => r.Result).ShouldBe(["[1,1]", "[2,2]", "[3,3]", "[4,4]", "[5,5]"]);
    }

    [Fact]
    public async Task SCR_U_023_The_buffer_keeps_the_newest_events()
    {
        await using var node = new NodeHarness(new ScriptingOptions { BufferPerScript = 3, ShutdownGrace = TimeSpan.Zero });
        var id = Guid.NewGuid();
        await node.DeployAsync(NodeHarness.Script(id, 1, Counter));
        node.Host.Current.Kill();
        await NodeHarness.UntilAsync(() => node.Manager.State == HostState.Backoff);

        var buffered = Enumerable.Range(1, 5).Select(i => node.InvokeAsync(id, "export:next", i.ToString(System.Globalization.CultureInfo.InvariantCulture))).ToList();
        await NodeHarness.UntilAsync(() => node.Manager.BufferDropped == 2);
        node.Time.Advance(TimeSpan.FromSeconds(1));

        var results = await Task.WhenAll(buffered);
        results[0].Outcome.ShouldBe(ScriptInvocationOutcome.Skipped);
        results[1].Outcome.ShouldBe(ScriptInvocationOutcome.Skipped);
        results.Skip(2).Select(r => r.Result).ShouldBe(["[1,3]", "[2,4]", "[3,5]"]);
    }

    [Fact]
    public async Task SCR_U_024_SkipStaleAfter_skips_buffered_events_older_than_it()
    {
        await using var node = new NodeHarness();
        var id = Guid.NewGuid();
        await node.DeployAsync(NodeHarness.Script(id, 1, Counter, skipStaleAfter: TimeSpan.FromSeconds(60)));
        node.Host.Current.Kill();
        await NodeHarness.UntilAsync(() => node.Manager.State == HostState.Backoff);

        var old = node.InvokeAsync(id, "export:next", "\"old\"", node.Time.GetUtcNow() - TimeSpan.FromSeconds(50));
        var recent = node.InvokeAsync(id, "export:next", "\"recent\"", node.Time.GetUtcNow() + TimeSpan.FromSeconds(5));
        await NodeHarness.UntilAsync(() => node.Manager.GetState(id)!.Buffered == 2);
        node.Time.Advance(TimeSpan.FromSeconds(30));
        await NodeHarness.UntilAsync(() => node.Host.Launches == 2);

        (await old).Outcome.ShouldBe(ScriptInvocationOutcome.Skipped);
        (await recent).Result.ShouldBe("[1,\"recent\"]");
    }
}
