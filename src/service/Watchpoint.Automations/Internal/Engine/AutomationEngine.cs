using System.Collections.Concurrent;
using System.Data.Common;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Compile;
using Watchpoint.Automations.Internal.Document;
using Watchpoint.Automations.Internal.Storage;
using Watchpoint.Automations.Internal.Triggers;
using Watchpoint.Commands.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Shutdown;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Automations.Internal.Engine;

/// <summary>
/// Runs the automations of the site while this node holds the lease (spec AUT §7): reads the start requests, decides which ones run, and goes through the steps of each
/// run. Everything is written to <c>WP_AUT</c> before it counts, so the next engine goes on where this one stopped and does nothing twice.
/// </summary>
/// <param name="store">The runs.</param>
/// <param name="journal">Their log.</param>
/// <param name="catalog">The automations.</param>
/// <param name="automations">The published versions.</param>
/// <param name="identities">What their identities may do.</param>
/// <param name="commands">Sends commands; asked for at the first use, because the command service needs the partitions and those their subscribers.</param>
/// <param name="consumers">Follows <c>WP_LOG</c>.</param>
/// <param name="reader">Reads the log.</param>
/// <param name="registry">The record kinds.</param>
/// <param name="log">Which log it is.</param>
/// <param name="calendars">The calendars.</param>
/// <param name="zone">The time zone of the site.</param>
/// <param name="devices">The devices that started the runs.</param>
/// <param name="options">The limits of the site.</param>
/// <param name="maintenance">Whether maintenance pauses automations.</param>
/// <param name="metrics">The metrics.</param>
/// <param name="reports">Tells the operators.</param>
/// <param name="effects">What steps do outside, commands aside; asked for at the first use, like the commands.</param>
/// <param name="cameras">The steps with cameras.</param>
/// <param name="time">The clock.</param>
/// <param name="logger">The logger.</param>
internal sealed class AutomationEngine(RunStore store, RunJournal journal, AutomationCatalog catalog, IAutomationStore automations, IdentityCheck identities, Func<ICommandService> commands,
    ILogConsumerFactory consumers, IEventLogReader reader, ILogRecordTypeRegistry registry, IEventLogIdentity log, IActiveCalendars calendars, SiteZone zone, TriggerDevice devices, AutomationsOptions options,
    IAutomationMaintenance maintenance, AutomationMetrics metrics, IAutomationReports reports, Func<IAutomationEffects> effects, CameraSteps cameras, TimeProvider time, ILogger<AutomationEngine> logger)
{
    /// <summary>How many starts of an automation that do not run for the same reason are recorded one by one within a minute; the others are counted.</summary>
    public const int SkipsInFull = 10;

    /// <summary>Gets or sets how many alarms are asked for at the same time while their runs go on without them.</summary>
    internal int MaxLateAlarms { get; set; } = 100;

    /// <summary>How long a run can be held in all: its values are kept no longer than that and its longest duration together.</summary>
    public static readonly TimeSpan LongestHold = TimeSpan.FromDays(7);

    /// <summary>How often a condition is looked at that a step waits for.</summary>
    private static readonly TimeSpan _look = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan _poll = TimeSpan.FromMilliseconds(100);
    /// <summary>How long an engine asks for something that is no command until it answers.</summary>
    private static readonly TimeSpan _effectWithin = TimeSpan.FromSeconds(30);

    /// <summary>After this time an engine does not start another automation for a step any more: its run may be forgotten (<see cref="RunStore.Memory"/>).</summary>
    private static readonly TimeSpan _asksWithin = RunStore.Memory - TimeSpan.FromMinutes(5);

    /// <summary>How long an alarm that is not found is looked for: another node may have raised it just now.</summary>
    private static readonly TimeSpan _shownWithin = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _tick = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _retry = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan _lastWords = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan _readInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan _saveInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan _pruneAfter = TimeSpan.FromDays(1);
    private static readonly IReadOnlyList<string> _kinds = [AutomationRecords.StartRequested, .. CommandResults.Kinds];

    private readonly RunStore _store = store;
    private readonly RunJournal _journal = journal;
    private readonly AutomationCatalog _catalog = catalog;
    private readonly IAutomationStore _automations = automations;
    private readonly IdentityCheck _identities = identities;
    private readonly Func<ICommandService> _commands = commands;
    private readonly ILogConsumerFactory _consumers = consumers;
    private readonly IEventLogReader _reader = reader;
    private readonly ILogRecordTypeRegistry _registry = registry;
    private readonly IEventLogIdentity _log = log;
    private readonly IActiveCalendars _calendars = calendars;
    private readonly SiteZone _zone = zone;
    private readonly TriggerDevice _devices = devices;
    private readonly AutomationsOptions _options = options;
    private readonly IAutomationMaintenance _maintenance = maintenance;
    private readonly AutomationMetrics _metrics = metrics;
    private readonly IAutomationReports _reports = reports;
    private readonly Func<IAutomationEffects> _effects = effects;
    private readonly CameraSteps _cameras = cameras;
    private readonly TimeProvider _time = time;
    private readonly ILogger<AutomationEngine> _logger = logger;

    /// <summary>How long a camera that was asked when the engine stops may still take (spec AUT §7.9).</summary>
    internal static readonly TimeSpan CameraAfterStop = TimeSpan.FromSeconds(5);

    /// <summary>How long the note of its step may take after that.</summary>
    internal static readonly TimeSpan NoteAfterStop = TimeSpan.FromSeconds(2);

    /// <summary>Runs the automations until the lease is lost or something makes the engine start again.</summary>
    /// <param name="ct">Cancelled when the lease is lost or the node stops.</param>
    /// <returns>A task.</returns>
    public async Task RunAsync(CancellationToken ct)
    {
        // Known before the runs are read, and not asked of the store: every node reads a new log by itself, also under a running engine.
        var generations = (_log.Generation(LogStream.Log), _log.Generation(LogStream.Aut));
        await _journal.CatchUpAsync(ct).ConfigureAwait(false);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var cameras = new OutlastingToken(CameraAfterStop, _time, stop.Token);
        using var noting = new OutlastingToken(CameraAfterStop + NoteAfterStop, _time, stop.Token);
        var session = new Session(this, new CommandResults(), generations, cameras.Token, noting.Token, stop.Token);
        _store.Changed += session.Results.Pulse;
        _store.Changed += session.Look;
        try
        {
            await session.RunAsync().ConfigureAwait(false);
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await session.DrainAsync().ConfigureAwait(false);
            _store.Changed -= session.Results.Pulse;
            _store.Changed -= session.Look;
        }
    }

    private static string? Text(IReadOnlyDictionary<string, WpValue> values, string name) =>
        values.TryGetValue(name, out var value) && value.Kind == WpValueKind.String ? value.AsString() : null;

    /// <summary>Whether maintenance pauses an automation at its place of today; what protects life goes on.</summary>
    private bool IsPaused(Automation automation, LiveAutomation? live) => !automation.Safety && _maintenance.Pauses(live?.Automation is { } now ? now.Location : automation.Location);

    private string KeyOf(AutomationId id) => _catalog.All.GetValueOrDefault(id)?.Compiled?.Automation.Key ?? id.Value.ToString("D");

    /// <summary>What happens to the engine's own loop.</summary>
    private abstract record Work
    {
        /// <summary>Records of <c>WP_LOG</c>.</summary>
        internal sealed record Batch(LogFollowerBatch Records) : Work;

        /// <summary>A run ended.</summary>
        internal sealed record Ended(AutomationId Automation, string? Key) : Work;

        /// <summary>Somebody starts an automation by hand, or ends a start that waits.</summary>
        internal sealed record Asked(AutomationRunId Run) : Work;

        /// <summary>A second went by.</summary>
        internal sealed record Tick : Work;

        /// <summary>Something failed for good: start again.</summary>
        internal sealed record Failed(Exception Error) : Work;
    }

    /// <summary>The time this node holds the lease, or a part of it.</summary>
    private sealed class Session(AutomationEngine engine, CommandResults results, (int Log, int Runs) generations, CancellationToken cameras, CancellationToken noting, CancellationToken ct)
    {
        private readonly Channel<Work> _work = Channel.CreateUnbounded<Work>(new UnboundedChannelOptions { SingleReader = true });
        private readonly ConcurrentDictionary<AutomationRunId, Task> _driven = new();
        private readonly ConcurrentDictionary<AutomationId, bool> _warned = new();
        private readonly Dictionary<(AutomationId, string), Skips> _skips = [];
        private readonly Dictionary<AutomationId, Raises> _raises = [];
        private readonly List<LogRecord> _early = [];

        // The alarms that are asked for while their runs go on without them.
        private readonly Dictionary<AlarmId, (AutomationRunId Run, CancellationTokenSource Stop, Task Asking)> _late = [];
        private Task _feeds = Task.CompletedTask;
        private bool _started;
        private long _observed;
        private long _read;
        private DateTimeOffset _readRecorded;
        private DateTimeOffset _saved;

        public CommandResults Results => results;

        private RunStore Store => engine._store;

        private DateTimeOffset Now => engine._time.GetUtcNow();

        public async Task RunAsync()
        {
            await EndUncertainAsync().ConfigureAwait(false);
            var replaced = Store.Request.Generation is { } known && known != generations.Log;
            var end = await engine._reader.GetLastSequenceAsync(ct).ConfigureAwait(false);
            var from = replaced ? 0 : Store.Open().SelectMany(r => r.Strands.Values).Select(x => x.Current?.Log).OfType<long>().Append(Store.Request.Sequence).Min();
            if (replaced || Store.Request.Generation is null)
            {
                await AppendAsync(AutomationRecords.RequestsRead, new RequestsReadBody(from, generations.Log), null, null).ConfigureAwait(false);
            }

            (_readRecorded, _saved) = (Now, Now);
            AutomationsLog.EngineActive(engine._logger, Store.Open().Count, Store.Queued().Count);
            _feeds = Task.WhenAll(FollowAsync(from + 1), TickAsync());
            await foreach (var work in _work.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                switch (work)
                {
                    case Work.Batch { Records: var batch }:
                        await TakeAsync(batch, end).ConfigureAwait(false);
                        break;
                    case Work.Ended ended:
                        await StartWaitingAsync(ended.Automation, ended.Key).ConfigureAwait(false);
                        break;
                    case Work.Asked asked when _started:
                        await AskedAsync(asked.Run).ConfigureAwait(false);
                        break;
                    case Work.Tick:
                        await TickedAsync().ConfigureAwait(false);
                        break;
                    case Work.Failed failed:
                        throw new InvalidOperationException("The engine of the automations cannot go on.", failed.Error);
                }
            }
        }

        /// <summary>A run changed: when somebody asks for something, the engine's own loop answers.</summary>
        public void Look(AutomationRunId run)
        {
            if (Store.Find(run) is null && Store.Unfinished(run) is not null)
            {
                _work.Writer.TryWrite(new Work.Asked(run));
            }
        }

        /// <summary>Waits until nothing of this session runs any more.</summary>
        public async Task DrainAsync()
        {
            await _feeds.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await Task.WhenAll(_driven.Values).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            Task[] late;
            lock (_late)
            {
                late = [.. _late.Values.Select(l => l.Asking)];
            }

            await Task.WhenAll(late).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        private Task<Guid> AppendAsync<T>(string kind, T body, AutomationId? automation, AutomationRunId? run) => engine._journal.AppendAsync(kind, body, automation, run, ct);

        private async Task FollowAsync(long from)
        {
            try
            {
                await foreach (var batch in engine._consumers.FollowAsync(LogStream.Log, _kinds, from, 200, _poll, ct).ConfigureAwait(false))
                {
                    // At once, not through the queue: runs wait for them while the queue starts others.
                    foreach (var record in batch.Records.Where(r => r.Envelope.Kind != AutomationRecords.StartRequested))
                    {
                        results.Observe(record, engine._registry, run => Store.Find(run) is not null);
                    }

                    Volatile.Write(ref _observed, batch.Position);
                    _work.Writer.TryWrite(new Work.Batch(batch));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _work.Writer.TryWrite(new Work.Failed(ex));
            }
        }

        private async Task TickAsync()
        {
            while (true)
            {
                await Task.Delay(_tick, engine._time, ct).ConfigureAwait(false);
                _work.Writer.TryWrite(new Work.Tick());
            }
        }

        private async Task TakeAsync(LogFollowerBatch batch, long end)
        {
            var requests = batch.Records.Where(r => r.Envelope.Kind == AutomationRecords.StartRequested && engine._registry.CanRead(r));
            if (!_started)
            {
                _early.AddRange(requests);
                if (batch.Position < end)
                {
                    return;
                }

                // Everything written before this node took over has been read: what a step under way sent is known now, or was never recorded.
                _started = true;
                foreach (var run in Store.Open())
                {
                    Drive(run.Id);
                }

                foreach (var asked in Store.Asked().Concat(Store.Queued()).Select(a => a.Run))
                {
                    await AskedAsync(asked).ConfigureAwait(false);
                }

                foreach (var (automation, key) in Store.Queued().Select(q => (q.Automation, q.Key)).Distinct())
                {
                    await StartWaitingAsync(automation, key).ConfigureAwait(false);
                }

                requests = [.. _early];
                _early.Clear();
            }

            foreach (var request in requests)
            {
                await RequestedAsync(request).ConfigureAwait(false);
            }

            _read = batch.Position;
        }

        /// <summary>Decides about a start request.</summary>
        private async Task RequestedAsync(LogRecord record)
        {
            var body = record.BodyAs<StartRequestedBody>(engine._registry);
            var run = AutomationRunId.From(record.Envelope.Id);
            if (record.Sequence <= Store.Request.Sequence || Store.Knows(run) || record.Envelope.Ts < engine._log.ReplacedAt(LogStream.Log))
            {
                // Looked at before, by this node or another one. In a log that was put back, an old request is not new.
                return;
            }

            await DecideAsync(new RunStart(run, body.Automation, body.Version, body.At, Store.ChainAfter(body.Cause), null, body.Trigger), record.Sequence).ConfigureAwait(false);
        }

        /// <summary>Decides about a start by hand, and lets go of a start that somebody ended while it waited.</summary>
        private async Task AskedAsync(AutomationRunId run)
        {
            var asked = Store.Asked().FirstOrDefault(a => a.Run == run);
            if (Store.IsCancelled(run) && (asked ?? Store.Queued().FirstOrDefault(q => q.Run == run)) is { } cancelled)
            {
                await SkipAsync(cancelled, AutomationErrors.RunCancelled, 0).ConfigureAwait(false);
            }
            else if (asked is not null)
            {
                await DecideAsync(asked, 0).ConfigureAwait(false);
            }
        }

        /// <summary>Lets a start run, wait or not run, by the same rules whoever asked for it.</summary>
        /// <param name="start">The start.</param>
        /// <param name="request">The sequence of the request in <c>WP_LOG</c>; 0 for a start by hand.</param>
        private async Task DecideAsync(RunStart start, long request)
        {
            var live = await engine._catalog.InForceAsync(start.Automation, start.Version, ct).ConfigureAwait(false);
            var compiled = await FindAsync(start).ConfigureAwait(false);
            if (RefusalOf(start, live, compiled) is { } refusal)
            {
                await SkipAsync(start, refusal, request).ConfigureAwait(false);
                return;
            }

            var automation = compiled!.Automation;
            if (automation.Concurrency.Key is { } key)
            {
                start = start with { Key = FlowContext.TextOf(Context(new Dictionary<string, Expressions.Contracts.IExprObject> { ["trigger"] = new ValueBag(start.Trigger) }).Fill(key)) };
            }

            switch (StartRules.Decide(automation, start, Store, engine._options, Now))
            {
                case StartVerdict.Skipped skipped:
                    await SkipAsync(start, skipped.Reason, request).ConfigureAwait(false);
                    break;
                case StartVerdict.Waits waits:
                    if (waits.Drops is { } dropped)
                    {
                        await SkipAsync(dropped, AutomationErrors.StartQueueFull, 0).ConfigureAwait(false);
                    }

                    await AppendAsync(AutomationRecords.RunQueued, new RunQueuedBody(start, request), start.Automation, start.Run).ConfigureAwait(false);
                    break;
                case StartVerdict.Runs runs:
                    foreach (var old in runs.Replaces)
                    {
                        await FinishAsync(old, new RunEvent.Finished(RunStatus.Cancelled, AutomationErrors.RunReplaced, null, PlaceOf(old))).ConfigureAwait(false);
                    }

                    await StartAsync(compiled, start, request).ConfigureAwait(false);
                    break;
            }
        }

        /// <summary>The version of a start. The other starts do not wait for a database that is away.</summary>
        private Task<CompiledAutomation?> FindAsync(RunStart start) => FindAsync(start.Automation, start.Version);

        private async Task<CompiledAutomation?> FindAsync(AutomationId automation, long version)
        {
            try
            {
                return await engine._catalog.FindAsync(automation, version, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is StorageException or DbException)
            {
                AutomationsLog.WaitingForDatabase(engine._logger, engine.KeyOf(automation), ex);
                return null;
            }
        }

        /// <summary>Why a start does not run, whatever else runs.</summary>
        private string? RefusalOf(RunStart start, LiveAutomation? live, CompiledAutomation? compiled)
        {
            if (live is null)
            {
                return AutomationErrors.AutomationDeleted;
            }

            if (live.Compiled is { Automation.Enabled: false })
            {
                return AutomationErrors.StartDisabled;
            }

            if (compiled is not null && engine.IsPaused(compiled.Automation, live))
            {
                return AutomationErrors.StartMaintenance;
            }

            return compiled is null ? AutomationErrors.RunVersionGone
                : engine._identities.RefusalToStart(compiled.Automation, Guid.TryParse(Text(start.Trigger, "device"), out var device) ? DeviceId.From(device) : null,
                    start.Trigger.TryGetValue("priority", out var priority) && priority.Kind == WpValueKind.Int ? (int)priority.AsInt() : null);
        }

        private async Task StartAsync(CompiledAutomation compiled, RunStart start, long request)
        {
            var vars = compiled.Automation.Variables.ToDictionary(v => v.Name, v => v.Initial, StringComparer.Ordinal);
            await AppendAsync(AutomationRecords.RunStarted, new RunStartedBody(start, vars, compiled.Graph.Start, request), start.Automation, start.Run).ConfigureAwait(false);
            AutomationsLog.RunStarted(engine._logger, compiled.Automation.Key, start.Run.Value, compiled.Automation.Trigger.GetType().Name);
            Drive(start.Run);
        }

        /// <summary>Starts the oldest one that waits, when nothing runs for it any more.</summary>
        private async Task StartWaitingAsync(AutomationId automation, string? key)
        {
            while (Store.Queued().FirstOrDefault(q => q.Automation == automation && q.Key == key) is { } next
                && !Store.Open().Any(r => r.Automation == automation && r.Key == key))
            {
                var live = await engine._catalog.InForceAsync(next.Automation, next.Version, ct).ConfigureAwait(false);
                var compiled = await FindAsync(next).ConfigureAwait(false);
                if ((Store.IsCancelled(next.Run) ? AutomationErrors.RunCancelled : RefusalOf(next, live, compiled)) is { } refusal)
                {
                    await SkipAsync(next, refusal, 0).ConfigureAwait(false);
                }
                else
                {
                    await StartAsync(compiled!, next, 0).ConfigureAwait(false);
                }
            }
        }

        /// <summary>Records a start that does not run: the first ones of a minute one by one, then only how many, so that a storm does not fill the log.</summary>
        private async Task SkipAsync(RunStart start, string reason, long request)
        {
            var key = (start.Automation, reason);
            if (!_skips.TryGetValue(key, out var skips))
            {
                _skips[key] = skips = new Skips(Now);
            }

            if (request != 0 && ++skips.Seen > SkipsInFull)
            {
                skips.Count++;
                skips.First ??= start.RequestedAt;
                skips.Request = request;
                return;
            }

            await AppendAsync(AutomationRecords.StartSkipped, new StartSkippedBody(start.Automation, reason, request, start.RequestedAt, 1, start.Run, start.Version, start.Trigger),
                start.Automation, start.Run).ConfigureAwait(false);
            AutomationsLog.StartSkipped(engine._logger, engine.KeyOf(start.Automation), 1, reason);
            engine._metrics.Ended("skipped", 1);
        }

        private async Task TickedAsync()
        {
            if ((engine._log.Generation(LogStream.Log), engine._log.Generation(LogStream.Aut)) != generations)
            {
                throw new JournalReplacedException();
            }

            foreach (var ((automation, reason), skips) in _skips.Where(s => Now - s.Value.Since >= TimeSpan.FromMinutes(1)).ToList())
            {
                _skips.Remove((automation, reason));
                if (skips.Count > 0)
                {
                    await AppendAsync(AutomationRecords.StartSkipped, new StartSkippedBody(automation, reason, skips.Request, skips.First!.Value, skips.Count), automation, null).ConfigureAwait(false);
                    AutomationsLog.StartSkipped(engine._logger, engine.KeyOf(automation), skips.Count, reason);
                    engine._metrics.Ended("skipped", skips.Count);
                }
            }

            // Says how far the requests were read, so that the next engine does not begin at an old one when nothing started for a while.
            if (_started && Now - _readRecorded >= _readInterval && _read > Store.Request.Sequence)
            {
                await AppendAsync(AutomationRecords.RequestsRead, new RequestsReadBody(_read, generations.Log), null, null).ConfigureAwait(false);
                _readRecorded = Now;
            }

            if (Now - _saved >= _saveInterval)
            {
                _saved = Now;
                try
                {
                    // Without the database the automations go on: the log and the other nodes have the runs.
                    await engine._journal.SaveAsync(ct).ConfigureAwait(false);
                    var used = Store.Open().Select(r => (r.Automation, r.Version)).Concat(Store.Queued().Select(q => (q.Automation, q.Version))).ToHashSet();
                    engine._catalog.Forget(used);
                    await engine._automations.PruneVersionsAsync(Now - _pruneAfter, [.. used.Select(u => (u.Automation.Value, u.Version))], ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    AutomationsLog.SnapshotFailed(engine._logger, ex);
                }
            }
        }

        /// <summary>Ends what began before the log of the runs lost records: what it did last is not known, so it does not go on.</summary>
        private async Task EndUncertainAsync()
        {
            if (engine._journal.UncertainBefore is not { } before)
            {
                return;
            }

            var runs = Store.Open().Where(r => r.StartedAt < before).ToList();
            var starts = Store.Queued().Concat(Store.Asked()).Where(q => q.RequestedAt < before).ToList();
            foreach (var run in runs)
            {
                await FinishAsync(run, new RunEvent.Finished(RunStatus.Failed, AutomationErrors.RunInterrupted, null, PlaceOf(run))).ConfigureAwait(false);
            }

            foreach (var start in starts)
            {
                await SkipAsync(start, AutomationErrors.RunInterrupted, 0).ConfigureAwait(false);
            }

            if (runs.Count + starts.Count > 0)
            {
                var names = runs.Select(r => r.Automation).Concat(starts.Select(s => s.Automation)).Distinct()
                    .Select(a => engine._catalog.All.GetValueOrDefault(a)?.Compiled?.Automation.Name.Default ?? a.Value.ToString("D")).Order(StringComparer.Ordinal).ToList();
                AutomationsLog.RunsInterrupted(engine._logger, runs.Count + starts.Count, string.Join(", ", names));
                await engine._reports.RunsInterruptedAsync(runs.Count + starts.Count, names, ct).ConfigureAwait(false);
            }
        }

        private void Drive(AutomationRunId run) => _driven.GetOrAdd(run, id => Task.Run(() => DriveAsync(id), CancellationToken.None));

        /// <summary>Goes through the steps of a run until it ends.</summary>
        private async Task DriveAsync(AutomationRunId id)
        {
            // Steps that are under way now were started by an engine before this one.
            var inherited = Store.Find(id)?.Strands.Values.Select(x => x.Current?.Record).OfType<Guid>().ToHashSet() ?? [];
            List<Sending> sending = [];
            (AutomationId Automation, string? Key)? of = null;
            try
            {
                while (Store.Find(id) is { } run)
                {
                    of = (run.Automation, run.Key);
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        await StepAsync(id, inherited, sending).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is StorageException or DbException)
                    {
                        // Only a version this node does not have in memory needs the database: the run waits for it.
                        AutomationsLog.WaitingForDatabase(engine._logger, engine.KeyOf(run.Automation), ex);
                        await Task.Delay(_tick, engine._time, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not (OperationCanceledException or JournalReplacedException))
                    {
                        AutomationsLog.RunFailed(engine._logger, engine.KeyOf(run.Automation), id.Value, ex);
                        await EndAsync(await FindAsync(run.Automation, run.Version).ConfigureAwait(false), run, new RunEvent.Finished(RunStatus.Failed, AutomationErrors.RunFailed, null, PlaceOf(run))).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // The next engine goes on with it. It cannot know what a camera did: that is noted here.
                await AskNotedCamerasAsync(id, inherited, sending).ConfigureAwait(false);
                await NoteCamerasAsync(sending).ConfigureAwait(false);
                return;
            }
#pragma warning disable CA1031 // Nobody waits for this task: the engine starts again and takes the run up from the log.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _work.Writer.TryWrite(new Work.Failed(ex));
                return;
            }
            finally
            {
                // The run ended or this engine did: nothing is sent for it any more.
                results.Pulse(id);
                await ((Task)Task.WhenAll(sending.Select(x => x.Result))).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }

            results.Forget(id);
            _driven.TryRemove(id, out _);
            if (of is { } ended)
            {
                _work.Writer.TryWrite(new Work.Ended(ended.Automation, ended.Key));
            }
        }

        /// <summary>
        /// The stop came between the note that a step with a camera began and the question to the camera. The next engine would have to say that nobody knows, so the
        /// camera is asked now; it has the same few seconds as one that was asked before.
        /// </summary>
        private async Task AskNotedCamerasAsync(AutomationRunId id, HashSet<Guid> inherited, List<Sending> sending)
        {
            try
            {
                if (Store.Find(id) is not { } run || Store.IsCancelled(id) || await engine._catalog.FindAsync(run.Automation, run.Version, noting).ConfigureAwait(false) is not { } compiled)
                {
                    return;
                }

                foreach (var acts in RunLogic.Next(compiled, run, Context(ObjectsOf(compiled, run)), mayBegin: false).OfType<RunMove.Acts>().Where(m => m.Step is Step.Snapshot or Step.Bookmark))
                {
                    if (run.Strands[acts.Strand].Current is { } current && !inherited.Contains(current.Record) && !sending.Exists(x => x.Step.Current.Record == current.Record))
                    {
                        var step = new StepAt(id, acts.Strand, current);
                        sending.Add(new Sending(step, acts.Step, engine._time.GetTimestamp(), EffectAsync(compiled, step, acts, inherited: false)));
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // The time after the stop is over: the next engine says that nobody knows.
            }
#pragma warning disable CA1031 // The engine stops; the cameras that were asked are still noted.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                AutomationsLog.EngineFailed(engine._logger, ex);
            }
        }

        /// <summary>The steps with a camera that was asked before the stop: it has a few seconds to answer, and what it did is written down.</summary>
        private async Task NoteCamerasAsync(List<Sending> sending)
        {
            foreach (var asked in sending.Where(x => x.Of is Step.Snapshot or Step.Bookmark))
            {
                try
                {
                    if (await asked.Result.ConfigureAwait(false) is not { } result || At(asked.Step) is null || Store.Find(asked.Step.Run) is not { } run
                        || await engine._catalog.FindAsync(run.Automation, run.Version, noting).ConfigureAwait(false) is not { } compiled)
                    {
                        continue;
                    }

                    // A run that ends with it is ended by the next engine, which can also raise the alarm of the failure policy.
                    if (RunLogic.Done(compiled, run, asked.Step.Strand, asked.Of, result) is RunEvent.StepCompleted completed)
                    {
                        await CompletedAsync(run, completed, noting).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    // The camera did not answer in time: the next engine says that nobody knows.
                }
#pragma warning disable CA1031 // The engine stops; a note that fails must not keep the others from being written.
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    AutomationsLog.EngineFailed(engine._logger, ex);
                }
            }
        }

        private Task<Guid> CompletedAsync(RunState run, RunEvent.StepCompleted e, CancellationToken token) => engine._journal.AppendAsync(AutomationRecords.StepCompleted,
            new StepCompletedBody(run.Id, e.Number, e.Step, e.Next, e.Branch, e.Error, e.Vars, e.Results, StrandOf(e.Strand), e.Stopped.Count == 0 ? null : e.Stopped, e.Cause), run.Automation, run.Id, token);

        /// <summary>One thing that happens in a run, or the wait for it.</summary>
        /// <param name="id">The run.</param>
        /// <param name="inherited">The steps that an engine before this one started.</param>
        /// <param name="sending">The steps that wait for their commands.</param>
        private async Task StepAsync(AutomationRunId id, HashSet<Guid> inherited, List<Sending> sending)
        {
            // Asked for before looking, so that no change is missed.
            var change = results.NextChange(id);
            if (Store.Find(id) is not { } run)
            {
                return;
            }

            if (Store.IsCancelled(id))
            {
                await FinishAsync(run, new RunEvent.Finished(RunStatus.Cancelled, AutomationErrors.RunCancelled, null, PlaceOf(run))).ConfigureAwait(false);
                return;
            }

            var live = await engine._catalog.InForceAsync(run.Automation, run.Version, ct).ConfigureAwait(false);
            if (await engine._catalog.FindAsync(run.Automation, run.Version, ct).ConfigureAwait(false) is not { } compiled)
            {
                await FinishAsync(run, live is null ? new RunEvent.Finished(RunStatus.Cancelled, AutomationErrors.AutomationDeleted, null, PlaceOf(run))
                    : new RunEvent.Finished(RunStatus.Failed, AutomationErrors.RunVersionGone, null, PlaceOf(run))).ConfigureAwait(false);
                return;
            }

            if (sending.Find(x => x.Result.IsCompleted) is { } answered)
            {
                sending.Remove(answered);
                await AnsweredAsync(compiled, answered).ConfigureAwait(false);
                return;
            }

            var maintenance = engine.IsPaused(compiled.Automation, live);
            if (run.IsHeld && await ReleasedAsync(compiled, run, live, maintenance).ConfigureAwait(false))
            {
                return;
            }

            var moves = RunLogic.Next(compiled, run, Context(ObjectsOf(compiled, run)), mayBegin: !run.IsHeld && !maintenance);
            if (moves is [RunMove.Happens happens])
            {
                if (!happens.Begins || !await RefusedAsync(compiled, run, live).ConfigureAwait(false))
                {
                    await WriteAsync(compiled, run, happens.Event).ConfigureAwait(false);
                }

                return;
            }

            if (moves.OfType<RunMove.Acts>().FirstOrDefault(m => run.Strands[m.Strand].Current is null) is { } effect)
            {
                if (!await RefusedAsync(compiled, run, live).ConfigureAwait(false))
                {
                    try
                    {
                        await WriteAsync(compiled, run, new RunEvent.StepStarted(effect.Strand, run.Steps + 1, effect.Step.Id, Volatile.Read(ref _observed))).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (effect.Step is Step.Snapshot or Step.Bookmark)
                    {
                        // The record can be in the log all the same: whoever ends this run here must know it.
                        await engine._journal.CatchUpAsync(noting).ConfigureAwait(false);
                        throw;
                    }
                }

                return;
            }

            if (moves.OfType<RunMove.Sends>().FirstOrDefault(m => run.Strands[m.Strand].Current is null) is { } begins)
            {
                if (!await RefusedAsync(compiled, run, live).ConfigureAwait(false))
                {
                    var system = begins.Request!.Target is CommandTargetSpec.Device ? 0 : (await engine._reader.GetEndAsync(LogStream.Sys, ct).ConfigureAwait(false))?.LastSequence ?? 0;
                    await WriteAsync(compiled, run, new RunEvent.StepStarted(begins.Strand, run.Steps + 1, begins.Step.Id, Volatile.Read(ref _observed), system)).ConfigureAwait(false);
                }

                return;
            }

            // The run stands from the moment a step would begin, not from the beginning of the maintenance: a step that goes on through it is no pause.
            if (maintenance && moves.Any(m => m is RunMove.Stands) && run.Holds?.Any(h => h.By is null) != true)
            {
                AutomationsLog.RunHeld(engine._logger, compiled.Automation.Key, id.Value);
                await AppendAsync(AutomationRecords.RunHeld, new RunHeldBody(id, null), run.Automation, id).ConfigureAwait(false);
                return;
            }

            // The refusal of a single command does not say which step asked for it.
            var unsure = moves.OfType<RunMove.Sends>().Select(m => run.Strands[m.Strand]).Count(x => x.Sent is null && inherited.Contains(x.Current!.Record));
            foreach (var sends in moves.OfType<RunMove.Sends>())
            {
                var step = new StepAt(id, sends.Strand, run.Strands[sends.Strand].Current!);
                if (!sending.Exists(x => x.Step.Current.Record == step.Current.Record))
                {
                    sending.Add(new Sending(step, sends.Step, engine._time.GetTimestamp(),
                        ResultAsync(compiled, run, step, sends, unsure: inherited.Contains(step.Current.Record), alone: unsure == 1)));
                }
            }

            foreach (var acts in moves.OfType<RunMove.Acts>())
            {
                var step = new StepAt(id, acts.Strand, run.Strands[acts.Strand].Current!);
                if (!sending.Exists(x => x.Step.Current.Record == step.Current.Record))
                {
                    sending.Add(new Sending(step, acts.Step, engine._time.GetTimestamp(), EffectAsync(compiled, step, acts, inherited.Contains(step.Current.Record))));
                }
            }

            var left = run.IsHeld ? TimeSpan.FromMinutes(1) : compiled.Automation.Limits.MaxDuration - run.RanFor(Now);
            foreach (var waits in moves.OfType<RunMove.Waits>())
            {
                left = Shorter(left, Shorter(waits.Until - Now, waits.Looks ? _look : TimeSpan.MaxValue));
            }

            left = Shorter(left, maintenance || run.Holds?.Any(h => h.By is null) == true ? _look : TimeSpan.FromHours(1));
            await WaitAsync(Task.WhenAny([change, .. sending.Select(x => x.Result)]), left > TimeSpan.Zero ? left : TimeSpan.FromMilliseconds(1)).ConfigureAwait(false);
        }

        private Dictionary<string, Expressions.Contracts.IExprObject> ObjectsOf(CompiledAutomation compiled, RunState run)
        {
            var objects = RunLogic.Objects(run);
            if (engine._devices.Of(run.Trigger, Now, compiled.Automation.Identity) is { } device)
            {
                objects["device"] = device;
            }

            return objects;
        }

        private static TimeSpan Shorter(TimeSpan a, TimeSpan b) => a < b ? a : b;

        private static string? PlaceOf(RunState run) => run.Places.Count > 0 ? run.Places[0] : null;

        /// <summary>A step does not begin when its automation was deleted or its identity can no longer be used: the run ends.</summary>
        private async Task<bool> RefusedAsync(CompiledAutomation compiled, RunState run, LiveAutomation? live)
        {
            var refusal = live is null ? new RunEvent.Finished(RunStatus.Cancelled, AutomationErrors.AutomationDeleted, null, PlaceOf(run))
                : engine._identities.Unusable(compiled.Automation.Identity, Now) is not null ? new RunEvent.Finished(RunStatus.Failed, AutomationErrors.IdentityUnusable, null, PlaceOf(run))
                : null;
            if (refusal is not null)
            {
                await EndAsync(compiled, run, refusal).ConfigureAwait(false);
            }

            return refusal is not null;
        }

        /// <summary>Looks at a run that is held: whether it goes on, or ends because it stood too long (spec AUT §7.5).</summary>
        /// <returns>Whether something happened.</returns>
        private async Task<bool> ReleasedAsync(CompiledAutomation compiled, RunState run, LiveAutomation? live, bool maintenance)
        {
            var stood = Now - run.HeldSince!.Value;
            if (live is null)
            {
                await FinishAsync(run, new RunEvent.Finished(RunStatus.Cancelled, AutomationErrors.AutomationDeleted, null, PlaceOf(run))).ConfigureAwait(false);
                return true;
            }

            if (run.HeldFor + stood >= LongestHold)
            {
                await NotResumedAsync(compiled, run, AutomationErrors.RunHeldTooLong, stood).ConfigureAwait(false);
                return true;
            }

            if (maintenance || run.Holds!.FirstOrDefault(h => h.By is null) is not { } hold)
            {
                return false;
            }

            // What the run was started for is long gone: a door must not open hours later. When somebody holds it as well, they decide.
            if (run.Holds!.Count == 1 && Now - hold.Since > compiled.Automation.Limits.MaxStartAge)
            {
                await NotResumedAsync(compiled, run, AutomationErrors.RunMaintenance, stood).ConfigureAwait(false);
                return true;
            }

            await AppendAsync(AutomationRecords.RunResumed, new RunResumedBody(run.Id, null), run.Automation, run.Id).ConfigureAwait(false);
            return true;
        }

        /// <summary>Ends a run that stood too long, and tells the operators: what it began is not finished, whatever ended it.</summary>
        private async Task NotResumedAsync(CompiledAutomation compiled, RunState run, string reason, TimeSpan stood)
        {
            await FinishAsync(run, new RunEvent.Finished(RunStatus.Cancelled, reason, null, PlaceOf(run))).ConfigureAwait(false);
            await engine._reports.RunNotResumedAsync(compiled.Automation.Name.Default, run.Id, run.Steps, string.Join(", ", run.Places), stood, ct).ConfigureAwait(false);
        }

        /// <summary>A command has its result: the step is done, unless the run went on without it.</summary>
        private async Task AnsweredAsync(CompiledAutomation compiled, Sending answered)
        {
            if (await answered.Result.ConfigureAwait(false) is not { } result || At(answered.Step) is null || Store.Find(answered.Step.Run) is not { } run)
            {
                return;
            }

            engine._metrics.StepTook(engine._time.GetElapsedTime(answered.Began));
            if (result.Error is { } error)
            {
                AutomationsLog.StepFailed(engine._logger, compiled.Automation.Key, answered.Of.Id, error);
            }

            await WriteAsync(compiled, run, RunLogic.Done(compiled, run, answered.Step.Strand, answered.Of, result)).ConfigureAwait(false);
        }

        /// <summary>Writes what happens in a run.</summary>
        private Task WriteAsync(CompiledAutomation compiled, RunState run, RunEvent happens) => happens switch
        {
            RunEvent.Finished e => EndAsync(compiled, run, e),
            RunEvent.StepStarted e => AppendAsync(AutomationRecords.StepStarted,
                new StepStartedBody(run.Id, e.Number, e.Step, e.Log, e.System, StrandOf(e.Strand), e.Until, e.Opens.Count == 0 ? null : e.Opens, e.Question), run.Automation, run.Id),
            RunEvent.RoundStarted e => AppendAsync(AutomationRecords.RoundStarted, new RoundStartedBody(run.Id, e.Strand, e.Round, e.First), run.Automation, run.Id),
            RunEvent.StepCompleted e => CompletedAsync(run, e, ct),
            _ => throw new InvalidOperationException($"{happens.GetType().Name} has no record."),
        };

        /// <summary>
        /// Ends a run; when it failed and its automation says so, an alarm is raised first: a node that stops in between raises it again, which is the same alarm.
        /// Without an answer the run ends all the same.
        /// </summary>
        private async Task EndAsync(CompiledAutomation? compiled, RunState run, RunEvent.Finished e)
        {
            if (compiled is { Automation: { FailurePolicy: FailurePolicy.StopAndAlarm } automation } && e.Status is RunStatus.Failed or RunStatus.TimedOut)
            {
                var result = await AskAsync(new EffectRequest.Raise(RunLogic.FailureOf(automation, run.Id, e.Error)), () => Store.Find(run.Id) is not null).ConfigureAwait(false);
                if (result?.Error is { } error)
                {
                    AutomationsLog.AlarmNotRaised(engine._logger, automation.Key, run.Id.Value, error);
                }
            }

            if (Store.Find(run.Id) is not null)
            {
                await FinishAsync(run, e).ConfigureAwait(false);
            }
        }

        /// <summary>Does what a step under way asks for, one after the other.</summary>
        /// <returns>The result; <see langword="null"/>: the run ended or went on without it.</returns>
        private async Task<StepResult?> EffectAsync(CompiledAutomation compiled, StepAt step, RunMove.Acts acts, bool inherited)
        {
            await Task.Yield();
            if (acts.Error is { } impossible)
            {
                return new StepResult(0, 0, impossible);
            }

            if (acts.Effects is [EffectRequest.Start starts])
            {
                return await CallAsync(compiled.Automation, step, starts).ConfigureAwait(false);
            }

            if (acts.Effects is [EffectRequest.OnCameras films])
            {
                return await engine._cameras.DoAsync(compiled.Automation, step.Run, step.Current, films, inherited, cameras).ConfigureAwait(false);
            }

            var last = new StepResult(0, 0, null);
            foreach (var effect in acts.Effects)
            {
                // Decided once: what is asked again stays the same.
                var asked = effect is EffectRequest.Raise { Alarm: var raised } ? new EffectRequest.Raise(Limited(raised)) : effect;
                if (await AskAsync(asked, () => At(step) is not null).ConfigureAwait(false) is not { } result)
                {
                    return null;
                }

                if (result.Error is not null)
                {
                    return result;
                }

                if (asked is EffectRequest.Raise { Alarm: var done } && result.Alarm == done.Id)
                {
                    Raised(done);
                }

                last = result;
            }

            return last;
        }

        /// <summary>
        /// Starts another automation as a trigger does, with this run as the cause, and waits until it runs or for its end. The id of its run comes from the step, so
        /// the next engine finds it instead of starting it again.
        /// </summary>
        /// <returns>The result; <see langword="null"/>: the run ended or went on without it. The other run goes on then.</returns>
        private async Task<StepResult?> CallAsync(Automation own, StepAt step, EffectRequest.Start call)
        {
            var began = step.Current.At;
            var run = AutomationRecords.RunOf(call.Automation, "call|" + RunLogic.KeyOf(step.Run, step.Current.Number), began);
            if (!Store.Knows(run))
            {
                // Its end may be forgotten already: it is not started once more.
                if (Now - began >= _asksWithin)
                {
                    return new StepResult(0, 0, AutomationErrors.StepOutcomeUnknown, Run: run);
                }

                var live = await engine._catalog.InForceAsync(call.Automation, 0, ct).ConfigureAwait(false);
                if (Request(own, call, live, step.Run, began, out var refusal) is not { } request)
                {
                    return new StepResult(0, 0, refusal);
                }

                await engine._journal.AskAsync(run, request, ct).ConfigureAwait(false);
            }

            var until = began + (call.Waits ? call.Timeout : _effectWithin);
            try
            {
                while (true)
                {
                    var change = results.NextChange(run);
                    if (At(step) is null)
                    {
                        return null;
                    }

                    var place = Store.PlaceOf(run);
                    if (place.Ended is { } end)
                    {
                        // Why it did not run is said by its own code; why it failed is in its own run.
                        return new StepResult(0, 0, !end.Ran ? end.Error : call.Waits && end.Error is not null ? AutomationErrors.CallFailed : null, Run: run);
                    }

                    if (place.IsNowhere)
                    {
                        return new StepResult(0, 0, AutomationErrors.StepOutcomeUnknown, Run: run);
                    }

                    // In the queue it is taken, although it has not begun.
                    if (!call.Waits && place.Asked is null)
                    {
                        return new StepResult(0, 0, null, Run: run);
                    }

                    if (until - Now is var left && left <= TimeSpan.Zero)
                    {
                        return new StepResult(0, 0, AutomationErrors.StepTimedOut, Run: run);
                    }

                    await WaitAsync(Task.WhenAny(change, results.NextChange(step.Run)), left).ConfigureAwait(false);
                }
            }
            finally
            {
                // Nobody asks for its changes any more.
                results.Pulse(run);
            }
        }

        /// <summary>The request for another automation; <see langword="null"/> when it cannot be started now, whatever was published.</summary>
        private StartRequestedBody? Request(Automation own, EffectRequest.Start call, LiveAutomation? live, AutomationRunId from, DateTimeOffset at, out string? refusal)
        {
            refusal = null;
            if (live is null)
            {
                refusal = AutomationErrors.AutomationDeleted;
            }
            else if (live.Automation is not { Trigger: Trigger.Called called } automation)
            {
                refusal = live.Automation is null ? AutomationErrors.StartCannotRun : AutomationErrors.CallNotCalled;
            }
            else if (!engine._identities.MayStart(own.Identity, automation))
            {
                refusal = AutomationErrors.IdentityMissingRights;
            }
            else
            {
                List<FieldError> errors = [];
                var values = GivenValues.Read(called.Parameters, call.Parameters, errors);
                if (errors.Count > 0)
                {
                    refusal = AutomationErrors.CallParameters;
                    return null;
                }

                values["time"] = WpValue.Timestamp(at.ToUniversalTime());
                values["caller"] = WpValue.String(own.Key);
                values["callerRun"] = WpValue.String(from.Value.ToString("D"));
                return new StartRequestedBody(call.Automation, live.Version, at, values, from);
            }

            return null;
        }

        /// <summary>
        /// An automation that raises too many alarms within a minute would bury every other alarm: from then on they are counted in its last one that is at least
        /// as urgent, so that none is hidden behind a lesser one. Without such an alarm it is raised.
        /// </summary>
        private AlarmToRaise Limited(AlarmToRaise alarm)
        {
            lock (_raises)
            {
                if (!_raises.TryGetValue(alarm.Automation, out var raises))
                {
                    return alarm;
                }

                raises.Alarms.RemoveAll(a => a.At <= Now - TimeSpan.FromMinutes(1));
                if (raises.Alarms.Count < engine._options.MaxAlarmsPerMinute || raises.Alarms.FindLast(a => a.Alarm.Priority <= alarm.Priority) is not { Alarm: { } last })
                {
                    return alarm;
                }

                if (Now - raises.Warned >= TimeSpan.FromMinutes(1))
                {
                    raises.Warned = Now;
                    AutomationsLog.TooManyAlarms(engine._logger, engine.KeyOf(alarm.Automation), engine._options.MaxAlarmsPerMinute);
                }

                return alarm with { CountedIn = last.Id, CountedInDevice = last.Device };
            }
        }

        private void Raised(AlarmToRaise alarm)
        {
            lock (_raises)
            {
                if (!_raises.TryGetValue(alarm.Automation, out var raises))
                {
                    _raises[alarm.Automation] = raises = new Raises();
                }

                raises.Alarms.Add((Now, alarm));
            }
        }

        /// <summary>
        /// Asks for something until there is an answer. The id is always the same, so what was done is not done again. After
        /// <see cref="_effectWithin"/> the run goes on without an answer; an alarm is asked for beside it then, because it may be late but not lost.
        /// </summary>
        /// <param name="effect">What to do.</param>
        /// <param name="wanted">Whether it is still wanted.</param>
        /// <returns>The result; <see langword="null"/>: it is no longer wanted.</returns>
        private async Task<StepResult?> AskAsync(EffectRequest effect, Func<bool> wanted)
        {
            var began = Now;
            var maybe = false;
            while (true)
            {
                string code;
                var away = false;
                try
                {
                    var effects = engine._effects();
                    AlarmId? alarm = null;
                    Error? error;
                    switch (effect)
                    {
                        case EffectRequest.Raise { Alarm: var raised }:
                            error = (await effects.RaiseAsync(raised, ct).ConfigureAwait(false)).TryGetValue(out var id, out var refused) ? null : refused;
                            alarm = error is null ? id : null;
                            break;
                        case EffectRequest.Change { What: var change }:
                            error = await effects.ChangeAsync(change, ct).ConfigureAwait(false) is { IsSuccess: false } failed ? failed.Error : null;
                            break;
                        case EffectRequest.Send { Message: var message }:
                            error = await effects.SendAsync(message, ct).ConfigureAwait(false) is { IsSuccess: false } unsent ? unsent.Error : null;
                            break;
                        default:
                            throw new InvalidOperationException($"{effect.GetType().Name} cannot be done.");
                    }

                    if (error is null)
                    {
                        return new StepResult(0, 0, null, alarm);
                    }

                    code = error.Code.Value;
                    if (error.Kind != ErrorKind.Unavailable && !(error.Kind == ErrorKind.NotFound && Now - began < _shownWithin))
                    {
                        return new StepResult(0, 0, code);
                    }

                    maybe |= code == PipelineErrors.OperationNotConfirmedCode;
                    away = PipelineErrors.IsPassing(error);
                }
                catch (Exception ex) when (ex is PipelineException or StorageException or DbException)
                {
                    if (ex is PipelineException { Error: var refused } && !PipelineErrors.IsPassing(refused))
                    {
                        // Asked again, it would be the same. What an earlier attempt did, nobody knows.
                        return new StepResult(0, 0, maybe ? AutomationErrors.StepEffectUnknown : refused.Code.Value);
                    }

                    (code, maybe, away) = ((ex as PipelineException)?.Error.Code.Value ?? AutomationErrors.StepEffectUnknown, true, true);
                }

                if (!wanted())
                {
                    return null;
                }

                if (Now - began + _retry >= _effectWithin)
                {
                    if (away && effect is EffectRequest.Raise { Alarm: var late })
                    {
                        AskOn(late);
                    }

                    return new StepResult(0, 0, maybe ? AutomationErrors.StepEffectUnknown : code);
                }

                await Task.Delay(_retry, engine._time, ct).ConfigureAwait(false);
            }
        }

        /// <summary>Goes on asking for an alarm whose run goes on without it, until it is raised, refused, or its run is cancelled.</summary>
        private void AskOn(AlarmToRaise alarm)
        {
            lock (_late)
            {
                if (_late.ContainsKey(alarm.Id))
                {
                    return;
                }

                if (_late.Count >= engine.MaxLateAlarms)
                {
                    AutomationsLog.AlarmGivenUp(engine._logger, engine.KeyOf(alarm.Automation), alarm.Run.Value, alarm.Id.Value, "too many wait");
                    return;
                }

                var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                _late[alarm.Id] = (alarm.Run, stop, Task.Run(() => AskOnAsync(alarm, stop.Token), CancellationToken.None));
            }
        }

        private async Task AskOnAsync(AlarmToRaise alarm, CancellationToken stop)
        {
            string? givenUp = null;
            try
            {
                while (true)
                {
                    await Task.Delay(_retry, engine._time, stop).ConfigureAwait(false);
                    try
                    {
                        if ((await engine._effects().RaiseAsync(alarm, stop).ConfigureAwait(false)).TryGetValue(out var id, out var error))
                        {
                            if (id == alarm.Id)
                            {
                                Raised(alarm);
                            }

                            AutomationsLog.AlarmLate(engine._logger, engine.KeyOf(alarm.Automation), alarm.Run.Value, alarm.Id.Value);
                            return;
                        }

                        if (!PipelineErrors.IsPassing(error))
                        {
                            givenUp = error.Code.Value;
                            return;
                        }
                    }
                    catch (PipelineException ex) when (!PipelineErrors.IsPassing(ex.Error))
                    {
                        givenUp = ex.Error.Code.Value;
                        return;
                    }
                    catch (Exception ex) when (ex is PipelineException or StorageException or DbException)
                    {
                        // As long as nothing answers.
                    }
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                givenUp = ct.IsCancellationRequested ? "the engine stopped" : "the run was cancelled";
            }
#pragma warning disable CA1031 // Nobody waits for this task.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                AutomationsLog.EngineFailed(engine._logger, ex);
                givenUp = ex.GetType().Name;
            }
            finally
            {
                if (givenUp is not null)
                {
                    AutomationsLog.AlarmGivenUp(engine._logger, engine.KeyOf(alarm.Automation), alarm.Run.Value, alarm.Id.Value, givenUp);
                }

                lock (_late)
                {
                    if (_late.Remove(alarm.Id, out var ended))
                    {
                        ended.Stop.Dispose();
                    }
                }
            }
        }

        private void StopAsking(AutomationRunId cancelled)
        {
            lock (_late)
            {
                foreach (var late in _late.Values.Where(l => l.Run == cancelled))
                {
                    // What goes on then goes on elsewhere: this is the caller's thread, and the lock is held.
                    _ = late.Stop.CancelAsync();
                }
            }
        }

        private static string? StrandOf(string strand) => strand.Length == 0 ? null : strand;

        /// <summary>Sends the command of the step under way, unless it was sent, and waits for its result.</summary>
        /// <returns>The result; <see langword="null"/>: the run ended or went on without it.</returns>
        private async Task<StepResult?> ResultAsync(CompiledAutomation compiled, RunState run, StepAt step, RunMove.Sends sends, bool unsure, bool alone)
        {
            // Steps of a run wait at the same time: none keeps the others from beginning.
            await Task.Yield();
            var deadline = step.Current.At + sends.Step.Timeout;
            var sent = run.Strands[step.Strand].Sent;
            var recorded = sent is not null;
            if (sent is null && unsure)
            {
                // Never recorded: the node may have stopped before it sent it. Only what protects life is sent now, and not when it is too late for it. If it was
                // sent after all, the key keeps it from being carried out twice.
                var sendsAgain = compiled.Automation.Safety && Now - run.RequestedAt <= compiled.Automation.Limits.MaxStartAge;
                (sent, var refused) = await RecordedAsync(step, sends, patient: !sendsAgain, alone).ConfigureAwait(false);
                if (refused is not null)
                {
                    return new StepResult(0, 1, refused);
                }

                if (At(step) is null)
                {
                    return null;
                }

                if (sent is null && (!sendsAgain || sends.Request is null))
                {
                    AutomationsLog.OutcomeUnknown(engine._logger, compiled.Automation.Key, run.Id.Value, sends.Step.Id);
                    return new StepResult(0, 0, AutomationErrors.StepOutcomeUnknown);
                }
            }

            if (sent is null && sends.Request is null)
            {
                // Begun by this engine, which has sent nothing yet.
                return new StepResult(0, 0, AutomationErrors.StepTargetInvalid);
            }

            if (sent is null)
            {
                var first = engine._identities.GoesFirst(compiled.Automation);
                if (compiled.Automation.Safety && !first && _warned.TryAdd(run.Automation, true))
                {
                    AutomationsLog.PriorityLost(engine._logger, compiled.Automation.Key);
                }

                var request = sends.Request! with { Issuer = new CommandIssuer.Automation(run.Automation, run.Id, compiled.Automation.Identity, first) };
                (sent, var failure) = await SendAsync(step, request, deadline).ConfigureAwait(false);
                if (failure is not null)
                {
                    return failure;
                }
            }

            if (sent is null)
            {
                return null;
            }

            if (!recorded)
            {
                await AppendAsync(AutomationRecords.CommandSent, new CommandSentBody(run.Id, step.Current.Number, sent), run.Automation, run.Id).ConfigureAwait(false);
            }

            while (true)
            {
                var change = results.NextChange(run.Id);
                if (At(step) is null)
                {
                    return null;
                }

                var left = deadline - Now;
                if (results.Of(run.Id, sent, sends.Step.Await, left <= TimeSpan.Zero) is { } result)
                {
                    return result;
                }

                await WaitAsync(change, left).ConfigureAwait(false);
            }
        }

        /// <summary>Asks the command service until it answers. The key is always the same, so a request that arrived after all is not carried out twice.</summary>
        private async Task<(SentCommand? Sent, StepResult? Failure)> SendAsync(StepAt step, CommandRequest request, DateTimeOffset deadline)
        {
            var several = request.Target is not CommandTargetSpec.Device;
            while (true)
            {
                Error error;
                try
                {
                    var answer = await engine._commands().RequestAsync(request, ct).ConfigureAwait(false);
                    if (answer.TryGetValue(out var accepted, out error!))
                    {
                        return (new SentCommand(accepted.Id, accepted.IsGroup, accepted.TargetCount), null);
                    }
                }
                catch (PipelineException ex)
                {
                    // The log does not answer, or another node has the device: the request may have been recorded all the same.
                    error = ex.Error;
                }

                if (!PipelineErrors.IsPassing(error))
                {
                    return (null, several && error.FieldErrors.Any(f => f.Path == "/target") ? new StepResult(0, 0, AutomationErrors.TargetEmpty) : new StepResult(0, several ? 0 : 1, error.Code.Value));
                }

                if (At(step) is null)
                {
                    return (null, null);
                }

                if (Now + _retry >= deadline)
                {
                    return (null, new StepResult(0, several ? 0 : 1, error.Code.Value));
                }

                await Task.Delay(_retry, engine._time, ct).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Where the run is now, while it is still at the same step; <see langword="null"/>: it ended or went on, by this engine or another one, or somebody ends it.
        /// </summary>
        private Strand? At(StepAt step) =>
            Store.Find(step.Run)?.Strands.GetValueOrDefault(step.Strand) is { } now && now.Current?.Record == step.Current.Record && !Store.IsCancelled(step.Run) ? now : null;

        /// <summary>
        /// What the step under way sent, or why it was refused, as the log says it. An engine that lost the lease this moment may still be sending: with
        /// <paramref name="patient"/>, what it sends in the next two seconds is waited for, and a step that it goes on with is not touched.
        /// </summary>
        private async Task<(SentCommand? Sent, string? Refused)> RecordedAsync(StepAt step, RunMove.Sends sends, bool patient, bool alone)
        {
            var (run, key) = (step.Run, RunLogic.KeyOf(step.Run, step.Current.Number));
            for (var until = Now + _lastWords; ;)
            {
                var change = results.NextChange(run);
                if (At(step) is not { Sent: null })
                {
                    return (At(step)?.Sent, null);
                }

                if (sends.Step.Target is CommandTarget.Device)
                {
                    if (results.Find(run, key) is { } command)
                    {
                        return (new SentCommand(command, false, 1), null);
                    }

                    if (alone && results.RefusalAfter(run, step.Current.Log) is { } refused)
                    {
                        return (null, refused);
                    }
                }
                else if (await GroupAsync(step, key).ConfigureAwait(false) is { } group)
                {
                    return (group, null);
                }

                if (!patient || Now >= until)
                {
                    return (null, null);
                }

                await WaitAsync(change, _retry).ConfigureAwait(false);
            }
        }

        private async Task<SentCommand?> GroupAsync(StepAt step, string key)
        {
            await foreach (var record in engine._reader.ReadGlobalAsync(LogStream.Sys, step.Current.System + 1, ct).ConfigureAwait(false))
            {
                if (record.Envelope.Kind == CommandGroupRecordKinds.Requested && engine._registry.CanRead(record)
                    && record.BodyAs<CommandGroupRequestedBody>(engine._registry) is { Issuer: CommandIssuer.Automation issuer } body && issuer.RunId == step.Run && body.ClientKey == key)
                {
                    return new SentCommand(body.GroupId, true, body.Count);
                }
            }

            return null;
        }

        private async Task FinishAsync(RunState run, RunEvent.Finished e)
        {
            if (e.Status == RunStatus.Cancelled)
            {
                StopAsking(run.Id);
            }

            await AppendAsync(AutomationRecords.RunFinished, new RunFinishedBody(run.Id, e.Status, e.Error, e.Message, e.Step, e.Personal), run.Automation, run.Id).ConfigureAwait(false);
            AutomationsLog.RunFinished(engine._logger, engine.KeyOf(run.Automation), run.Id.Value, e.Status.ToString(), (long)(Now - run.StartedAt).TotalMilliseconds);
            engine._metrics.Ended(char.ToLowerInvariant(e.Status.ToString()[0]) + e.Status.ToString()[1..], 1);
        }

        private FlowContext Context(IReadOnlyDictionary<string, Expressions.Contracts.IExprObject> objects) => new(Now, engine._zone.Now, objects, engine._calendars.IsActive);

        private async Task WaitAsync(Task change, TimeSpan left)
        {
            try
            {
                await change.WaitAsync(left, engine._time, ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // The time is over: the caller looks once more.
            }
        }

        /// <summary>A step of a run that is under way.</summary>
        private sealed record StepAt(AutomationRunId Run, string Strand, StepUnderWay Current);

        /// <summary>A step that waits for its command, or for what else it does outside.</summary>
        private sealed record Sending(StepAt Step, Step Of, long Began, Task<StepResult?> Result);

        /// <summary>The alarms an automation raised within the last minute.</summary>
        private sealed class Raises
        {
            public List<(DateTimeOffset At, AlarmToRaise Alarm)> Alarms { get; } = [];

            public DateTimeOffset Warned { get; set; } = DateTimeOffset.MinValue;
        }

        private sealed class Skips(DateTimeOffset since)
        {
            public DateTimeOffset Since => since;

            public int Seen { get; set; }

            public int Count { get; set; }

            public DateTimeOffset? First { get; set; }

            public long Request { get; set; }
        }
    }
}
