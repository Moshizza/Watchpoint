using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Shouldly;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Engine;
using Watchpoint.Automations.Internal.Storage;
using Watchpoint.Automations.Internal.Triggers;
using Watchpoint.Commands.Contracts;
using Watchpoint.Commands.Internal;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Time;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Testing.Logging;

namespace Watchpoint.Automations.Tests;

/// <summary>The three streams the engine uses, in memory: every node of a test shares them.</summary>
internal sealed class FakeLog(TimeProvider time) : IEventLogWriter, IEventLogReader, ILogConsumerFactory, IEventLogIdentity
{
    private readonly Lock _gate = new();
    private readonly Dictionary<LogStream, List<LogRecord>> _streams = Enum.GetValues<LogStream>().ToDictionary(s => s, _ => new List<LogRecord>());
    private readonly Dictionary<LogStream, (int Generation, DateTimeOffset? At)> _replaced = [];
    private readonly Dictionary<LogStream, long> _last = Enum.GetValues<LogStream>().ToDictionary(s => s, _ => 0L);

    public bool Down { get; set; }

    public IReadOnlyList<LogReplacement> Unacknowledged => [];

    public List<LogRecord> Of(LogStream stream)
    {
        lock (_gate)
        {
            return [.. _streams[stream]];
        }
    }

    public List<string> Kinds() => [.. Of(LogStream.Aut).Select(r => r.Envelope.Kind["automation.".Length..]).Where(k => k != "requestsRead")];

    public long Append(LogStream stream, LogEnvelope record)
    {
        if (Down)
        {
            throw new PipelineException(PipelineErrors.LogUnavailable("test"));
        }

        record.Validate(stream).IsSuccess.ShouldBeTrue();
        lock (_gate)
        {
            if (_streams[stream].Find(r => r.Envelope.Id == record.Id) is { } known)
            {
                return known.Sequence;
            }

            _streams[stream].Add(new LogRecord(++_last[stream], record));
            return _last[stream];
        }
    }

    /// <summary>Retention: the records are gone, their numbers are not used again.</summary>
    public void DropAll(LogStream stream)
    {
        lock (_gate)
        {
            _streams[stream].Clear();
        }
    }

    /// <summary>Another stream takes the place of this one, with the first records of the old one, as from a backup.</summary>
    public void Replace(LogStream stream, int keep)
    {
        lock (_gate)
        {
            _streams[stream] = [.. _streams[stream].Take(keep)];
            _last[stream] = _streams[stream].Count;
            _replaced[stream] = (Generation(stream) + 1, time.GetUtcNow());
        }
    }

    public ValueTask<IReadOnlyList<long>> AppendAsync(IReadOnlyList<LogEnvelope> records, CancellationToken ct) => new([.. records.Select(r => Append(LogStream.Log, r))]);

    public ValueTask<long> AppendGlobalAsync(LogStream stream, LogEnvelope record, CancellationToken ct) => new(Append(stream, record));

    public async IAsyncEnumerable<LogRecord> ReadGlobalAsync(LogStream stream, long fromSequence, [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.Yield();
        foreach (var record in Of(stream).Where(r => r.Sequence >= fromSequence))
        {
            yield return record;
        }
    }

    public ValueTask<long> GetLastSequenceAsync(CancellationToken ct) => new(_last[LogStream.Log]);

    public ValueTask<long> GetFirstAvailableSequenceAsync(CancellationToken ct) => throw new NotSupportedException();

    public ValueTask<LogStreamEnd?> GetEndAsync(LogStream stream, CancellationToken ct) => new(new LogStreamEnd(1, _last[stream]));

    public IAsyncEnumerable<LogRecord> ReadPartitionAsync(int partition, long fromSequence, CancellationToken ct) => throw new NotSupportedException();

    public IAsyncEnumerable<LogRecord> ReadPartitionsAsync(IReadOnlySet<int> partitions, long fromSequence, CancellationToken ct) => throw new NotSupportedException();

    public ILogConsumer CreateDurable(string name, LogStream stream, IReadOnlyList<string> kindFilter, LogConsumerOptions options) => throw new NotSupportedException();

    public async IAsyncEnumerable<LogFollowerBatch> FollowAsync(LogStream stream, IReadOnlyList<string> kindFilter, long? fromSequence, int maxBatch, TimeSpan pollInterval,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var next = fromSequence ?? (_last[stream] + 1);
        yield return new LogFollowerBatch([], next - 1);
        while (true)
        {
            var end = _last[stream];
            if (next <= end)
            {
                yield return new LogFollowerBatch([.. Of(stream).Where(r => r.Sequence >= next && r.Sequence <= end && kindFilter.Contains(r.Envelope.Kind))], end);
                next = end + 1;
            }

            await Task.Delay(pollInterval, time, ct);
        }
    }

    public Task StartWatchingAsync(CancellationToken ct) => Task.CompletedTask;

    public Task StopWatchingAsync() => Task.CompletedTask;

    public int Generation(LogStream stream) => _replaced.GetValueOrDefault(stream).Generation;

    public long? Stream(LogStream stream) => Generation(stream);

    public long ResumeFrom(LogStream stream) => 1;

    public DateTimeOffset? ReplacedAt(LogStream stream) => _replaced.GetValueOrDefault(stream).At;

    public ValueTask<int> CheckAsync(LogStream stream, LogAnchor? seen, CancellationToken ct) => new(Generation(stream));

    public Task<bool> AcknowledgeAsync(string stream, int generation, string by, CancellationToken ct) => throw new NotSupportedException();
}

/// <summary>The stored snapshot, kept as text as the database does.</summary>
internal sealed class FakeSnapshots : IEngineSnapshotStore
{
    public string? Stored { get; set; }

    public Task<EngineSnapshot?> LoadAsync(CancellationToken ct) =>
        Task.FromResult(Stored is null ? null : JsonSerializer.Deserialize(Stored, AutomationRecords.Info<EngineSnapshot>()));

    public Task SaveAsync(EngineSnapshot snapshot, CancellationToken ct)
    {
        Stored = JsonSerializer.Serialize(snapshot, AutomationRecords.Info<EngineSnapshot>());
        return Task.CompletedTask;
    }
}

/// <summary>The log and the clock of one node.</summary>
internal sealed record NodeLog(IEventLogWriter Writer, IEventLogReader Reader, ILogConsumerFactory Consumers, IEventLogIdentity Identity, ILogRecordTypeRegistry Records, TimeProvider Time);

/// <summary>A node that can run the automations of a <see cref="Harness"/>.</summary>
internal sealed class EngineNode : IAutomationReports, IAsyncDisposable
{
    private readonly LoggerFactory _loggers;
    private readonly AutomationMetrics _metrics;
    private readonly AutomationCatalog _catalog;
    private readonly AutomationEngine _engine;
    private CancellationTokenSource? _lease;
    private readonly TimeProvider _time;
    private Task _running = Task.CompletedTask;
    private Task _following = Task.CompletedTask;

    private EngineNode(EngineSite site, AutomationsOptions? options, NodeLog? own = null)
    {
        var h = site.Harness;
        var log = own ?? new NodeLog(site.Log, site.Log, site.Log, site.Log, h.Records, h.Time);
        _time = log.Time;
        _loggers = new LoggerFactory([Logs]);
        _metrics = new AutomationMetrics(Store);

        // Its own, as on another machine: what the first node had in memory is not there.
        _catalog = new AutomationCatalog(h.Store, h.Compiler, _loggers.CreateLogger<AutomationCatalog>());
        Journal = new RunJournal(Store, log.Writer, log.Reader, log.Records, log.Identity, site.Snapshots, _time, _loggers.CreateLogger<RunJournal>());
        _engine = new AutomationEngine(Store, Journal, _catalog, h.Store, h.Identities, () => h.Commands, log.Consumers, log.Reader, log.Records, log.Identity, h.Calendars, new SiteZone(h.Registry), h.Devices,
            options ?? new AutomationsOptions(), _metrics, this, _time, _loggers.CreateLogger<AutomationEngine>());
    }

    public static async Task<EngineNode> CreateAsync(EngineSite site, AutomationsOptions? options = null, NodeLog? log = null)
    {
        var node = new EngineNode(site, options, log);
        await node.ReloadAsync();
        return node;
    }

    /// <summary>The service of this node, for a lease of a real cluster.</summary>
    public AutomationService Service(ILeaseGate gate) => new(Journal, _engine, gate, _time, _loggers.CreateLogger<AutomationService>());

    public LogCollector Logs { get; } = new();

    public RunStore Store { get; } = new();

    public RunJournal Journal { get; }

    public List<(int Runs, IReadOnlyList<string> Names)> Interrupted { get; } = [];

    /// <summary>What the node learns of a publish.</summary>
    public Task ReloadAsync() => _catalog.LoadAsync(Harness.Ct);

    public void TakeLease()
    {
        _lease = new CancellationTokenSource();
        _running = Task.Run(() => _engine.RunAsync(_lease.Token));
        _following = Task.Run(() => FollowAsync(_lease.Token));
    }

    /// <summary>The node dies: nothing more is written.</summary>
    public async Task<Exception?> StopAsync()
    {
        await _lease!.CancelAsync();
        await _following.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        try
        {
            await _running;
            return null;
        }
        catch (Exception ex)
        {
            return ex is OperationCanceledException ? null : ex;
        }
    }

    /// <summary>Every node reads what others write, as <see cref="AutomationService"/> does.</summary>
    private async Task FollowAsync(CancellationToken ct)
    {
        while (true)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500), _time, ct);
            await Journal.CatchUpAsync(ct);
        }
    }

    /// <summary>What ended the engine by itself.</summary>
    public Task Running => _running;

    public ValueTask RunsInterruptedAsync(int runs, IReadOnlyList<string> automations, CancellationToken ct)
    {
        Interrupted.Add((runs, automations));
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (_lease is not null)
        {
            await StopAsync();
        }

        Journal.Dispose();
        _catalog.Dispose();
        _metrics.Dispose();
        _loggers.Dispose();
    }
}

/// <summary>A site whose automations run: the log, the command service and the clock.</summary>
internal sealed class EngineSite : IDisposable
{
    private static readonly TimeSpan _small = TimeSpan.FromMilliseconds(20);
    private readonly CommandRecordCodec _codec;
    private readonly Dictionary<string, CommandAccepted> _byKey = [];

    public EngineSite()
    {
        Log = new FakeLog(Harness.Time);
        _codec = new CommandRecordCodec(Harness.Records);
        Harness.Commands.OnRequest = r => Task.FromResult(Take(r));
    }

    public Harness Harness { get; } = new();

    public FakeLog Log { get; }

    public FakeSnapshots Snapshots { get; } = new();

    /// <summary>Gets or sets what the devices do with a command; <see langword="null"/>: they do not answer.</summary>
    public string? Answer { get; set; } = CommandRecordKinds.Succeeded;

    /// <summary>The commands the service took, without repeats.</summary>
    public List<CommandRequest> Taken { get; } = [];

    /// <summary>Takes a request as the command service does: the same key gives the same command.</summary>
    public Result<CommandAccepted> Take(CommandRequest request)
    {
        lock (_byKey)
        {
            if (_byKey.TryGetValue(request.ClientCommandId!, out var known))
            {
                return known;
            }

            Taken.Add(request);
            var id = CommandId.New();
            List<DeviceId> targets = request.Target is CommandTargetSpec.Device one ? [one.Id] : [Harness.DoorA1, Harness.DoorA2];
            var group = request.Target is not CommandTargetSpec.Device;
            if (group)
            {
                var now = Harness.Time.GetUtcNow();
                Log.Append(LogStream.Sys, new LogEnvelope(Guid.CreateVersion7(now), CommandGroupRecordKinds.Requested, now, null, 0, null, null, RecordOrigin.System, RecordCorrelation.None,
                    Harness.Records.SerializeBody(CommandGroupRecordKinds.Requested,
                        new CommandGroupRequestedBody(id, request.Path, request.Arguments, request.Issuer, targets.Count, targets, null, request.ClientCommandId))));
            }

            foreach (var target in targets)
            {
                var command = new Command
                {
                    Id = group ? CommandId.New() : id,
                    ClientCommandId = group ? null : request.ClientCommandId,
                    GroupId = group ? id : null,
                    Target = target,
                    Path = request.Path,
                    Arguments = new Dictionary<string, WpValue>(),
                    Issuer = request.Issuer,
                    EffectiveRisk = Model.Contracts.Risk.Normal,
                    Priority = CommandPriority.Normal,
                    Timeout = TimeSpan.FromSeconds(10),
                    ExpiresAt = Harness.Time.GetUtcNow().AddMinutes(5),
                    State = CommandState.Requested,
                    RequestedAt = Harness.Time.GetUtcNow(),
                    Correlation = request.Correlation!,
                };
                Harness.Commands.Known[command.Id] = command;
                Log.Append(LogStream.Log, _codec.Envelope(CommandRecordKinds.Requested, command, command, command.RequestedAt));
                if (Answer is { } kind)
                {
                    Ends(command, kind);
                }
            }

            return _byKey[request.ClientCommandId!] = new CommandAccepted(id, group, CommandState.Queued, targets.Count);
        }
    }

    /// <summary>The devices answer after all.</summary>
    public void AnswerAll(string kind)
    {
        foreach (var command in Harness.Commands.Known.Values)
        {
            Ends(command, kind);
        }
    }

    private void Ends(Command command, string kind) => Log.Append(LogStream.Log, kind == CommandRecordKinds.Succeeded
        ? _codec.Envelope(kind, command, new CommandSucceededBody(command.Id, 5), Harness.Time.GetUtcNow())
        : _codec.Envelope(kind, command, new CommandIdBody(command.Id), Harness.Time.GetUtcNow()));

    /// <summary>An automation with one command and one to a single door after it, both short to read in a log.</summary>
    public Task<AutomationId> PublishAsync(Action<JsonObject>? change = null, string key = "doors", AutomationId? replaces = null)
    {
        var document = JsonNode.Parse($$$"""
            {
              "key": "auto-{{{key}}}", "name": { "default": "{{{key}}}" }, "identity": "{{{Harness.Robot.Value}}}",
              "trigger": { "kind": "event", "events": ["doorPosition.forced"], "scope": { "types": ["ac.door"] } },
              "concurrency": { "policy": "parallel" },
              "nodes": [
                { "id": "all", "type": "command", "target": { "selector": { "types": ["ac.door"], "locationsSubtree": ["{{{Harness.BuildingA.Value}}}"] } },
                  "command": "doorMode.setMode", "arguments": { "mode": "unlocked" }, "await": "completed", "timeout": "PT10M" },
                { "id": "one", "type": "command", "target": { "deviceId": "{{trigger.device}}" }, "command": "doorMode.setMode", "arguments": { "mode": "unlocked" },
                  "await": "completed", "timeout": "PT10M" }
              ],
              "edges": [ { "from": "all", "to": "one" } ],
              "limits": { "maxStartAge": "PT15M", "maxStartsPerMinute": 600 }
            }
            """)!.AsObject();
        change?.Invoke(document);
        return Harness.PublishAsync(document, replaces);
    }

    /// <summary>Something asks for a run now.</summary>
    public AutomationRunId Request(AutomationId automation, AutomationRunId? cause = null, DateTimeOffset? at = null, DeviceId? device = null)
    {
        var door = device ?? Harness.DoorA1;
        var now = at ?? Harness.Time.GetUtcNow();
        var run = AutomationRunId.From(Guid.CreateVersion7(now));
        Log.Append(LogStream.Log, new LogEnvelope(run.Value, AutomationRecords.StartRequested, now, null, Partitioning.Of(door), door, null, RecordOrigin.System, new RecordCorrelation(AutomationRun: run),
            Harness.Records.SerializeBody(AutomationRecords.StartRequested, new StartRequestedBody(automation, Harness.Store.Rows[automation.Value].Version, now,
                new Dictionary<string, WpValue> { ["device"] = WpValue.String(door.Value.ToString()) }, cause))));
        return run;
    }

    /// <summary>The bodies of a kind of record of the runs.</summary>
    public List<T> Bodies<T>(string kind) => [.. Log.Of(LogStream.Aut).Where(r => r.Envelope.Kind == kind).Select(r => r.BodyAs<T>(Harness.Records))];

    public List<string> Skipped() => [.. Bodies<StartSkippedBody>(AutomationRecords.StartSkipped).Select(s => s.Count == 1 ? s.Reason : $"{s.Reason} x{s.Count}")];

    public List<string> Ended() => [.. Bodies<RunFinishedBody>(AutomationRecords.RunFinished).Select(f => f.Error is null ? $"{f.Status}" : $"{f.Status} {f.Error}")];

    /// <summary>
    /// Lets time go by until something holds. The clock goes in small steps, each with a little real time for the engines to react, and the time limits of
    /// <see cref="PublishAsync"/> are long: a machine that stalls for some seconds does not make anything late.
    /// </summary>
    public async Task UntilAsync(Func<bool> holds, string because, TimeSpan? step = null)
    {
        var started = TimeProvider.System.GetTimestamp();
        while (!holds())
        {
            TimeProvider.System.GetElapsedTime(started).ShouldBeLessThan(TimeSpan.FromSeconds(60), $"{because}; records: {string.Join(", ", Log.Kinds())}");
            await StepAsync(step ?? _small);
        }
    }

    /// <summary>Lets time go by, in steps of a second.</summary>
    public async Task PassAsync(TimeSpan time)
    {
        for (var end = Harness.Time.GetUtcNow() + time; Harness.Time.GetUtcNow() < end;)
        {
            await StepAsync(TimeSpan.FromSeconds(1));
        }
    }

    private async Task StepAsync(TimeSpan step)
    {
        Harness.Time.Advance(step);
        await Task.Delay(TimeSpan.FromMilliseconds(3), TimeProvider.System, Harness.Ct);
    }

    public void Dispose() => Harness.Dispose();
}
