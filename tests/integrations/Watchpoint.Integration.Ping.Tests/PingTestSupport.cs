using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Watchpoint.Integration.Ping.Checks;
using Watchpoint.Integration.Testing.Fakes;
using Watchpoint.Integration.Testing.Logging;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Values;
using Xunit;

namespace Watchpoint.Integration.Ping.Tests;

/// <summary>A check whose results the test scripts, per target id.</summary>
internal sealed class ScriptedCheck : ITargetCheck
{
    private readonly ConcurrentDictionary<string, ConcurrentQueue<CheckResult>> _results = new(StringComparer.Ordinal);
    private int _running;
    private int _maxRunning;

    public CheckResult Default { get; set; } = Ok(5);

    public List<string> Calls { get; } = [];

    public TaskCompletionSource? Block { get; set; }

    public int MaxRunning => Volatile.Read(ref _maxRunning);

    public static CheckResult Ok(double ms, double? loss = null) => new(true, ms, loss, null, null, null, null, ms);

    public static CheckResult Fail(string error = "timeout") => CheckResult.Failed(error, 1, 100);

    public void Enqueue(string id, params CheckResult[] results)
    {
        var queue = _results.GetOrAdd(id, _ => new ConcurrentQueue<CheckResult>());
        foreach (var result in results)
        {
            queue.Enqueue(result);
        }
    }

    public async ValueTask<CheckResult> RunAsync(PingTarget target, CancellationToken ct)
    {
        lock (Calls)
        {
            Calls.Add(target.Id);
        }

        var running = Interlocked.Increment(ref _running);
        int seen;
        while (running > (seen = Volatile.Read(ref _maxRunning)) && Interlocked.CompareExchange(ref _maxRunning, running, seen) != seen)
        {
        }

        try
        {
            if (Block is { } block)
            {
                await block.Task.WaitAsync(ct);
            }

            return _results.TryGetValue(target.Id, out var queue) && queue.TryDequeue(out var result) ? result : Default;
        }
        finally
        {
            Interlocked.Decrement(ref _running);
        }
    }
}

/// <summary>A scripted echo sender and resolver.</summary>
internal sealed class FakeEcho : IEchoSender, IHostResolver
{
    public Queue<EchoReply> Replies { get; } = new();

    public bool NotPermitted { get; set; }

    public Dictionary<string, IPAddress[]> Hosts { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<int?> Ttls { get; } = [];

    public Func<int, EchoReply>? Hops { get; set; }

    public ValueTask<EchoReply> SendAsync(IPAddress address, TimeSpan timeout, int? ttl, CancellationToken ct)
    {
        Ttls.Add(ttl);
        if (NotPermitted)
        {
            return ValueTask.FromResult(new EchoReply(false, 0, NotPermitted: true));
        }

        if (ttl is { } hop && Hops is { } trace)
        {
            return ValueTask.FromResult(trace(hop));
        }

        return ValueTask.FromResult(Replies.Count > 0 ? Replies.Dequeue() : new EchoReply(true, 1, From: address));
    }

    public ValueTask<IPAddress[]> ResolveAsync(string host, CancellationToken ct) =>
        Hosts.TryGetValue(host, out var addresses)
            ? ValueTask.FromResult(addresses)
            : ValueTask.FromException<IPAddress[]>(new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.HostNotFound));
}

/// <summary>Builds connectors with scripted checks over the SDK test context.</summary>
internal sealed class PingHarness : IAsyncDisposable
{
    private PingHarness(PingConnector connector, TestConnectorContext context, ScriptedCheck check, FakeEcho echo, TestLogCollector logs)
    {
        Logs = logs;
        Connector = connector;
        Context = context;
        Check = check;
        Echo = echo;
    }

    public PingConnector Connector { get; }

    public TestLogCollector Logs { get; }

    public TestConnectorContext Context { get; }

    public ScriptedCheck Check { get; }

    public FakeEcho Echo { get; }

    public static async Task<PingHarness> CreateAsync(object settings, string? storedInventoryHash = null, int gate = 4,
        Func<TestConnectorContext, ScriptedCheck, FakeEcho, PingCheckSet>? checks = null, IReadOnlyDictionary<string, string>? secrets = null)
    {
        var check = new ScriptedCheck();
        var echo = new FakeEcho();
        var logs = new TestLogCollector();
        var context = new TestConnectorContext(Settings(settings), TestTime.CreateProvider(), secrets, new TestLoggerFactory(logs))
        {
            Gate = new TestRequestGate(gate),
        };
        var connector = new PingConnector(_ => checks?.Invoke(context, check, echo)
            ?? new PingCheckSet { Icmp = check, Tcp = check, Http = check, Echo = echo, Resolver = echo });
        if (storedInventoryHash is not null)
        {
            await context.Store.SetAsync(PingConnector.InventoryHashKey, System.Text.Encoding.UTF8.GetBytes(storedInventoryHash), CancellationToken.None);
        }

        var result = await connector.InitializeAsync(context, CancellationToken.None);
        if (!result.IsSuccess)
        {
            throw new InvalidOperationException(result.Error.Code.Value);
        }

        return new PingHarness(connector, context, check, echo, logs);
    }

    public static JsonElement Settings(object settings) => settings as JsonElement? ?? JsonSerializer.SerializeToElement(settings);

    public async Task StartAsync()
    {
        await Connector.StartAsync(CancellationToken.None);
        await Eventually(() => Context.Scheduler.Jobs.Count > 0 || Connector.Settings.Targets.Count == 0);
        await Eventually(() => Context.Sink.DeviceHealths.Count >= Connector.Settings.Targets.Count);
    }

    /// <summary>Advances the clock by <paramref name="delta"/> and runs the polling jobs (a round starts).</summary>
    public async Task RoundAsync(TimeSpan delta) => await Context.Scheduler.TriggerAsync(delta);

    /// <summary>Advances the clock without starting a round (spread checks become due).</summary>
    public void Advance(TimeSpan delta) => Context.FakeTime.Advance(delta);

    public IReadOnlyList<WpValue> Values(string id, string path) =>
        [.. Context.Sink.Properties.Where(p => p.Device.NativeId == id && p.PropertyPath == path).Select(p => p.Value)];

    public IReadOnlyList<string> Events(string id) =>
        [.. Context.Sink.Events.Where(e => e.Device.NativeId == id).Select(e => e.EventPath)];

    public static async Task Eventually(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException("Condition not met in time.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(10), TimeProvider.System, TestContext.Current.CancellationToken);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Connector.DisposeAsync();
        Context.Dispose();
    }
}
