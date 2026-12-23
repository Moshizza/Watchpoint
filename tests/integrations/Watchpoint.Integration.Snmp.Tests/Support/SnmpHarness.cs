using System.Text.Json;
using Watchpoint.Integration.Snmp.Transport;
using Watchpoint.Integration.Testing.Fakes;
using Watchpoint.Integration.Testing.Logging;
using Watchpoint.Kernel.Testing;
using Watchpoint.Kernel.Values;
using Xunit;

namespace Watchpoint.Integration.Snmp.Tests.Support;

/// <summary>A client over real UDP whose failures a test can force (time-outs need no clock).</summary>
internal sealed class ScriptedClient(ISnmpClient inner) : ISnmpClient
{
    public SnmpFailure? Fail { get; set; }

    public List<SnmpRequest> Sent { get; } = [];

    /// <summary>Gets or sets a gate each response waits for after the agent answered (a slow network).</summary>
    public Task? HoldResponses { get; set; }

    /// <summary>Gets the number of responses received from the agent, held ones included.</summary>
    public int Answered => Volatile.Read(ref _answered);

    public SnmpClientStats? Stats => inner.Stats;

    private int _answered;

    public ValueTask<SnmpResponse> SendAsync(AgentSession session, SnmpRequest request, CancellationToken ct)
    {
        lock (Sent)
        {
            Sent.Add(request);
        }

        return Fail is { } failure
            ? ValueTask.FromException<SnmpResponse>(new SnmpRequestException(failure, failure == SnmpFailure.Authentication ? "usmStatsWrongDigests" : "no response"))
            : ExchangeAsync(session, request, ct);
    }

    private async ValueTask<SnmpResponse> ExchangeAsync(AgentSession session, SnmpRequest request, CancellationToken ct)
    {
        var response = await inner.SendAsync(session, request, ct);
        Interlocked.Increment(ref _answered);
        if (HoldResponses is { } hold)
        {
            await hold.WaitAsync(ct);
        }

        return response;
    }
}

/// <summary>Builds connectors over the SDK test context, talking to <see cref="TestAgent"/> instances.</summary>
internal sealed class SnmpHarness : IAsyncDisposable
{
    private readonly UdpSnmpClient _udp;

    private SnmpHarness(SnmpConnector connector, TestConnectorContext context, ScriptedClient client, UdpSnmpClient udp, TestLogCollector logs)
    {
        Connector = connector;
        Context = context;
        Client = client;
        _udp = udp;
        Logs = logs;
    }

    public SnmpConnector Connector { get; }

    public TestConnectorContext Context { get; }

    public ScriptedClient Client { get; }

    public TestLogCollector Logs { get; }

    public static Dictionary<string, string> Public { get; } = new(StringComparer.Ordinal) { ["community:default"] = "public" };

    public static async Task<SnmpHarness> CreateAsync(object settings, IReadOnlyDictionary<string, string>? secrets = null,
        IReadOnlyDictionary<string, byte[]>? stored = null)
    {
        var logs = new TestLogCollector();
        var context = new TestConnectorContext(Settings(settings), TestTime.CreateProvider(), secrets ?? Public, new TestLoggerFactory(logs))
        {
            Gate = new TestRequestGate(4),
        };
        foreach (var (key, value) in stored ?? new Dictionary<string, byte[]>())
        {
            await context.Store.SetAsync(key, value, CancellationToken.None);
        }

        // Real UDP waits on the real clock: a lost datagram is sent again, instead of waiting for a clock the test does not advance.
        var udp = new UdpSnmpClient(TimeProvider.System);
        var client = new ScriptedClient(udp);
        var connector = new SnmpConnector(_ => client);
        var result = await connector.InitializeAsync(context, CancellationToken.None);
        if (!result.IsSuccess)
        {
            throw new InvalidOperationException(result.Error.Code.Value);
        }

        return new SnmpHarness(connector, context, client, udp, logs);
    }

    public static JsonElement Settings(object settings) => settings as JsonElement? ?? JsonSerializer.SerializeToElement(settings);

    public static object Agent(TestAgent agent, string id = "sw1", string[]? profiles = null, string version = "v2c", string credentials = "default") => new
    {
        id,
        address = "127.0.0.1",
        port = agent.Port,
        version,
        credentials,
        profiles = profiles ?? ["generic-mib2", "if-mib-ports"],
    };

    public async Task StartAsync()
    {
        await Connector.StartAsync(CancellationToken.None);
        await Eventually(() => Logs.WithEventId(5400).Any());
    }

    /// <summary>Advances the clock by <paramref name="delta"/> and runs the polling jobs (a round starts).</summary>
    public async Task RoundAsync(TimeSpan delta) => await Context.Scheduler.TriggerAsync(delta);

    /// <summary>Polls every agent now and waits for the reports; a poll already running (the one on connect) is not this one.</summary>
    public async Task PollAsync() =>
        await Connector.RefreshAsync(new Watchpoint.Integration.Abstractions.Model.RefreshScope(null, true), TestContext.Current.CancellationToken);

    /// <summary>Lets the inventory debounce elapse and waits for the report.</summary>
    public async Task FlushInventoryAsync(int expectedReports)
    {
        Context.FakeTime.Advance(SnmpConnector.InventoryDebounce);
        await Eventually(() => Context.Sink.InventoryChanges.Count >= expectedReports);
    }

    public IReadOnlyList<WpValue> Values(string id, string path) =>
        [.. Context.Sink.Properties.Where(p => p.Device.NativeId == id && p.PropertyPath == path).Select(p => p.Value)];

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
        await _udp.DisposeAsync();
        Context.Dispose();
    }
}
