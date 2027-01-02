using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Watchpoint.History.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Json;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Pipeline;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Scripting.Contracts;
using Watchpoint.Scripting.Internal.Gateway;
using Watchpoint.Scripting.Internal.Triggers;
using Watchpoint.Scripting.Tests.Gateway;
using Xunit;

namespace Watchpoint.Scripting.Tests.Triggers;

/// <summary>The triggers over the small site of the gateway, with a script host that only keeps what it is asked.</summary>
internal sealed class TriggerHarness : IDisposable
{
    private readonly ScriptingMetrics _metrics = new();
    private readonly ServiceProvider _pipeline;
    private long _sequence;

    public TriggerHarness(IScriptHost? host = null, TriggerTable? table = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWatchpointPipeline(new ConfigurationBuilder().Build());
        _pipeline = services.BuildServiceProvider();
        Records = _pipeline.GetRequiredService<ILogRecordTypeRegistry>();
        var options = WatchpointJson.Create(JsonProfile.Log, new DefaultJsonTypeInfoResolver());
        Records.Register(HistoryRecordKinds.SysEvent, 1, (JsonTypeInfo<SysEventBody>)options.GetTypeInfo(typeof(SysEventBody)));
        foreach (var kind in new[] { "alarm.raised", "alarm.closed" })
        {
            Records.Register(kind, 1, (JsonTypeInfo<AlarmTransitionBody>)options.GetTypeInfo(typeof(AlarmTransitionBody)));
        }

        Table = table ?? new TriggerTable(new ScriptSchemas(), TableLog);
        Calls = new TriggerCalls(host ?? Host, _metrics, Site.Time, CallLog);
        var names = new SiteNames(Site.Registry);
        Matcher = new TriggerMatcher(Table, Calls, Records, Site.Registry, names, new Selectors(names, Site.Types), new PersonalData(Site.Types), Site.Users, Site.Rights, Site.Alarms,
            Site.Commands, new FakeTitles(), new ScriptErrorTexts(), Site.Time, MatchLog);
    }

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public SiteHarness Site { get; } = new();

    public KeepingHost Host { get; } = new();

    public ILogRecordTypeRegistry Records { get; }

    public TriggerTable Table { get; }

    public TriggerCalls Calls { get; }

    public TriggerMatcher Matcher { get; }

    public FakeLogger<TriggerTable> TableLog { get; } = new();

    public FakeLogger<TriggerCalls> CallLog { get; } = new();

    public FakeLogger<TriggerMatcher> MatchLog { get; } = new();

    /// <summary>A script with one handler for each registration, whose id is its number.</summary>
    public ScriptDocument Script(params (string Kind, object Filter)[] registrations) => Script(new ScriptLimits(), null, registrations);

    public ScriptDocument Script(ScriptLimits limits, TimeSpan? skipStaleAfter, params (string Kind, object Filter)[] registrations)
    {
        var id = Guid.NewGuid();
        var script = new ScriptDocument(id, "script-" + id.ToString("N")[..4], 1, "main.js", []) { Identity = Site.Robot, Limits = limits, SkipStaleAfter = skipStaleAfter };
        Table.Set(script, [.. registrations.Select((r, i) => JsonSerializer.Serialize(new { id = "h" + i, kind = r.Kind, args = new[] { r.Filter } }))]);
        return script;
    }

    public Task PropertyAsync(DeviceId device, string path, WpValue? before, WpValue now, Quality quality = Quality.Good, ScriptCause? cause = null) =>
        RecordAsync(RecordKinds.Property, new PropertyRecordBody(path, now, quality, before), device, cause);

    public Task EventAsync(DeviceId? device, string path, Dictionary<string, WpValue>? payload = null, ScriptCause? cause = null, bool replayed = false) => device is null
        ? RecordAsync(HistoryRecordKinds.SysEvent, new SysEventBody(path, payload ?? [], Severity.Warning, ["guest"]), null, cause)
        : RecordAsync(RecordKinds.Event, new EventRecordBody(path, payload ?? [], Severity.Alarm, replayed), device, cause);

    public Task RecordAsync<T>(string kind, T body, DeviceId? device, ScriptCause? cause = null, CommandId? command = null) =>
        Matcher.OnRecordAsync(Record(kind, body, device, cause, command), Ct);

    public LogRecord Record<T>(string kind, T body, DeviceId? device, ScriptCause? cause = null, CommandId? command = null) => new(++_sequence, new LogEnvelope(
        Guid.CreateVersion7(), kind, Site.Time.GetUtcNow(), null, 0, device, null, RecordOrigin.System, new RecordCorrelation(Command: command, Script: cause), Body(kind, body)));

    public void Dispose()
    {
        Site.Dispose();
        _metrics.Dispose();
        _pipeline.Dispose();
    }

    /// <summary>The kinds of commands are not registered here: only their envelope is read.</summary>
    private JsonElement Body<T>(string kind, T body) => kind.StartsWith("command.", StringComparison.Ordinal) ? JsonSerializer.SerializeToElement(new { }) : Records.SerializeBody(kind, body);
}

/// <summary>A script host that runs nothing: every call goes on until the test ends it.</summary>
internal sealed class KeepingHost : IScriptHost
{
    public Watchpoint.Integrations.Hosting.Contracts.HostState State => default;

    public ConcurrentQueue<(ScriptInvocation Call, TaskCompletionSource<ScriptInvocationResult> Done)> Invoked { get; } = new();

    /// <summary>What was started since the last look: the handler, what it was told, and the depth.</summary>
    public List<(string Handler, JsonElement Told, int Depth)> Take()
    {
        List<(string, JsonElement, int)> all = [];
        while (Invoked.TryDequeue(out var next))
        {
            all.Add((next.Call.HandlerId, JsonDocument.Parse(next.Call.Payload).RootElement, next.Call.Depth));
            next.Done.TrySetResult(new ScriptInvocationResult(ScriptInvocationOutcome.Succeeded, "null", null, 1, TimeSpan.Zero, TimeSpan.Zero));
        }

        return all;
    }

    public Task<ScriptInvocationResult> InvokeAsync(ScriptInvocation invocation, CancellationToken ct)
    {
        // Ended by the thread of the test: the next record finds the count as it is.
        var done = new TaskCompletionSource<ScriptInvocationResult>();
        Invoked.Enqueue((invocation, done));
        return done.Task;
    }

    public Task<Result<ScriptDeployment>> DeployAsync(ScriptDocument script, CancellationToken ct) => throw new NotSupportedException();

    public Task UndeployAsync(Guid scriptId, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> ResumeAsync(Guid scriptId, CancellationToken ct) => throw new NotSupportedException();

    public ScriptRuntimeState? GetState(Guid scriptId) => throw new NotSupportedException();
}

/// <summary>A log in memory: each reading is kept with what it asked for.</summary>
internal sealed class FakeLog : ILogConsumerFactory
{
    private readonly Lock _gate = new();
    private readonly List<LogRecord> _records = [];

    public ConcurrentQueue<(LogStream Stream, IReadOnlyList<string> Kinds, long? From)> Readings { get; } = new();

    private Exception? _fault;

    private event Action? Written;

    /// <summary>The reading that looks next ends with this.</summary>
    public void Fail(Exception fault)
    {
        Volatile.Write(ref _fault, fault);
        Written?.Invoke();
    }

    public void Write(LogRecord record)
    {
        lock (_gate)
        {
            _records.Add(record with { Sequence = _records.Count + 1 });
        }

        Written?.Invoke();
    }

    public async IAsyncEnumerable<LogFollowerBatch> FollowAsync(
        LogStream stream, IReadOnlyList<string> kindFilter, long? fromSequence, int maxBatch, TimeSpan pollInterval, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var news = Channel.CreateUnbounded<bool>();
        void Tell() => news.Writer.TryWrite(true);
        Written += Tell;
        try
        {
            long next;
            lock (_gate)
            {
                next = fromSequence ?? (_records.Count + 1);
            }

            yield return new LogFollowerBatch([], next - 1);
            Readings.Enqueue((stream, kindFilter, fromSequence));
            while (true)
            {
                if (Interlocked.Exchange(ref _fault, null) is { } fault)
                {
                    throw fault;
                }

                List<LogRecord> found;
                lock (_gate)
                {
                    found = [.. _records.Skip((int)next - 1)];
                }

                if (found.Count > 0)
                {
                    next += found.Count;
                    yield return new LogFollowerBatch([.. found.Where(r => kindFilter.Contains(r.Envelope.Kind) && (r.Envelope.Dev is null) == (stream == LogStream.Sys))], next - 1);
                }

                await news.Reader.ReadAsync(ct);
            }
        }
        finally
        {
            Written -= Tell;
        }
    }

    public ILogConsumer CreateDurable(string name, LogStream stream, IReadOnlyList<string> kindFilter, LogConsumerOptions options) => throw new NotSupportedException();
}
