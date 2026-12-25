using System.Collections.Concurrent;
using System.Data.Common;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Compile;
using Watchpoint.Automations.Internal.Storage;
using Watchpoint.Automations.Internal.Triggers;
using Watchpoint.Commands.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;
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
/// <param name="metrics">The metrics.</param>
/// <param name="reports">Tells the operators.</param>
/// <param name="time">The clock.</param>
/// <param name="logger">The logger.</param>
internal sealed class AutomationEngine(RunStore store, RunJournal journal, AutomationCatalog catalog, IAutomationStore automations, IdentityCheck identities, Func<ICommandService> commands,
    ILogConsumerFactory consumers, IEventLogReader reader, ILogRecordTypeRegistry registry, IEventLogIdentity log, IActiveCalendars calendars, SiteZone zone, TriggerDevice devices, AutomationsOptions options,
    AutomationMetrics metrics, IAutomationReports reports, TimeProvider time, ILogger<AutomationEngine> logger)
{
    /// <summary>How many starts of an automation that do not run for the same reason are recorded one by one within a minute; the others are counted.</summary>
    public const int SkipsInFull = 10;

    private static readonly TimeSpan _poll = TimeSpan.FromMilliseconds(100);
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
    private readonly AutomationMetrics _metrics = metrics;
    private readonly IAutomationReports _reports = reports;
    private readonly TimeProvider _time = time;
    private readonly ILogger<AutomationEngine> _logger = logger;

    /// <summary>Runs the automations until the lease is lost or something makes the engine start again.</summary>
    /// <param name="ct">Cancelled when the lease is lost or the node stops.</param>
    /// <returns>A task.</returns>
    public async Task RunAsync(CancellationToken ct)
    {
        // Known before the runs are read, and not asked of the store: every node reads a new log by itself, also under a running engine.
        var generations = (_log.Generation(LogStream.Log), _log.Generation(LogStream.Aut));
        await _journal.CatchUpAsync(ct).ConfigureAwait(false);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var session = new Session(this, new CommandResults(), generations, stop.Token);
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
    private sealed class Session(AutomationEngine engine, CommandResults results, (int Log, int Runs) generations, CancellationToken ct)
    {
        private readonly Channel<Work> _work = Channel.CreateUnbounded<Work>(new UnboundedChannelOptions { SingleReader = true });
        private readonly ConcurrentDictionary<AutomationRunId, Task> _driven = new();
        private readonly ConcurrentDictionary<AutomationId, bool> _warned = new();
        private readonly Dictionary<(AutomationId, string), Skips> _skips = [];
        private readonly List<LogRecord> _early = [];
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
            var from = replaced ? 0 : Store.Open().Select(r => r.Current?.Log).OfType<long>().Append(Store.Request.Sequence).Min();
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
            var compiled = await FindAsync(start).ConfigureAwait(false);
            if (RefusalOf(start, compiled) is { } refusal)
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
                        await FinishAsync(old, new RunEvent.Finished(RunStatus.Cancelled, AutomationErrors.RunReplaced, null, old.Next)).ConfigureAwait(false);
                    }

                    await StartAsync(compiled, start, request).ConfigureAwait(false);
                    break;
            }
        }

        /// <summary>The version of a start. The other starts do not wait for a database that is away.</summary>
        private async Task<CompiledAutomation?> FindAsync(RunStart start)
        {
            try
            {
                return await engine._catalog.FindAsync(start.Automation, start.Version, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is StorageException or DbException)
            {
                AutomationsLog.WaitingForDatabase(engine._logger, engine.KeyOf(start.Automation), ex);
                return null;
            }
        }

        /// <summary>Why a start does not run, whatever else runs.</summary>
        private string? RefusalOf(RunStart start, CompiledAutomation? compiled)
        {
            if (!engine._catalog.All.TryGetValue(start.Automation, out var live))
            {
                return AutomationErrors.AutomationDeleted;
            }

            if (live.Compiled is { Automation.Enabled: false })
            {
                return AutomationErrors.StartDisabled;
            }

            return compiled is null ? AutomationErrors.RunVersionGone
                : engine._identities.RefusalToStart(compiled.Automation, Guid.TryParse(Text(start.Trigger, "device"), out var device) ? DeviceId.From(device) : null);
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
                var compiled = await FindAsync(next).ConfigureAwait(false);
                if ((Store.IsCancelled(next.Run) ? AutomationErrors.RunCancelled : RefusalOf(next, compiled)) is { } refusal)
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
                await FinishAsync(run, new RunEvent.Finished(RunStatus.Failed, AutomationErrors.RunInterrupted, null, run.Next)).ConfigureAwait(false);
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
            // A step that is under way now was started by an engine before this one.
            var inherited = Store.Find(id)?.Current?.Record;
            (AutomationId Automation, string? Key)? of = null;
            try
            {
                while (Store.Find(id) is { } run)
                {
                    of = (run.Automation, run.Key);
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        await StepAsync(run, inherited).ConfigureAwait(false);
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
                        await FinishAsync(run, new RunEvent.Finished(RunStatus.Failed, AutomationErrors.RunFailed, null, run.Next)).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // The next engine goes on with it.
                return;
            }
#pragma warning disable CA1031 // Nobody waits for this task: the engine starts again and takes the run up from the log.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _work.Writer.TryWrite(new Work.Failed(ex));
                return;
            }

            results.Forget(id);
            _driven.TryRemove(id, out _);
            if (of is { } ended)
            {
                _work.Writer.TryWrite(new Work.Ended(ended.Automation, ended.Key));
            }
        }

        /// <summary>One step, or the end of the run.</summary>
        private async Task StepAsync(RunState run, Guid? inherited)
        {
            if (Store.IsCancelled(run.Id))
            {
                await FinishAsync(run, new RunEvent.Finished(RunStatus.Cancelled, AutomationErrors.RunCancelled, null, run.Next)).ConfigureAwait(false);
                return;
            }

            if (!engine._catalog.All.ContainsKey(run.Automation))
            {
                await FinishAsync(run, new RunEvent.Finished(RunStatus.Cancelled, AutomationErrors.AutomationDeleted, null, run.Next)).ConfigureAwait(false);
                return;
            }

            if (await engine._catalog.FindAsync(run.Automation, run.Version, ct).ConfigureAwait(false) is not { } compiled)
            {
                await FinishAsync(run, new RunEvent.Finished(RunStatus.Failed, AutomationErrors.RunVersionGone, null, run.Next)).ConfigureAwait(false);
                return;
            }

            if (run.Next is not null && engine._identities.Unusable(compiled.Automation.Identity, Now) is not null)
            {
                await FinishAsync(run, new RunEvent.Finished(RunStatus.Failed, AutomationErrors.IdentityUnusable, null, run.Next)).ConfigureAwait(false);
                return;
            }

            var objects = RunLogic.Objects(run);
            if (engine._devices.Of(run.Trigger, Now) is { } device)
            {
                objects["device"] = device;
            }

            switch (RunLogic.Next(compiled, run, Context(objects)))
            {
                case RunMove.Happens { Event: RunEvent.Finished finished }:
                    await FinishAsync(run, finished).ConfigureAwait(false);
                    break;
                case RunMove.Happens { Event: RunEvent.StepCompleted completed }:
                    await CompleteAsync(run, completed).ConfigureAwait(false);
                    break;
                case RunMove.Sends sends:
                    await CommandAsync(compiled, run, sends, inherited).ConfigureAwait(false);
                    break;
            }
        }

        private async Task CommandAsync(CompiledAutomation compiled, RunState run, RunMove.Sends sends, Guid? inherited)
        {
            if (!run.UnderWay)
            {
                var system = sends.Request.Target is CommandTargetSpec.Device ? 0 : (await engine._reader.GetEndAsync(LogStream.Sys, ct).ConfigureAwait(false))?.LastSequence ?? 0;
                var record = await AppendAsync(AutomationRecords.StepStarted, new StepStartedBody(run.Id, run.Steps + 1, sends.Step.Id, Volatile.Read(ref _observed), system), run.Automation, run.Id)
                    .ConfigureAwait(false);
                if (Store.Find(run.Id) is not { Current: { } current } started || current.Record != record)
                {
                    // Somebody else's record was first: look again at what the run is now.
                    return;
                }

                run = started;
            }

            var began = engine._time.GetTimestamp();
            var result = await ResultAsync(compiled, run, sends, unsure: run.Current!.Record == inherited).ConfigureAwait(false);
            if (result is null || At(run) is not { } now)
            {
                return;
            }

            engine._metrics.StepTook(engine._time.GetElapsedTime(began));
            if (result.Error is { } error)
            {
                AutomationsLog.StepFailed(engine._logger, compiled.Automation.Key, sends.Step.Id, error);
            }

            switch (RunLogic.Done(compiled, now, sends.Step, result))
            {
                case RunEvent.Finished finished:
                    await FinishAsync(now, finished).ConfigureAwait(false);
                    break;
                case RunEvent.StepCompleted completed:
                    await CompleteAsync(now, completed).ConfigureAwait(false);
                    break;
            }
        }

        /// <summary>Sends the command of the step under way, unless it was sent, and waits for its result.</summary>
        /// <returns>The result; <see langword="null"/>: the run ended meanwhile.</returns>
        private async Task<StepResult?> ResultAsync(CompiledAutomation compiled, RunState run, RunMove.Sends sends, bool unsure)
        {
            var deadline = run.Current!.At + sends.Step.Timeout;
            var last = run.StartedAt + compiled.Automation.Limits.MaxDuration;
            deadline = deadline < last ? deadline : last;
            var sent = run.Sent;
            if (sent is null && unsure)
            {
                // Never recorded: the node may have stopped before it sent it. Only what protects life is sent now, and not when it is too late for it. If it was
                // sent after all, the key keeps it from being carried out twice.
                var sendsAgain = compiled.Automation.Safety && Now - run.RequestedAt <= compiled.Automation.Limits.MaxStartAge;
                (sent, var refused) = await RecordedAsync(run, sends, patient: !sendsAgain).ConfigureAwait(false);
                if (refused is not null)
                {
                    return new StepResult(0, 1, refused);
                }

                if (At(run) is null)
                {
                    return null;
                }

                if (sent is null && !sendsAgain)
                {
                    AutomationsLog.OutcomeUnknown(engine._logger, compiled.Automation.Key, run.Id.Value, sends.Step.Id);
                    return new StepResult(0, 0, AutomationErrors.StepOutcomeUnknown);
                }
            }

            if (sent is null)
            {
                var first = engine._identities.GoesFirst(compiled.Automation);
                if (compiled.Automation.Safety && !first && _warned.TryAdd(run.Automation, true))
                {
                    AutomationsLog.PriorityLost(engine._logger, compiled.Automation.Key);
                }

                var request = sends.Request with { Issuer = new CommandIssuer.Automation(run.Automation, run.Id, compiled.Automation.Identity, first) };
                (sent, var failure) = await SendAsync(run, request, deadline).ConfigureAwait(false);
                if (failure is not null)
                {
                    return failure;
                }
            }

            if (sent is null)
            {
                return null;
            }

            if (run.Sent is null)
            {
                await AppendAsync(AutomationRecords.CommandSent, new CommandSentBody(run.Id, run.Steps, sent), run.Automation, run.Id).ConfigureAwait(false);
            }

            while (true)
            {
                var change = results.NextChange(run.Id);
                if (At(run) is null)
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
        private async Task<(SentCommand? Sent, StepResult? Failure)> SendAsync(RunState run, CommandRequest request, DateTimeOffset deadline)
        {
            var several = request.Target is not CommandTargetSpec.Device;
            while (true)
            {
                string code;
                try
                {
                    var answer = await engine._commands().RequestAsync(request, ct).ConfigureAwait(false);
                    if (answer.TryGetValue(out var accepted, out var error))
                    {
                        return (new SentCommand(accepted.Id, accepted.IsGroup, accepted.TargetCount), null);
                    }

                    code = error.Code.Value;
                    if (!code.StartsWith("pipeline.", StringComparison.Ordinal) && code != PipelineErrors.FencedOutCode)
                    {
                        return (null, several && error.FieldErrors.Any(f => f.Path == "/target") ? new StepResult(0, 0, AutomationErrors.TargetEmpty) : new StepResult(0, several ? 0 : 1, code));
                    }
                }
                catch (PipelineException ex)
                {
                    // The log does not answer, or another node has the device: the request may have been recorded all the same.
                    code = ex.Error.Code.Value;
                }

                if (At(run) is null)
                {
                    return (null, null);
                }

                if (Now + _retry >= deadline)
                {
                    return (null, new StepResult(0, several ? 0 : 1, code));
                }

                await Task.Delay(_retry, engine._time, ct).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// The run as it is now, while it is still at the same step; <see langword="null"/>: it ended or went on, by this engine or another one, or somebody ends it.
        /// </summary>
        private RunState? At(RunState run) => Store.Find(run.Id) is { } now && now.Current?.Record == run.Current?.Record && !Store.IsCancelled(run.Id) ? now : null;

        /// <summary>
        /// What the step under way sent, or why it was refused, as the log says it. An engine that lost the lease this moment may still be sending: with
        /// <paramref name="patient"/>, what it sends in the next two seconds is waited for, and a step that it goes on with is not touched.
        /// </summary>
        private async Task<(SentCommand? Sent, string? Refused)> RecordedAsync(RunState run, RunMove.Sends sends, bool patient)
        {
            var key = RunLogic.KeyOf(run);
            for (var until = Now + _lastWords; ;)
            {
                var change = results.NextChange(run.Id);
                if (At(run) is not { Sent: null } now)
                {
                    return (At(run)?.Sent, null);
                }

                if (sends.Request.Target is CommandTargetSpec.Device)
                {
                    if (results.Find(run.Id, key) is { } command)
                    {
                        return (new SentCommand(command, false, 1), null);
                    }

                    if (results.RefusalAfter(run.Id, now.Current!.Log) is { } refused)
                    {
                        return (null, refused);
                    }
                }
                else if (await GroupAsync(now, key).ConfigureAwait(false) is { } group)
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

        private async Task<SentCommand?> GroupAsync(RunState run, string key)
        {
            await foreach (var record in engine._reader.ReadGlobalAsync(LogStream.Sys, run.Current!.System + 1, ct).ConfigureAwait(false))
            {
                if (record.Envelope.Kind == CommandGroupRecordKinds.Requested && engine._registry.CanRead(record)
                    && record.BodyAs<CommandGroupRequestedBody>(engine._registry) is { Issuer: CommandIssuer.Automation issuer } body && issuer.RunId == run.Id && body.ClientKey == key)
                {
                    return new SentCommand(body.GroupId, true, body.Count);
                }
            }

            return null;
        }

        private Task<Guid> CompleteAsync(RunState run, RunEvent.StepCompleted e) => AppendAsync(AutomationRecords.StepCompleted,
            new StepCompletedBody(run.Id, run.UnderWay ? run.Steps : run.Steps + 1, e.Step, e.Next, e.Branch, e.Error, e.Vars, e.Results), run.Automation, run.Id);

        private async Task FinishAsync(RunState run, RunEvent.Finished e)
        {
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
