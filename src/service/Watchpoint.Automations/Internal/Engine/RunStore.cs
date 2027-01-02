using Watchpoint.Kernel.Ids;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Automations.Internal.Engine;

/// <summary>A run that ended or a start that did not run, kept as long as a request for it can come again and its commands can start something.</summary>
/// <param name="Run">The run.</param>
/// <param name="Automation">The automation.</param>
/// <param name="Chain">The automations that led to it.</param>
/// <param name="At">When it ended.</param>
/// <param name="Ran">Whether it ran.</param>
/// <param name="Error">Why it did not run or did not succeed.</param>
internal sealed record EndedRun(AutomationRunId Run, AutomationId Automation, IReadOnlyList<AutomationId> Chain, DateTimeOffset At, bool Ran = true, string? Error = null);

/// <summary>Where a run is: at most one of them is set.</summary>
/// <param name="Open">It runs.</param>
/// <param name="Queued">It waits for another run.</param>
/// <param name="Asked">It was asked for, and nobody decided about it yet.</param>
/// <param name="Ended">It ended a short while ago, or did not run.</param>
internal sealed record RunPlace(RunState? Open, RunStart? Queued, RunStart? Asked, EndedRun? Ended)
{
    /// <summary>Gets whether the run is not known.</summary>
    public bool IsNowhere => Open is null && Queued is null && Asked is null && Ended is null;
}

/// <summary>What the engine keeps in the database (spec AUT §7.1): runs that wait longer than the log keeps records go on from here.</summary>
/// <param name="Generation">Which <c>WP_AUT</c> the position is in (PIP §5.6).</param>
/// <param name="Position">The last record applied.</param>
/// <param name="RequestGeneration">Which <c>WP_LOG</c> the next position is in.</param>
/// <param name="Request">The last request looked at.</param>
/// <param name="Open">The runs.</param>
/// <param name="Queued">The starts that wait, the oldest first.</param>
/// <param name="Ended">What ended a short while ago.</param>
/// <param name="Asked">The starts by hand nobody decided about yet.</param>
/// <param name="Cancelled">The runs and starts somebody ended, until the engine did.</param>
/// <param name="Keys">What the clients called their starts.</param>
/// <param name="Format">The form of the snapshot.</param>
/// <param name="Shown">What is shown on screens.</param>
internal sealed record EngineSnapshot(int Generation, long Position, int? RequestGeneration, long Request, IReadOnlyList<RunState> Open, IReadOnlyList<RunStart> Queued,
    IReadOnlyList<EndedRun> Ended, IReadOnlyList<RunStart>? Asked = null, IReadOnlyList<AutomationRunId>? Cancelled = null, IReadOnlyList<AskedKey>? Keys = null, int Format = 0,
    IReadOnlyList<ScreensShownBody>? Shown = null)
{
    /// <summary>The form of the snapshot this version writes and reads. Another one is not read: the runs come from the log then.</summary>
    public const int Present = 2;
}

/// <summary>What a client called a start by hand: asked for again, it is the same start.</summary>
/// <param name="Key">The user, the automation and their key.</param>
/// <param name="Run">The run.</param>
/// <param name="At">When.</param>
internal sealed record AskedKey(string Key, AutomationRunId Run, DateTimeOffset At);

/// <summary>
/// The runs as the records of <c>WP_AUT</c> say (spec AUT §7.1). Every node keeps them, so that the next engine has them at once, without the database. A record
/// that does not follow from the state is left out on every node alike: when two engines write for a moment, the first record counts.
/// </summary>
internal sealed class RunStore
{
    /// <summary>How long what ended is remembered: longer than the oldest start that may still run (AUT §4).</summary>
    public static readonly TimeSpan Memory = TimeSpan.FromMinutes(20);

    private readonly Lock _gate = new();
    private readonly Dictionary<AutomationRunId, RunState> _open = [];
    private readonly List<RunStart> _queued = [];
    private readonly List<RunStart> _asked = [];
    private readonly HashSet<AutomationRunId> _cancelled = [];
    private readonly Dictionary<string, AskedKey> _keys = new(StringComparer.Ordinal);
    private readonly Dictionary<AutomationRunId, EndedRun> _ended = [];
    private readonly Queue<EndedRun> _endings = new();

    private readonly Dictionary<(AutomationRunId Run, int Number), ScreensShownBody> _shown = [];

    // The answers that counted, for whoever gave them.
    private readonly Dictionary<Guid, DateTimeOffset> _answers = [];
    private readonly Queue<(DateTimeOffset At, AutomationId Automation)> _starts = new();
    private readonly Dictionary<long, Guid> _recent = [];
    private long _position;
    private int _generation;

    /// <summary>Gets the last record applied.</summary>
    public long Position
    {
        get
        {
            lock (_gate)
            {
                return _position;
            }
        }
    }

    /// <summary>Gets which stream the position is in.</summary>
    public int Generation
    {
        get
        {
            lock (_gate)
            {
                return _generation;
            }
        }
    }

    /// <summary>Gets the last request looked at, and which <c>WP_LOG</c> it is in; no generation: none was ever looked at.</summary>
    public (int? Generation, long Sequence) Request { get; private set; }

    /// <summary>Raised after a run changed, outside of any lock.</summary>
    public event Action<AutomationRunId>? Changed;

    /// <summary>Raised after a run showed something on screens, outside of any lock.</summary>
    public event Action<AutomationRunId>? ScreensChanged;

    /// <summary>What is shown on screens, and may be over since a moment.</summary>
    /// <returns>What is shown.</returns>
    public IReadOnlyList<ScreensShownBody> Shown()
    {
        lock (_gate)
        {
            return [.. _shown.Values];
        }
    }

    /// <summary>What a step shows on screens.</summary>
    /// <param name="run">The run.</param>
    /// <param name="number">The number of the step.</param>
    /// <returns>What it shows, or <see langword="null"/>.</returns>
    public ScreensShownBody? ShownBy(AutomationRunId run, int number)
    {
        lock (_gate)
        {
            return _shown.GetValueOrDefault((run, number));
        }
    }

    /// <summary>The runs that have not ended, the oldest first.</summary>
    /// <returns>The runs.</returns>
    public IReadOnlyList<RunState> Open()
    {
        lock (_gate)
        {
            return [.. _open.Values.OrderBy(r => r.StartedAt).ThenBy(r => r.Id.Value)];
        }
    }

    /// <summary>The starts that wait, the oldest first.</summary>
    /// <returns>The starts.</returns>
    public IReadOnlyList<RunStart> Queued()
    {
        lock (_gate)
        {
            return [.. _queued];
        }
    }

    /// <summary>The starts by hand nobody decided about yet, the oldest first.</summary>
    /// <returns>The starts.</returns>
    public IReadOnlyList<RunStart> Asked()
    {
        lock (_gate)
        {
            return [.. _asked];
        }
    }

    /// <summary>Whether somebody ended a run or start and the engine has not done so yet.</summary>
    /// <param name="run">The run.</param>
    /// <returns>Whether they did.</returns>
    public bool IsCancelled(AutomationRunId run)
    {
        lock (_gate)
        {
            return _cancelled.Contains(run);
        }
    }

    /// <summary>The automation of a run that has not ended, or of a start that waits.</summary>
    /// <param name="run">The run.</param>
    /// <returns>The automation, or <see langword="null"/>.</returns>
    public AutomationId? Unfinished(AutomationRunId run)
    {
        lock (_gate)
        {
            return _open.GetValueOrDefault(run)?.Automation ?? _queued.Find(q => q.Run == run)?.Automation ?? _asked.Find(a => a.Run == run)?.Automation;
        }
    }

    /// <summary>The run a client asked for under a key a short while ago.</summary>
    /// <param name="by">Who asked.</param>
    /// <param name="automation">The automation.</param>
    /// <param name="key">What the client called it.</param>
    /// <returns>The run, or <see langword="null"/>.</returns>
    public AutomationRunId? AskedAs(UserId by, AutomationId automation, string key)
    {
        lock (_gate)
        {
            return _keys.GetValueOrDefault(KeyOf(by, automation, key))?.Run;
        }
    }

    /// <summary>A run that has not ended.</summary>
    /// <param name="run">The run.</param>
    /// <returns>The run, or <see langword="null"/>.</returns>
    public RunState? Find(AutomationRunId run)
    {
        lock (_gate)
        {
            return _open.GetValueOrDefault(run);
        }
    }

    /// <summary>Whether an answer given a moment ago was the first one.</summary>
    /// <param name="record">The record of the answer.</param>
    /// <returns>Whether it was.</returns>
    public bool Counted(Guid record)
    {
        lock (_gate)
        {
            return _answers.ContainsKey(record);
        }
    }

    /// <summary>Whether a run is known: it runs, waits or ended a short while ago.</summary>
    /// <param name="run">The run.</param>
    /// <returns>Whether it is.</returns>
    public bool Knows(AutomationRunId run)
    {
        lock (_gate)
        {
            return Known(run);
        }
    }

    /// <summary>The automations that led to what a run does, itself included.</summary>
    /// <param name="run">The run whose command led to a start.</param>
    /// <returns>The automations, the first one first.</returns>
    public IReadOnlyList<AutomationId> ChainAfter(AutomationRunId? run)
    {
        lock (_gate)
        {
            return ChainOf(run);
        }
    }

    /// <summary>Where a run is, read at one moment: with one question after the other it could move on in between and seem to be nowhere.</summary>
    /// <param name="run">The run.</param>
    /// <returns>The place; none: it is not known, or ended a longer while ago.</returns>
    public RunPlace PlaceOf(AutomationRunId run)
    {
        lock (_gate)
        {
            return new RunPlace(_open.GetValueOrDefault(run), _queued.Find(q => q.Run == run), _asked.Find(a => a.Run == run), _ended.GetValueOrDefault(run));
        }
    }

    /// <summary>The starts since a time.</summary>
    /// <param name="since">The time.</param>
    /// <returns>The automation of each.</returns>
    public IReadOnlyList<AutomationId> StartsSince(DateTimeOffset since)
    {
        lock (_gate)
        {
            return [.. _starts.Where(s => s.At > since).Select(s => s.Automation)];
        }
    }

    /// <summary>Applies the next record. One at or before the position was applied already.</summary>
    /// <param name="record">The record.</param>
    /// <param name="registry">The record kinds.</param>
    public void Apply(LogRecord record, ILogRecordTypeRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(registry);
        AutomationRunId? changed;
        lock (_gate)
        {
            if (record.Sequence <= _position)
            {
                return;
            }

            _position = record.Sequence;
            _recent[_position] = record.Envelope.Id;
            _recent.Remove(_position - 4096);
            changed = registry.CanRead(record) ? Apply(record.Envelope, record, registry) : null;
            Forget(record.Envelope.Ts);
        }

        if (changed is { } run)
        {
            Changed?.Invoke(run);
            if (record.Envelope.Kind == AutomationRecords.ScreensShown)
            {
                ScreensChanged?.Invoke(run);
            }
        }
    }

    /// <summary>Whether a record was applied a short while ago.</summary>
    /// <param name="sequence">Its sequence.</param>
    /// <param name="record">Its id.</param>
    /// <returns>Whether it was.</returns>
    public bool Has(long sequence, Guid record)
    {
        lock (_gate)
        {
            return _recent.TryGetValue(sequence, out var known) && known == record;
        }
    }

    /// <summary>Another stream took the place of the one read so far: it is read from its beginning. The runs stay known.</summary>
    /// <param name="generation">The new one.</param>
    public void Restart(int generation)
    {
        lock (_gate)
        {
            (_generation, _position) = (generation, 0);
            _recent.Clear();
        }
    }

    /// <summary>What to store.</summary>
    /// <returns>The snapshot.</returns>
    public EngineSnapshot Snapshot()
    {
        lock (_gate)
        {
            return new EngineSnapshot(_generation, _position, Request.Generation, Request.Sequence, [.. _open.Values], [.. _queued], [.. _ended.Values], [.. _asked], [.. _cancelled], [.. _keys.Values], EngineSnapshot.Present,
                [.. _shown.Values]);
        }
    }

    /// <summary>Starts from a stored snapshot.</summary>
    /// <param name="snapshot">The snapshot.</param>
    public void Load(EngineSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (_gate)
        {
            (_generation, _position) = (snapshot.Generation, snapshot.Position);
            Request = (snapshot.RequestGeneration, snapshot.Request);
            foreach (var run in snapshot.Open)
            {
                _open[run.Id] = run;
            }

            _queued.AddRange(snapshot.Queued);
            _asked.AddRange(snapshot.Asked ?? []);
            _cancelled.UnionWith(snapshot.Cancelled ?? []);
            foreach (var key in snapshot.Keys ?? [])
            {
                _keys[key.Key] = key;
            }

            foreach (var shown in snapshot.Shown ?? [])
            {
                _shown[(shown.Run, shown.Number)] = shown;
            }

            foreach (var ended in snapshot.Ended.OrderBy(e => e.At))
            {
                End(ended);
            }
        }
    }

    private AutomationRunId? Apply(LogEnvelope e, LogRecord record, ILogRecordTypeRegistry registry)
    {
        switch (e.Kind)
        {
            case AutomationRecords.StartRequested when record.BodyAs<StartRequestedBody>(registry) is var body:
                var asked = AutomationRunId.From(e.Id);
                if (Known(asked) || (body is { By: { } by, ClientKey: { } key } && !_keys.TryAdd(KeyOf(by, body.Automation, key), new AskedKey(KeyOf(by, body.Automation, key), asked, e.Ts))))
                {
                    // Asked for twice: the first one counts, on every node.
                    return null;
                }

                _asked.Add(new RunStart(asked, body.Automation, body.Version, body.At, ChainOf(body.Cause), null, body.Trigger, e.Corr.Script));
                return asked;
            case AutomationRecords.CancelRequested when record.BodyAs<CancelRequestedBody>(registry) is var body:
                return Known(body.Run) && !_ended.ContainsKey(body.Run) && _cancelled.Add(body.Run) ? body.Run : null;
            case AutomationRecords.RunStarted when record.BodyAs<RunStartedBody>(registry) is var body:
                Looked(body.Request);
                var start = body.Start;
                if (_open.ContainsKey(start.Run) || _ended.ContainsKey(start.Run))
                {
                    return null;
                }

                _asked.RemoveAll(a => a.Run == start.Run);
                _queued.RemoveAll(q => q.Run == start.Run);
                _starts.Enqueue((e.Ts, start.Automation));
                _open[start.Run] = new RunState(start.Run, start.Automation, start.Version, start.Chain, e.Ts, start.Trigger, body.Vars, new Dictionary<string, Kernel.Values.WpValue>(), RunState.At(body.First),
                    RequestedAt: start.RequestedAt, Key: start.Key, Script: start.Script);
                return start.Run;
            case AutomationRecords.RunQueued when record.BodyAs<RunQueuedBody>(registry) is var body:
                Looked(body.Request);
                _asked.RemoveAll(a => a.Run == body.Start.Run);
                if (!_open.ContainsKey(body.Start.Run) && !_ended.ContainsKey(body.Start.Run) && !_queued.Exists(q => q.Run == body.Start.Run))
                {
                    _queued.Add(body.Start);
                }

                return body.Start.Run;
            case AutomationRecords.StartSkipped when record.BodyAs<StartSkippedBody>(registry) is var body:
                Looked(body.Request);
                if (body.Run is { } skipped && !_open.ContainsKey(skipped))
                {
                    var waited = _queued.Find(q => q.Run == skipped);
                    _queued.RemoveAll(q => q.Run == skipped);
                    _asked.RemoveAll(a => a.Run == skipped);
                    End(new EndedRun(skipped, body.Automation, waited?.Chain ?? [], e.Ts, Ran: false, body.Reason));
                }

                return body.Run;
            case AutomationRecords.StepStarted when record.BodyAs<StepStartedBody>(registry) is var body:
                return Happened(body.Run, new RunEvent.StepStarted(body.Strand ?? string.Empty, body.Number, body.Step, body.Log, body.System, body.Until)
                {
                    Opens = body.Opens ?? new Dictionary<string, string>(),
                    Question = body.Question,
                }, e);
            case AutomationRecords.ScreensShown when record.BodyAs<ScreensShownBody>(registry) is var body:
                return _open.TryGetValue(body.Run, out var shows) && shows.Strands.Values.Any(s => s.Current?.Number == body.Number) && _shown.TryAdd((body.Run, body.Number), body) ? body.Run : null;
            case AutomationRecords.CommandSent when record.BodyAs<CommandSentBody>(registry) is var body:
                return Happened(body.Run, new RunEvent.CommandSent(body.Number, body.Command), e);
            case AutomationRecords.TaskAnswered when record.BodyAs<TaskAnsweredBody>(registry) is var body:
                var counts = Happened(body.Run, new RunEvent.TaskAnswered(body.Number, new GivenAnswer(body.By, body.Name, body.Answer)), e);
                if (counts is not null)
                {
                    _answers[e.Id] = e.Ts;
                }

                return counts;
            case AutomationRecords.RoundStarted when record.BodyAs<RoundStartedBody>(registry) is var body:
                return Happened(body.Run, new RunEvent.RoundStarted(body.Strand, body.Round, body.First), e);
            case AutomationRecords.StepCompleted when record.BodyAs<StepCompletedBody>(registry) is var body:
                return Happened(body.Run, new RunEvent.StepCompleted(body.Strand ?? string.Empty, body.Number, body.Step, body.Next, body.Branch, body.Error) { Vars = body.Vars, Results = body.Results, Cause = body.Cause }, e);
            case AutomationRecords.RunHeld when record.BodyAs<RunHeldBody>(registry) is var body:
                return Happened(body.Run, new RunEvent.Held(body.By), e);
            case AutomationRecords.RunResumed when record.BodyAs<RunResumedBody>(registry) is var body:
                return Happened(body.Run, new RunEvent.Resumed(ByMaintenance: body.By is null), e);
            case AutomationRecords.RunFinished when record.BodyAs<RunFinishedBody>(registry) is var body:
                return Happened(body.Run, new RunEvent.Finished(body.Status, body.Error, body.Message, body.Step), e);
            case AutomationRecords.RequestsRead when record.BodyAs<RequestsReadBody>(registry) is var body:
                Request = (body.Generation, body.Request);
                return null;
            default:
                return null;
        }
    }

    /// <summary>Applies what happened in a run, when it is the next thing that can happen.</summary>
    private AutomationRunId? Happened(AutomationRunId id, RunEvent happened, LogEnvelope e)
    {
        if (!_open.TryGetValue(id, out var run))
        {
            return null;
        }

        RunState next;
        try
        {
            next = run.After(happened, e.Ts, e.Id);
        }
        catch (InvalidOperationException)
        {
            // Another engine wrote it a moment too late.
            return null;
        }

        if (next.Status == RunStatus.Running)
        {
            _open[id] = next;
        }
        else
        {
            _open.Remove(id);
            End(new EndedRun(id, run.Automation, run.Chain, e.Ts, Error: next.Status == RunStatus.Succeeded ? null : (happened as RunEvent.Finished)?.Error ?? next.Status.ToString()));
        }

        return id;
    }

    private IReadOnlyList<AutomationId> ChainOf(AutomationRunId? run) => run is not { } id ? []
        : _open.TryGetValue(id, out var open) ? [.. open.Chain, open.Automation]
        : _ended.TryGetValue(id, out var ended) ? [.. ended.Chain, ended.Automation]
        : [];

    private static string KeyOf(UserId by, AutomationId automation, string key) => $"{by.Value:N}:{automation.Value:N}:{key}";

    private bool Known(AutomationRunId run) => _open.ContainsKey(run) || _ended.ContainsKey(run) || _queued.Exists(q => q.Run == run) || _asked.Exists(a => a.Run == run);

    private void Looked(long request)
    {
        if (request > Request.Sequence)
        {
            Request = (Request.Generation, request);
        }
    }

    private void End(EndedRun ended)
    {
        _cancelled.Remove(ended.Run);
        if (_ended.TryAdd(ended.Run, ended))
        {
            _endings.Enqueue(ended);
        }
    }

    private void Forget(DateTimeOffset now)
    {
        while (_endings.TryPeek(out var oldest) && oldest.At < now - Memory)
        {
            _ended.Remove(_endings.Dequeue().Run);
        }

        foreach (var over in _shown.Where(s => s.Value.Until < now).Select(s => s.Key).ToList())
        {
            _shown.Remove(over);
        }

        foreach (var old in _keys.Values.Where(k => k.At < now - Memory).ToList())
        {
            _keys.Remove(old.Key);
        }

        foreach (var old in _answers.Where(a => a.Value < now - TimeSpan.FromMinutes(1)).Select(a => a.Key).ToList())
        {
            _answers.Remove(old);
        }

        while (_starts.TryPeek(out var start) && start.At < now - TimeSpan.FromMinutes(1))
        {
            _starts.Dequeue();
        }
    }
}
