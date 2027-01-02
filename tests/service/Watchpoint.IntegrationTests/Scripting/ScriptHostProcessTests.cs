using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Watchpoint.Integrations.Hosting.Contracts;
using Watchpoint.Kernel.Results;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.Internal.Host;
using Xunit;

namespace Watchpoint.IntegrationTests.Scripting;

/// <summary>
/// SCR-I-001…SCR-I-006: the real script host process (ClearScript V8, deployed to <c>script-host/</c>) started by the node's
/// manager under the machine's resource limiter, over the real local socket/pipe link. Not run in parallel with other
/// tests: they measure latency and CPU time.
/// </summary>
[Collection(SerialScriptHost.Name)]
public sealed class ScriptHostProcessTests
{
    private static readonly TimeSpan _wait = TimeSpan.FromSeconds(60);

    private const string Basics = """
        import { on, log, storage } from "watchpoint";
        let n = 0;
        on.event({ path: "doorPosition.forced" }, (e) => { n++; log.info("event " + e.source); return n; });
        export function add(x) { return x.a + x.b; }
        export function spin() { while (true) {} }
        export function bomb() { const a = []; while (true) a.push(new Array(100000).fill(1)); }
        export async function stored() { return await storage.get("k"); }
        """;

    /// <summary>The id of the first handler that the code registered: its events.</summary>
    private static string EventOf(ScriptDeployment deployment) => System.Text.Json.JsonDocument.Parse(deployment.Handlers[0]).RootElement.GetProperty("id").GetString()!;

    [Fact]
    public async Task SCR_I_001_Real_script_host_deploys_invokes_and_logs()
    {
        await using var node = await Node.StartAsync();
        var id = Guid.NewGuid();

        var deployment = await node.DeployAsync(id, 1, Basics);

        deployment.Handlers.Count.ShouldBe(5);
        node.Manager.State.ShouldBe(HostState.Ready);
        (await node.InvokeAsync(id, "export:add", "{\"a\":2,\"b\":40}")).Result.ShouldBe("42");
        (await node.InvokeAsync(id, EventOf(deployment), "{\"source\":\"door-7\"}")).Result.ShouldBe("1");
        (await node.InvokeAsync(id, "export:stored")).Result.ShouldBe("\"value of k\"");
        await Until(() => node.Logs.Contains("event door-7"));
        node.Calls.ShouldContain(c => c.Method == "storage.get" && c.Arguments == "[\"k\"]" && c.ScriptId == id);
    }

    [Fact]
    public async Task SCR_I_002_An_infinite_loop_is_interrupted_at_2_s_and_other_scripts_are_unaffected()
    {
        await using var node = await Node.StartAsync();
        var looping = Guid.NewGuid();
        var other = Guid.NewGuid();
        await node.DeployAsync(looping, 1, Basics);
        await node.DeployAsync(other, 1, Basics);

        var started = Stopwatch.GetTimestamp();
        var spin = node.InvokeAsync(looping, "export:spin");
        for (var i = 0; i < 20; i++)
        {
            var quick = Stopwatch.GetTimestamp();
            (await node.InvokeAsync(other, "export:add", "{\"a\":1,\"b\":1}")).Result.ShouldBe("2");
            Stopwatch.GetElapsedTime(quick).ShouldBeLessThan(TimeSpan.FromSeconds(1), "not blocked by the 2 s loop of the other isolate");
        }

        var result = await spin;
        var elapsed = Stopwatch.GetElapsedTime(started);
        result.Error!.Code.Value.ShouldBe(ScriptErrors.LimitCpu);
        elapsed.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromSeconds(1.9));
        elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5));
        (await node.InvokeAsync(looping, "export:add", "{\"a\":3,\"b\":3}")).Result.ShouldBe("6");
    }

    [Fact]
    public async Task SCR_I_003_A_memory_bomb_is_terminated_at_the_heap_limit_and_the_host_stays_up()
    {
        await using var node = await Node.StartAsync();
        var bomb = Guid.NewGuid();
        var other = Guid.NewGuid();
        await node.DeployAsync(bomb, 1, Basics);
        await node.DeployAsync(other, 1, Basics);

        var result = await node.InvokeAsync(bomb, "export:bomb");

        result.Error!.Code.Value.ShouldBe(ScriptErrors.LimitHeap);
        (await node.InvokeAsync(other, "export:add", "{\"a\":1,\"b\":2}")).Result.ShouldBe("3");
        await Until(() => node.Manager.GetState(bomb)!.Deployed);
        (await node.InvokeAsync(bomb, "export:add", "{\"a\":1,\"b\":2}")).Result.ShouldBe("3");
        node.Launcher.Launches.ShouldBe(1);
    }

    [Fact]
    public async Task SCR_I_004_A_killed_host_is_restarted_scripts_redeployed_and_buffered_events_delivered()
    {
        await using var node = await Node.StartAsync();
        var id = Guid.NewGuid();
        var deployment = await node.DeployAsync(id, 1, Basics);
        (await node.InvokeAsync(id, EventOf(deployment), "{\"source\":\"a\"}")).Result.ShouldBe("1");

        node.Launcher.Last!.Kill();
        await Until(() => node.Manager.State != HostState.Ready);
        var buffered = Enumerable.Range(0, 3).Select(i => node.InvokeAsync(id, EventOf(deployment), $"{{\"source\":\"b{i}\"}}")).ToList();

        var results = await Task.WhenAll(buffered);
        results.Select(r => r.Result).ShouldBe(["1", "2", "3"]);
        node.Launcher.Launches.ShouldBe(2);
        node.Manager.State.ShouldBe(HostState.Ready);
        node.Manager.GetState(id)!.Deployed.ShouldBeTrue();
    }

    [Fact]
    public async Task SCR_I_005_Forced_door_script_moves_cameras_and_raises_an_alarm_within_its_rights()
    {
        // The gateway (T8.04) is played by a dispatcher with the rights of the script identity: camera cam-2 is out of its scope.
        await using var node = await Node.StartAsync(call => call.Method switch
        {
            "devices.get" => "{\"id\":\"door-7\",\"name\":\"Lobby door\"}",
            "devices.linked" => "[\"cam-1\",\"cam-2\"]",
            "commands.send" when call.Arguments.Contains("cam-2", StringComparison.Ordinal) => Error.Forbidden("scr.api.forbidden"),
            "commands.send" => "{\"status\":\"accepted\"}",
            "alarms.raise" => "{\"id\":\"alarm-1\"}",
            _ => Error.Create(ErrorKind.Unprocessable, ScriptErrors.ApiUnknownMethod),
        });
        var id = Guid.NewGuid();
        var deployment = await node.DeployAsync(id, 1, """
            import { on, devices, commands, alarms, log } from "watchpoint";
            on.event({ path: "doorPosition.forced" }, async (e) => {
              const door = await devices.get(e.source);
              const cams = await devices.linked(door.id, "camera-for");
              const moved = [];
              for (const cam of cams) {
                try { await commands.send(cam, "ptz.gotoPreset", { preset: "door" }); moved.push(cam); }
                catch (err) { log.warn(cam + " " + err.code); }
              }
              const alarm = await alarms.raise({ title: `Forced: ${door.name}`, priority: 800, source: door.id });
              return { moved, alarm: alarm.id };
            });
            """);

        var result = await node.InvokeAsync(id, EventOf(deployment), "{\"source\":\"door-7\",\"path\":\"doorPosition.forced\"}");

        result.Result.ShouldBe("{\"moved\":[\"cam-1\"],\"alarm\":\"alarm-1\"}");
        node.Calls.Select(c => c.Method).ShouldBe(["devices.get", "devices.linked", "commands.send", "commands.send", "alarms.raise"]);
        node.Calls.Single(c => c.Method == "alarms.raise").Arguments.ShouldBe("[{\"title\":\"Forced: Lobby door\",\"priority\":800,\"source\":\"door-7\"}]");
        await Until(() => node.Logs.Contains("cam-2 scr.api.forbidden"));
    }

    [Fact]
    public async Task SCR_I_006_Load_100_scripts_at_50_events_per_second_keeps_p99_under_50_ms()
    {
        await using var node = await Node.StartAsync();
        var scripts = Enumerable.Range(0, 100).Select(_ => Guid.NewGuid()).ToList();
        foreach (var id in scripts)
        {
            await node.DeployAsync(id, 1, Basics);
        }

        // 1 s of warm-up (JIT, V8 lazy compilation), then 5 s measured: steady-state latency from the node's call to its result.
        var latencies = new ConcurrentBag<double>();
        var runs = new List<Task>();
        var start = Stopwatch.GetTimestamp();
        var period = TimeSpan.FromMilliseconds(20);
        var warmUp = TimeSpan.FromSeconds(1);
        var duration = TimeSpan.FromSeconds(6);
        for (var tick = 0; tick < duration / period; tick++)
        {
            var due = period * tick;
            var wait = due - Stopwatch.GetElapsedTime(start);
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, TimeProvider.System, TestContext.Current.CancellationToken);
            }

            var measured = due >= warmUp;
            foreach (var id in scripts)
            {
                runs.Add(Measure(id, measured));
            }
        }

        await Task.WhenAll(runs).WaitAsync(_wait, TestContext.Current.CancellationToken);
        var sorted = latencies.Order().ToArray();
        sorted.Length.ShouldBe(25_000);
        var p99 = sorted[(int)(sorted.Length * 0.99) - 1];
        p99.ShouldBeLessThan(50, $"p50 {sorted[sorted.Length / 2]:0.0} ms, p99 {p99:0.0} ms, max {sorted[^1]:0.0} ms");

        async Task Measure(Guid id, bool measured)
        {
            var sent = Stopwatch.GetTimestamp();
            var result = await node.InvokeAsync(id, "export:add", "{\"a\":1,\"b\":2}");
            if (measured)
            {
                latencies.Add(Stopwatch.GetElapsedTime(sent).TotalMilliseconds);
            }

            result.IsSuccess.ShouldBeTrue();
        }
    }

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + _wait;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("The condition did not hold in time.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System);
        }
    }

    /// <summary>A node's scripting with the real script host process.</summary>
    private sealed class Node : IAsyncDisposable, IScriptApiDispatcher, IScriptObserver, IScriptingLicence
    {
        private readonly Func<ScriptApiCall, Result<string>> _api;
        private ScriptHostServer? _server;

        private Node(Func<ScriptApiCall, Result<string>> api)
        {
            _api = api;
            Launcher = new CountingLauncher(HostProcessLaunchers.ForMachine(new HostingOptions(), NullLogger.Instance));
            Manager = new ScriptHostManager(new ScriptingOptions(), Launcher, ScriptHostServer.DefaultEndpoint(string.Empty), this, this, [this], TimeProvider.System, NullLogger.Instance);
        }

        public CountingLauncher Launcher { get; }

        public ScriptHostManager Manager { get; }

        public ConcurrentQueue<ScriptApiCall> Calls { get; } = new();

        public ConcurrentQueue<string> Logs { get; } = new();

        public bool IsScriptingLicensed => true;

        public static async Task<Node> StartAsync(Func<ScriptApiCall, Result<string>>? api = null)
        {
            var node = new Node(api ?? (call => call.Method == "storage.get" ? "\"value of k\"" : "null"));
            node._server = new ScriptHostServer(node.Manager, NullLoggerFactory.Instance);
            await node._server.StartAsync(CancellationToken.None);
            return node;
        }

        public async Task<ScriptDeployment> DeployAsync(Guid id, long version, string main)
        {
            var script = new ScriptDocument(id, "it-" + id.ToString("N")[..6], version, "main.js", [new ScriptModuleSource("main.js", main)]);
            var result = await Manager.DeployAsync(script, CancellationToken.None).WaitAsync(_wait);
            return result.IsSuccess ? result.Value : throw new InvalidOperationException(result.Error.Code.Value + " " + result.Error.DeveloperDetail);
        }

        public Task<ScriptInvocationResult> InvokeAsync(Guid id, string handler, string payload = "null") =>
            Manager.InvokeAsync(new ScriptInvocation(id, handler, payload, DateTimeOffset.UtcNow), CancellationToken.None).WaitAsync(_wait);

        public Task<Result<string>> DispatchAsync(ScriptApiCall apiCall, CancellationToken ct)
        {
            Calls.Enqueue(apiCall);
            return Task.FromResult(_api(apiCall));
        }

        public void OnLog(Guid scriptId, string invocationId, int level, string message) => Logs.Enqueue(message);

        public async ValueTask DisposeAsync()
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            if (_server is not null)
            {
                await _server.StopAsync(stop.Token);
                await _server.DisposeAsync();
            }
        }
    }

    /// <summary>Counts launches and keeps the last process (to kill it).</summary>
    private sealed class CountingLauncher(IHostProcessLauncher inner) : IHostProcessLauncher
    {
        private int _launches;

        public int Launches => Volatile.Read(ref _launches);

        public ISupervisedHostProcess? Last { get; private set; }

        public ISupervisedHostProcess Launch(HostProcessStart start)
        {
            Interlocked.Increment(ref _launches);
            return Last = inner.Launch(start);
        }
    }
}

/// <summary>The script host process tests run alone (no other test competes for the CPU).</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SerialScriptHost
{
    public const string Name = "Script host process";
}
