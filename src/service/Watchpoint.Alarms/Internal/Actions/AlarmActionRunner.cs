using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Alarms.Internal.Lifecycle;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Alarms.Internal.Actions;

/// <summary>An action to run: the alarm as the transition left it, its rule and the action.</summary>
/// <param name="Alarm">The alarm.</param>
/// <param name="Rule">The rule.</param>
/// <param name="Action">The action.</param>
/// <param name="Index">The index of the action in <see cref="AlarmRule.Actions"/>.</param>
/// <param name="At">When the transition happened.</param>
/// <param name="Cause">The run of an automation that made the transition.</param>
internal sealed record AlarmActionRequest(Alarm Alarm, AlarmRule Rule, AlarmActionSpec Action, int Index, DateTimeOffset At, AutomationRunId? Cause = null)
{
    /// <summary>Gets the script the transition comes from, if one did it or caused it: what the action does carries it on (spec SCR §8).</summary>
    public ScriptCause? Script { get; init; }

    /// <summary>Gets what the handler adds to the record of the outcome.</summary>
    public Dictionary<string, object?> Facts { get; } = [];
}

/// <summary>Runs the actions of one kind (spec ALM §14). Kinds without a handler (their module is not there yet) are ignored with a warning.</summary>
internal interface IAlarmActionHandler
{
    /// <summary>Gets the kind.</summary>
    AlarmActionKind Kind { get; }

    /// <summary>Gets a value indicating whether the module the kind needs is there; an unavailable handler is ignored like a missing one.</summary>
    bool Available => true;

    /// <summary>Runs an action.</summary>
    /// <param name="request">The action.</param>
    /// <param name="ct">Cancelled at the timeout.</param>
    /// <returns>The outcome.</returns>
    Task<Result> ExecuteAsync(AlarmActionRequest request, CancellationToken ct);
}

/// <summary>Records the outcome of an action on the alarm's timeline (<c>alarm.actionExecuted</c>): implemented by the runtime.</summary>
internal interface IAlarmActionRecorder
{
    /// <summary>Emits the <c>alarm.actionExecuted</c> record of an action, on the partition of the alarm.</summary>
    /// <param name="context">The partition.</param>
    /// <param name="alarm">The alarm when the action was scheduled (the current one is used when the partition still has it).</param>
    /// <param name="detail">The detail: action index, trigger, kind, outcome, error.</param>
    /// <param name="key">Makes the record id unique among the actions of the transition.</param>
    void RecordAction(IAlarmEmitter context, Alarm alarm, IReadOnlyDictionary<string, object?> detail, int key);
}

/// <summary>The alarm metrics (spec ALM §17).</summary>
internal sealed class AlarmMetrics : IDisposable
{
    /// <summary>The meter name.</summary>
    public const string MeterName = "Watchpoint.Alarms";

    private readonly Meter _meter;
    private readonly Counter<long> _actions;

    /// <summary>Initializes a new instance of the <see cref="AlarmMetrics"/> class.</summary>
    /// <param name="meterFactory">The meter factory.</param>
    public AlarmMetrics(IMeterFactory? meterFactory = null)
    {
        _meter = meterFactory?.Create(MeterName) ?? new Meter(MeterName);
        _actions = _meter.CreateCounter<long>("watchpoint.alarms.actions", description: "Alarm actions run, by kind and outcome");
    }

    /// <summary>Counts an action.</summary>
    /// <param name="kind">The kind.</param>
    /// <param name="outcome">The outcome.</param>
    public void Action(AlarmActionKind kind, string outcome) =>
        _actions.Add(1, new KeyValuePair<string, object?>("kind", Camel(kind.ToString())), new KeyValuePair<string, object?>("outcome", outcome));

    /// <inheritdoc />
    public void Dispose() => _meter.Dispose();

    internal static string Camel(string name) => char.ToLowerInvariant(name[0]) + name[1..];
}

/// <summary>
/// Runs the actions of the rules when alarms change state (spec ALM §14): each action of the transition's trigger (<see cref="AlarmActionOn"/>) goes
/// to the side-effect queue (class <c>AlarmAction</c>, <c>Snapshot</c> for pictures and bookmarks), runs for at most <see cref="Timeout"/>, and its outcome is recorded on the alarm's timeline as
/// <c>alarm.actionExecuted { action, on, kind, outcome, error? }</c>. Never during a recovery replay: actions run at most once, and an action whose
/// record is missing after a restart is not retried.
/// </summary>
internal sealed class AlarmActionRunner
{
    /// <summary>The longest run of one action.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    /// <summary>The outcome of an action that finished.</summary>
    public const string Succeeded = "succeeded";

    /// <summary>The outcome of an action that failed.</summary>
    public const string Failed = "failed";

    /// <summary>The outcome of an action that did not finish within <see cref="Timeout"/>.</summary>
    public const string TimedOut = "timedOut";

    /// <summary>The outcome counted for an action whose kind has no handler (not recorded).</summary>
    public const string Unavailable = "unavailable";

    private readonly Lazy<Dictionary<AlarmActionKind, IAlarmActionHandler>> _handlers;
    private readonly Lazy<IAlarmPartitions> _partitions;
    private readonly TimeProvider _time;
    private readonly AlarmMetrics _metrics;
    private readonly ILogger<AlarmActionRunner> _logger;

    /// <summary>Initializes a new instance of the <see cref="AlarmActionRunner"/> class.</summary>
    /// <param name="handlers">The handlers, one per kind.</param>
    /// <param name="partitions">The partitions (records the outcomes).</param>
    /// <param name="time">The time provider (timeouts).</param>
    /// <param name="metrics">The metrics.</param>
    /// <param name="logger">The logger.</param>
    public AlarmActionRunner(IEnumerable<IAlarmActionHandler> handlers, IAlarmPartitions partitions, TimeProvider time, AlarmMetrics metrics, ILogger<AlarmActionRunner> logger)
        : this(() => handlers, () => partitions, time, metrics, logger)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="AlarmActionRunner"/> class that resolves its handlers and the partitions when the first
    /// action runs: the runtime is built by the pipeline (its subscriber), and the partitions and CMD depend on the pipeline.
    /// </summary>
    /// <param name="handlers">Resolves the handlers, one per kind.</param>
    /// <param name="partitions">Resolves the partitions (records the outcomes).</param>
    /// <param name="time">The time provider (timeouts).</param>
    /// <param name="metrics">The metrics.</param>
    /// <param name="logger">The logger.</param>
    public AlarmActionRunner(Func<IEnumerable<IAlarmActionHandler>> handlers, Func<IAlarmPartitions> partitions, TimeProvider time, AlarmMetrics metrics,
        ILogger<AlarmActionRunner> logger)
    {
        _handlers = new(() => handlers().Where(h => h.Available).GroupBy(h => h.Kind).ToDictionary(g => g.Key, g => g.Last()));
        _partitions = new(partitions);
        _time = time;
        _metrics = metrics;
        _logger = logger;
    }

    /// <summary>The trigger of a transition kind, or <see langword="null"/> when actions do not run on it.</summary>
    /// <param name="kind">The record kind.</param>
    /// <returns>The trigger.</returns>
    public static AlarmActionOn? On(string kind) => kind switch
    {
        "alarm.raised" => AlarmActionOn.Raised,
        "alarm.acknowledged" => AlarmActionOn.Acknowledged,
        "alarm.resolved" => AlarmActionOn.Resolved,
        "alarm.closed" => AlarmActionOn.Closed,
        "alarm.escalated" => AlarmActionOn.Escalated,
        _ => null,
    };

    /// <summary>Queues the actions a transition triggers. Called on the partition worker, never during a recovery replay.</summary>
    /// <param name="context">The partition.</param>
    /// <param name="transition">The transition.</param>
    /// <param name="rule">The rule of the alarm, or <see langword="null"/> when it no longer exists.</param>
    /// <param name="recorder">Records the outcomes.</param>
    public void Schedule(IAlarmEmitter context, AlarmTransition transition, AlarmRule? rule, IAlarmActionRecorder recorder)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(transition);
        if (rule is not { Actions.Count: > 0 } || On(transition.Kind) is not { } on)
        {
            return;
        }

        for (var i = 0; i < rule.Actions.Count; i++)
        {
            var action = rule.Actions[i];
            // Notifications are read from the log (ALM §14.1).
            if (action.On != on || action.Kind == AlarmActionKind.Notify)
            {
                continue;
            }

            if (!_handlers.Value.TryGetValue(action.Kind, out var handler))
            {
                AlarmsLog.ActionUnavailable(_logger, action.Kind.ToString(), transition.Alarm.Id.Value);
                _metrics.Action(action.Kind, Unavailable);
                continue;
            }

            var request = new AlarmActionRequest(transition.Alarm, rule, action, i, transition.At, transition.Actor.Run) { Script = transition.Script };
            var partition = context.Partition;
            context.EnqueueSideEffect(new SideEffect(EffectId(transition, i), Class(action.Kind), "alarm." + AlarmMetrics.Camel(action.Kind.ToString()),
                ct => RunAsync(handler, request, partition, recorder, ct), Timeout + TimeSpan.FromSeconds(5)));
        }
    }

    /// <summary>Runs one action and records its outcome (the body of the side effect; tests call it directly).</summary>
    /// <param name="handler">The handler.</param>
    /// <param name="request">The action.</param>
    /// <param name="partition">The partition of the alarm.</param>
    /// <param name="recorder">Records the outcome.</param>
    /// <param name="ct">Cancelled when the node stops: nothing is recorded then.</param>
    /// <returns>A task.</returns>
    internal async Task RunAsync(IAlarmActionHandler handler, AlarmActionRequest request, int partition, IAlarmActionRecorder recorder, CancellationToken ct)
    {
        string outcome;
        string? error = null;
        using (var stop = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            try
            {
                var result = await handler.ExecuteAsync(request, stop.Token).WaitAsync(Timeout, _time, ct).ConfigureAwait(false);
                (outcome, error) = result.IsSuccess ? (Succeeded, null) : (Failed, result.Error.Code.Value);
            }
            catch (TimeoutException)
            {
                await stop.CancelAsync().ConfigureAwait(false);
                (outcome, error) = (TimedOut, AlarmErrors.ActionTimeout);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                AlarmsLog.ActionException(_logger, request.Action.Kind.ToString(), request.Alarm.Id.Value, ex);
                (outcome, error) = (Failed, AlarmErrors.ActionFailed);
            }
        }

        if (error is not null)
        {
            AlarmsLog.ActionFailed(_logger, request.Action.Kind.ToString(), request.Alarm.Id.Value, error);
        }

        _metrics.Action(request.Action.Kind, outcome);
        var detail = new Dictionary<string, object?>
        {
            ["action"] = request.Index,
            ["on"] = AlarmMetrics.Camel(request.Action.On.ToString()),
            ["kind"] = AlarmMetrics.Camel(request.Action.Kind.ToString()),
            ["outcome"] = outcome,
        };
        if (error is not null)
        {
            detail["error"] = error;
        }
        else
        {
            foreach (var (name, value) in request.Facts)
            {
                detail[name] = value;
            }
        }

        var key = 1 + ((int)request.Action.On * 1000) + request.Index;
        await _partitions.Value.RunAsync(partition, context =>
        {
            recorder.RecordAction(context, request.Alarm, detail, key);
            return true;
        }, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>The audience of the popup that an <c>alarm.actionExecuted</c> record says was shown; <see langword="null"/> for any other action or outcome.</summary>
    /// <param name="detail">The detail of the record.</param>
    /// <param name="rule">The rule of the alarm, as it is now.</param>
    /// <returns>The audience.</returns>
    internal static (PopupActionParameters Audience, AlarmActionOn On)? PopupOf(System.Text.Json.JsonElement? detail, AlarmRule rule) =>
        detail is { ValueKind: System.Text.Json.JsonValueKind.Object } d
        && d.TryGetProperty("kind", out var kind) && kind.ValueEquals(AlarmMetrics.Camel(nameof(AlarmActionKind.Popup)))
        && d.TryGetProperty("outcome", out var outcome) && outcome.ValueEquals(Succeeded)
        && d.TryGetProperty("action", out var action) && action.TryGetInt32(out var index)
        && index >= 0 && index < rule.Actions.Count && rule.Actions[index].Kind == AlarmActionKind.Popup
        && AlarmActionParameters.ParsePopup(rule.Actions[index].Parameters, out var audience) is null && audience is not null
            ? (audience, rule.Actions[index].On)
            : null;

    /// <summary>Pictures and bookmarks wait for cameras: they have their own workers, so that no command waits behind them.</summary>
    private static SideEffectClass Class(AlarmActionKind kind) =>
        kind is AlarmActionKind.Snapshot or AlarmActionKind.Bookmark ? SideEffectClass.Snapshot : SideEffectClass.AlarmAction;

    /// <summary>The idempotency key of an action: the same transition never runs an action twice on a node.</summary>
    private static Guid EffectId(AlarmTransition transition, int index)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            $"{transition.Alarm.Id.Value:N}|{transition.Kind}|{transition.At.UtcTicks}|{index}"));
        return new Guid(hash.AsSpan(0, 16));
    }
}
