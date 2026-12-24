extern alias scripthost;

using Microsoft.Extensions.Time.Testing;
using scripthost::Watchpoint.Scripting.HostProtocol;
using scripthost::Watchpoint.ScriptHost.Isolates;
using Shouldly;
using Xunit;

namespace Watchpoint.Scripting.Tests.HostSide;

/// <summary>SCR-U-011…SCR-U-017: limits of an isolate and invocation failure isolation (SCR §5).</summary>
public sealed class LimitTests : IDisposable
{
    private const string Handlers = """
        import { on, storage, time } from "watchpoint";
        export function ok(x) { return { echo: x }; }
        export function spin() { while (true) {} }
        export function bomb() { const a = []; while (true) a.push(new Array(100000).fill(1)); }
        export function boom() { throw new Error("boom"); }
        export async function slow() { await storage.get("k"); return "done"; }
        export function timers(n) { for (let i = 0; i < n; i++) time.setTimeout(() => {}, 60000); return n; }
        export async function calls(n) { await Promise.all(Array.from({ length: n }, (_, i) => storage.get("k" + i))); return n; }
        export async function spinAfterAwait() { await storage.get("k"); while (true) {} }
        """;

    private readonly PoolHarness _host = new();

    public void Dispose() => _host.Dispose();

    [Fact]
    public async Task SCR_U_011_Heap_breach_terminates_the_isolate_only()
    {
        var limits = new ScriptLimits { HeapBytes = 16 * 1024 * 1024 };
        (await _host.DeployAsync("big", 1, Handlers, limits)).Ok.ShouldBeTrue();
        (await _host.DeployAsync("other", 1, Handlers)).Ok.ShouldBeTrue();

        // When the node hears of the fault, the pool has already let go of the isolate.
        var activeAtFault = new System.Collections.Concurrent.ConcurrentQueue<bool>();
        _host.Sending = m =>
        {
            if (m.BodyCase == HostMessage.BodyOneofCase.Fault)
            {
                activeAtFault.Enqueue(_host.Pool["big"]!.Active is not null);
            }
        };
        var result = await _host.InvokeAsync("big", "export:bomb");

        result.Ok.ShouldBeFalse();
        result.Error.Code.ShouldBe("scr.limit.heap");
        await PoolHarness.UntilAsync(() => _host.Faults.Any(f => f.ScriptId == "big" && f.Error.Code == "scr.limit.heap"));
        activeAtFault.ShouldBe([false]);
        _host.Pool["big"]!.Active.ShouldBeNull();
        (await _host.InvokeAsync("other", "export:ok", "1")).Result.ShouldBe("{\"echo\":1}");

        // Deployed again (as the node does after a fault), the script runs.
        (await _host.DeployAsync("big", 1, Handlers, limits)).Ok.ShouldBeTrue();
        (await _host.InvokeAsync("big", "export:ok", "2")).Ok.ShouldBeTrue();
    }

    [Fact]
    public async Task SCR_U_012_Cpu_watchdog_interrupts_a_busy_invocation_and_the_isolate_goes_on()
    {
        (await _host.DeployAsync("s1", 1, Handlers, new ScriptLimits { CpuPerInvocationMs = 200 })).Ok.ShouldBeTrue();

        var started = TimeProvider.System.GetTimestamp();
        var result = await _host.InvokeAsync("s1", "export:spin");
        var elapsed = TimeProvider.System.GetElapsedTime(started);

        result.Error.Code.ShouldBe("scr.limit.cpu");
        result.CpuMs.ShouldBeGreaterThanOrEqualTo(150u);
        elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5));
        (await _host.InvokeAsync("s1", "export:ok", "3")).Result.ShouldBe("{\"echo\":3}");

        // CPU accumulates across the slices of an async invocation.
        (await _host.InvokeAsync("s1", "export:spinAfterAwait")).Error.Code.ShouldBe("scr.limit.cpu");
    }

    [Fact]
    public void SCR_U_013_Cpu_share_meter_holds_invocations_while_the_share_is_used()
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
        var meter = new CpuShareMeter(TimeSpan.FromMinutes(1), 25);
        meter.Budget.ShouldBe(TimeSpan.FromSeconds(15));

        meter.Record(time.GetUtcNow(), TimeSpan.FromSeconds(10));
        meter.Exceeded(time.GetUtcNow()).ShouldBeFalse();
        time.Advance(TimeSpan.FromSeconds(20));
        meter.Record(time.GetUtcNow(), TimeSpan.FromSeconds(6));
        meter.Exceeded(time.GetUtcNow()).ShouldBeTrue();
        meter.AvailableAt(time.GetUtcNow()).ShouldBe(time.GetUtcNow() + TimeSpan.FromSeconds(40));

        time.Advance(TimeSpan.FromSeconds(40));
        meter.Exceeded(time.GetUtcNow()).ShouldBeFalse();
        meter.Used(time.GetUtcNow()).ShouldBe(TimeSpan.FromSeconds(6));
    }

    [Fact]
    public async Task SCR_U_013_Invocations_wait_in_the_queue_while_the_script_share_is_used_up()
    {
        // 1 % of the 1 min window = 600 ms of CPU: one busy invocation of 700 ms uses it up.
        var time = new FakeTimeProvider(TimeProvider.System.GetUtcNow());
        using var host = new PoolHarness(new SplitTime(time));
        (await host.DeployAsync("s1", 1, Handlers, new ScriptLimits { CpuSharePercent = 1, CpuPerInvocationMs = 700 })).Ok.ShouldBeTrue();
        (await host.InvokeAsync("s1", "export:spin")).Error.Code.ShouldBe("scr.limit.cpu");

        var waiting = host.Start("s1", "export:ok", "1");
        await PoolHarness.UntilAsync(() => host.Pool["s1"]!.Queued == 1);
        waiting.IsCompleted.ShouldBeFalse();

        time.Advance(TimeSpan.FromMinutes(2));
        (await waiting).Ok.ShouldBeTrue();
    }

    [Fact]
    public async Task SCR_U_014_At_most_max_concurrent_invocations_run_and_a_full_queue_drops()
    {
        var pending = new List<ApiCall>();
        _host.Api = call =>
        {
            lock (pending)
            {
                pending.Add(call);
            }

            return null;
        };
        (await _host.DeployAsync("s1", 1, Handlers, new ScriptLimits { MaxConcurrent = 2, MaxQueued = 3 })).Ok.ShouldBeTrue();

        var runs = Enumerable.Range(0, 5).Select(_ => _host.Start("s1", "export:slow")).ToList();
        await PoolHarness.UntilAsync(() => _host.Pool["s1"]!.Queued == 3 && _host.Calls.Count() == 2);
        _host.Pool["s1"]!.Status().Running.ShouldBe(2u);

        var dropped = await _host.InvokeAsync("s1", "export:slow");
        dropped.Error.Code.ShouldBe("scr.limit.queue");
        _host.Pool["s1"]!.Dropped.ShouldBe(1);

        // Each answered call frees a slot for the next queued invocation.
        for (var answered = 0; answered < 5; answered++)
        {
            await PoolHarness.UntilAsync(() => { lock (pending) { return pending.Count > answered; } });
            ApiCall call;
            lock (pending)
            {
                call = pending[answered];
            }

            _host.Pool.Resolve(new ApiResult { CallId = call.CallId, Ok = true, Result = "null" });
        }

        foreach (var run in runs)
        {
            (await run).Result.ShouldBe("\"done\"");
        }
    }

    [Fact]
    public async Task SCR_U_015_Timers_are_limited()
    {
        (await _host.DeployAsync("s1", 1, Handlers, new ScriptLimits { MaxTimers = 3 })).Ok.ShouldBeTrue();

        (await _host.InvokeAsync("s1", "export:timers", "3")).Result.ShouldBe("3");
        (await _host.InvokeAsync("s1", "export:timers", "1")).Error.Code.ShouldBe("scr.limit.timers");
    }

    [Fact]
    public async Task SCR_U_015_Timers_fire_in_the_isolate()
    {
        (await _host.DeployAsync("s1", 1, """
            import { log } from "watchpoint";
            export function arm() { setTimeout((x) => log.info("fired " + x), 1, "a"); return 1; }
            """)).Ok.ShouldBeTrue();
        await _host.InvokeAsync("s1", "export:arm");
        await PoolHarness.UntilAsync(() => _host.Logs.Any(l => l.Message == "fired a"));
        await PoolHarness.UntilAsync(() => _host.Timers.Any(t => t.Ok));
    }

    [Fact]
    public async Task SCR_U_016_Pending_api_calls_are_limited()
    {
        _host.Api = _ => null;
        (await _host.DeployAsync("s1", 1, Handlers, new ScriptLimits { MaxPendingCalls = 4 })).Ok.ShouldBeTrue();

        var result = await _host.InvokeAsync("s1", "export:calls", "5");

        result.Error.Code.ShouldBe("scr.limit.pending");
        _host.Calls.Count().ShouldBe(4);
    }

    [Fact]
    public async Task SCR_U_017_A_failing_invocation_fails_alone()
    {
        (await _host.DeployAsync("s1", 1, Handlers)).Ok.ShouldBeTrue();

        var results = await Task.WhenAll(_host.Start("s1", "export:ok", "1"), _host.Start("s1", "export:boom"), _host.Start("s1", "export:ok", "2"));

        results[0].Result.ShouldBe("{\"echo\":1}");
        results[1].Error.Code.ShouldBe("scr.script.error");
        results[1].Error.Message.ShouldBe("boom");
        results[1].Error.Stack.ShouldContain("main.js");
        results[2].Result.ShouldBe("{\"echo\":2}");
        (await _host.InvokeAsync("s1", "nope:1")).Error.Code.ShouldBe("scr.api.invalid_arguments");
    }

    /// <summary>Wall clock from the fake (CPU share window), timers and stopwatch from the system (watchdog).</summary>
    private sealed class SplitTime(FakeTimeProvider fake) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => fake.GetUtcNow();
    }
}
